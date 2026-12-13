using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>A delivery whose request reached the client but whose outcome is unknown; it is recorded as uncertain
/// and never sent again.</summary>
internal sealed class DeliveryUncertainException(string message, Exception inner) : IOException(message, inner);

/// <summary>A delivery receipt not yet recorded in the Ledger. Written before the send (as uncertain, which is what a
/// crash during the send means) and again with the send's outcome, then removed once the Ledger has it.</summary>
internal sealed record PendingReceipt(string Kind, string RequestId, long Generation, int Number, string AttemptId, string Stage, string Evidence,
    DateTimeOffset? QueueSendStartedAtUtc = null, DateTimeOffset? QuestionSendStartedAtUtc = null);

internal sealed partial class AgentService {
    /// <summary>Delivers one helper result to the asking session on this machine, exactly once.</summary>
    private async Task DeliverResultAsync(CoordinationResultOutbox result, CancellationToken stop) {
        var id = result.RequestId;
        var artifact = await _ledger.DeliveryResultContentAsync(id, stop).ConfigureAwait(false);
        await EnsureRecipientAsync(result.ReturnTo, stop).ConfigureAwait(false);
        var attempt = "result-" + LocalFiles.Hash(id, result.Generation, result.AttemptId)[..32];
        var pending = Unsent(new("result", id, result.Generation, 0, attempt, "uncertain", "delivery-interrupted"));
        await _ledger.BeginResultAsync(id, new CoordinationDeliveryIntent(result.Generation, attempt), stop).ConfigureAwait(false);
        SaveReceipt(pending);
        var text = CoordinationResultNotice.Format(result, artifact);
        var (stage, evidence) = await SendToSessionAsync(id, result.ReturnTo, text, stop).ConfigureAwait(false);
        await RecordReceiptAsync(pending with { Stage = stage, Evidence = evidence }, stop).ConfigureAwait(false);
        Log("result-delivered", id + " " + stage);
    }

    /// <summary>Delivers one question or notice to the asking session on this machine, exactly once.</summary>
    private async Task DeliverQuestionAsync(CoordinationQuestionItem item, CancellationToken stop) {
        var question = item.Question;
        var id = question.RequestId;
        var attempt = "question-" + LocalFiles.Hash(id, question.Number, question.Delivery?.AttemptId)[..32];
        var pending = Unsent(new("question", id, question.Generation, question.Number, attempt, "uncertain", "delivery-interrupted"));
        await _ledger.QuestionDeliveryAsync(id, question.Number, new("question", attempt, "sending"), stop).ConfigureAwait(false);
        if (question.Kind == "question" && item.ReturnTo.Provider == "codex")
            pending = pending with { QuestionSendStartedAtUtc = DateTimeOffset.UtcNow };
        SaveReceipt(pending);
        var (stage, evidence) = await SendToSessionAsync(id, item.ReturnTo, QuestionDeliveryText(item), stop).ConfigureAwait(false);
        await RecordReceiptAsync(pending with { Stage = stage, Evidence = evidence }, stop).ConfigureAwait(false);
        Log("question-delivered", id + "#" + question.Number + " " + stage);
    }

    private static string QuestionDeliveryText(CoordinationQuestionItem item) {
        var question = item.Question;
        var id = question.RequestId;
        return question.Kind == "notice"
            ? "Notice about your ask " + id + ": " + question.Text
            : "Question " + question.Number + " from the helper working on your ask " + id + " (" + item.HelperProvider + " on " +
              item.HelperMachine + "):\n\n" + question.Text + "\n\nAnswer with the ask_answer tool (requestId " + id + ", number " +
              question.Number + "). The helper waits for your answer.";
    }

    /// <summary>Delivers one due wake into its session on this machine, exactly once: the reason it fired, then the
    /// session's own prompt.</summary>
    private async Task DeliverWakeAsync(CoordinationWake wake, CancellationToken stop) {
        var kind = wake.Message is null ? "wake" : "message";
        var attempt = kind + "-" + LocalFiles.Hash(wake.Id, wake.Delivery?.AttemptId)[..32];
        var pending = Unsent(new(kind, wake.Id, 0, 0, attempt, "uncertain", "delivery-interrupted"));
        try {
            if (wake.Message is null) await _ledger.WakeDeliveryAsync(wake.Id, new(attempt, "sending"), stop).ConfigureAwait(false);
            else await _ledger.ThreadMessageDeliveryAsync(wake.Id, new(attempt, "sending"), stop).ConfigureAwait(false);
        } catch (CoordinationCommandRejectedException error) when (error.ErrorCode == "codex-wake-awaiting-pickup") {
            // Another wake claimed this chat after the due feed was read. Nothing was sent.
            return;
        }
        SaveReceipt(pending);
        var text = DeliveryText(wake);
        var to = new CoordinationReturnBinding(wake.Provider + "-" + wake.SessionId, wake.MachineId, wake.Provider, wake.SessionId,
            new WorkCheckpoint("wake", "wake", new string('0', 40), null, "wake", "wake")) { Address = wake.Address };
        var mode = wake.Message?.Mode switch {
            "now" => CodexDeliveryMode.Now, "queue" => CodexDeliveryMode.Queue, _ => CodexDeliveryMode.WakeAfterTurn
        };
        var startedOnHost = DateTimeOffset.UtcNow;
        var (stage, evidence) = await SendWakeToSessionAsync(wake, to, text, mode, stop).ConfigureAwait(false);
        await RecordReceiptAsync(pending with { Stage = stage, Evidence = evidence,
            QueueSendStartedAtUtc = stage == "queued" ? startedOnHost : null }, stop).ConfigureAwait(false);
        Log("wake-delivery-receipt", wake.Id + " " + stage + " " + evidence);
    }

    private static string DeliveryText(CoordinationWake wake) =>
        wake.Message is { } message ? message.Envelope(wake.Id, wake.Prompt) : WakeText(wake);

    private static string WakeText(CoordinationWake wake) =>
        "Wake " + wake.Id + ": " + wake.Outcome + "\n\n" + wake.Prompt +
        "\n\n(This is the wake you asked the Ledger for. The reason above comes from the service, the rest is your own prompt.)";

    private const string ConfirmQueuedWakesKey = "confirm-queued-wakes";

    private async Task ConfirmQueuedWakesAsync(CancellationToken stop) {
        Defer(ConfirmQueuedWakesKey);
        List<CoordinationWake> pending;
        try {
            pending = await PageAsync(after => _ledger.QueuedCodexWakesAsync(after, stop),
                page => page.Items, page => page.NextOrder).ConfigureAwait(false);
        } catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) {
            // A writer rolled back to an older version does not have the receipt feed.
            return;
        }
        foreach (var group in pending.Where(wake => wake.MachineId == _machineId && wake.Provider == "codex" &&
            wake.Delivery is not null).GroupBy(wake => wake.SessionId)) {
            stop.ThrowIfCancellationRequested();
            try {
                static DateTimeOffset? Since(CoordinationWake wake) => wake.Delivery!.AtUtc ?? wake.DueAtUtc;
                if (group.Min(Since) is not { } earliest) continue;
                var turns = await _codex.ReadTurnsAsync(group.Key, earliest, stop).ConfigureAwait(false);
                foreach (var wake in group) {
                    var receipt = wake.Delivery!;
                    var since = Since(wake);
                    if (since is null || CodexRunner.WakePickupTurn(turns, DeliveryText(wake), since.Value,
                        usingWriterClock: receipt.AtUtc is null || receipt.Stage != "queued") is not { } turn) continue;
                    var observed = new CoordinationWakeDeliveryCommand(receipt.AttemptId, "observed", "codex-turn-" + turn);
                    await (wake.Message is null ? _ledger.WakeDeliveryAsync(wake.Id, observed, stop)
                        : _ledger.ThreadMessageDeliveryAsync(wake.Id, observed, stop)).ConfigureAwait(false);
                    Log("wake-pickup-confirmed", wake.Id + " " + turn);
                }
            } catch (Exception error) when (error is IOException or TimeoutException or HttpRequestException or
                System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException) {
                Log("wake-pickup-read-held", group.Key + " " + error.GetType().Name);
            }
        }
    }

    private async Task<(string Stage, string Evidence)> SendWakeToSessionAsync(CoordinationWake wake, CoordinationReturnBinding to,
        string text, CodexDeliveryMode mode, CancellationToken stop) {
        if (mode == CodexDeliveryMode.WakeAfterTurn)
            return await SendToSessionAsync(wake.Id, to, text, stop, usage: false, mode).ConfigureAwait(false);
        var remaining = wake.ExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return ("refused", "target-did-not-accept-before-deadline");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var maximum = TimeSpan.FromMinutes(1);
        deadline.CancelAfter(remaining < maximum ? remaining : maximum);
        try {
            return await SendToSessionAsync(wake.Id, to, text, deadline.Token, usage: false, mode, stop).ConfigureAwait(false);
        } catch (OperationCanceledException) when (!stop.IsCancellationRequested) {
            if (mode == CodexDeliveryMode.Queue) Defer(MessageRetryPrefix + wake.Id);
            return (mode == CodexDeliveryMode.Now ? "refused" : "not-submitted", "codex-native-check-timeout");
        }
    }

    private const string MessageRetryPrefix = "message-deliver:";

    /// <summary>The one-shot sender's permission mode and whether a SendMessage success then means the session has it. Under
    /// ask.claudeSenderMode "recipient" the sender runs in the recipient's recorded mode; under "default" it runs in the
    /// default mode. The desktop app holds a message from another mode for its user's approval, so a send counts only when
    /// the two modes match; with no recorded mode nothing is known.</summary>
    internal static (string? SenderMode, bool Matched) ClaudeDelivery(string policyMode, string? recipientMode) {
        var sender = policyMode == "recipient" ? recipientMode : null;
        return (sender, recipientMode is not null && (sender ?? "default") == recipientMode);
    }

    private string ReceiptFile(PendingReceipt receipt) =>
        Path.Combine(_settings.StateDirectory, "receipts", LocalFiles.Hash(receipt.Kind, receipt.RequestId, receipt.Generation, receipt.Number)[..32] + ".json");

    private void SaveReceipt(PendingReceipt receipt) => LocalFiles.WriteAtomic(ReceiptFile(receipt), JsonSerializer.Serialize(receipt));

    /// <summary>Saves a not-submitted receipt before the delivery begins and returns the uncertain one to save once it has.
    /// If the begin commits but its reply is lost, the next sweep releases the delivery instead of closing it unsent; once
    /// the uncertain receipt is saved, right before the send, a crash can no longer lead to a second send.</summary>
    private PendingReceipt Unsent(PendingReceipt sending) {
        SaveReceipt(sending with { Stage = "not-submitted", Evidence = "delivery-not-begun" });
        return sending;
    }

    /// <summary>Saves the outcome, then records it in the Ledger; if that fails the file stays and the next sweep retries it.</summary>
    private async Task RecordReceiptAsync(PendingReceipt receipt, CancellationToken stop) {
        SaveReceipt(receipt);
        await SendReceiptAsync(receipt, stop).ConfigureAwait(false);
        File.Delete(ReceiptFile(receipt));
    }

    private Task SendReceiptAsync(PendingReceipt r, CancellationToken stop) => r.Kind switch {
        "result" => _ledger.ResultReceiptAsync(r.RequestId, new CoordinationDeliveryCommand(r.Generation, new CoordinationDeliveryReceipt(r.AttemptId, r.Stage, r.Evidence)), stop),
        "wake" => _ledger.WakeDeliveryAsync(r.RequestId, new(r.AttemptId, r.Stage, r.Evidence) {
            QueueSendStartedAtUtc = r.QueueSendStartedAtUtc
        }, stop),
        "message" => _ledger.ThreadMessageDeliveryAsync(r.RequestId, new(r.AttemptId, r.Stage, r.Evidence) {
            QueueSendStartedAtUtc = r.QueueSendStartedAtUtc
        }, stop),
        _ => _ledger.QuestionDeliveryAsync(r.RequestId, r.Number, new("question", r.AttemptId, r.Stage, r.Evidence) {
            SendStartedAtUtc = r.QuestionSendStartedAtUtc
        }, stop)
    };

    /// <summary>Records receipts an earlier pass (or process) couldn't. A receipt the Ledger rejects (its delivery was never
    /// begun, or was already settled) is dropped.</summary>
    private async Task RetryReceiptsAsync(CancellationToken stop) {
        var folder = Path.Combine(_settings.StateDirectory, "receipts");
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.json")) {
            PendingReceipt? receipt;
            try { receipt = JsonSerializer.Deserialize<PendingReceipt>(File.ReadAllText(file)); }
            catch (JsonException) { receipt = null; }
            if (receipt is null) { File.Delete(file); continue; }
            if (_active.ContainsKey("result:" + receipt.RequestId + ":" + receipt.Generation) ||
                _active.ContainsKey("question:" + receipt.RequestId + "#" + receipt.Number) ||
                receipt.Kind is "wake" or "message" && _active.ContainsKey(receipt.Kind + ":" + receipt.RequestId)) continue;
            try {
                await SendReceiptAsync(receipt, stop).ConfigureAwait(false);
                Log("receipt-recorded", receipt.RequestId + " " + receipt.Stage);
            } catch (CoordinationCommandRejectedException error) {
                Log("receipt-dropped", receipt.RequestId + " " + error.Message);
            } catch (HttpRequestException error) when (receipt.Kind == "message" &&
                error.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized) {
                // Retain the receipt across a writer rollback while continuing the older feeds.
                continue;
            }
            File.Delete(file);
        }
    }

    /// <summary>Sends text into a session on this machine and records what it cost. Codex threads get a turn (or input
    /// steered into the running turn) through the app server; Claude sessions get a SendMessage from a one-shot sender.</summary>
    private async Task<(string Stage, string Evidence)> SendToSessionAsync(string requestId, CoordinationReturnBinding to, string text,
        CancellationToken stop, bool usage = true, CodexDeliveryMode mode = CodexDeliveryMode.Existing,
        CancellationToken? followToken = null) {
        var addressed = mode is CodexDeliveryMode.Now or CodexDeliveryMode.Queue;
        var retryKey = (addressed ? MessageRetryPrefix : "deliver:") + requestId;
        if (to.Provider == "claude") {
            // SendMessage addresses sessions by the name ListAgents shows; the asker supplied its own.
            ClaudeSendOutcome sent;
            var recorded = ClaudeSessionModes.Read(_settings.HookState, to.SessionId);
            var (senderMode, matched) = ClaudeDelivery(_policy.ClaudeSenderMode, recorded);
            try {
                sent = await _claude.SendAsync(to.Address ?? to.SessionId, text, _policy.ClaudeDeliveryModel, stop, senderMode).ConfigureAwait(false);
            }
            catch (ClaudeLaunchException error) {
                // The CLI didn't start, so nothing was sent: the delivery returns to pending and is retried after a pause.
                Log("delivery-not-submitted", requestId + " claude " + error.Message);
                Backoff(retryKey);
                return ("not-submitted", "claude-cli-unavailable");
            }
            if (usage) await RecordUsageAsync(requestId, "delivery", "claude", sent.Model, sent.Tokens, sent.CostUsd, to.SessionId, stop).ConfigureAwait(false);
            if (sent.Stage == "submitted") Succeeded(retryKey);
            if (sent.Failure is { } failure) Observe("claude", false, failure);
            else if (sent.Stage == "submitted") Observe("claude", true, "sent");
            if (sent.Stage == "not-submitted") {
                Defer(retryKey);
                // The CLI worked but the session didn't answer: it has ended or isn't open. The message waits for the
                // session's next turn (inbox hook), and is sent again only as often as the policy allows.
                if (sent.Failure is null) MarkUnreachable(requestId);
            }
            // Sent from another mode, the app may hold it for the user's approval and tells only the sender, which has exited.
            // A mode the session recorded during the send may not be the one the message met.
            if (sent.Stage == "submitted" && (!matched || ClaudeSessionModes.Read(_settings.HookState, to.SessionId) != recorded))
                return ("uncertain", "claude-may-be-held-for-approval");
            return (sent.Stage, sent.Evidence);
        }
        // One delivery per thread at a time. A turn this agent started stays open on its private server, which holds the
        // thread: a second delivery then would be refused by that server and queued where nothing reads it, so it waits.
        // The thread is reserved before the first await and released on every outcome except a started turn, whose
        // follower releases it when the turn or its server ends.
        if (!_following.TryAdd(to.SessionId, 0)) {
            Defer(retryKey);
            return (mode == CodexDeliveryMode.Now ? "refused" : "not-submitted", "codex-thread-busy-with-agent-turn");
        }
        var followed = false;
        try {
            var (delivery, server, watch) = await _codex.DeliverAsync(to.SessionId, text, stop, mode).ConfigureAwait(false);
            Succeeded(retryKey);
            if (delivery.Route is "queue" or "queue-app" or "queue-held" or "queue-parked") {
                if (usage) await RecordUsageAsync(requestId, "wake", "codex", delivery.Model, TurnTokens.None, null, to.SessionId, stop).ConfigureAwait(false);
                if (mode is CodexDeliveryMode.WakeAfterTurn or CodexDeliveryMode.Queue) {
                    var queueEvidence = delivery.Route switch {
                        "queue" => "codex-queued-resumed",
                        "queue-app" or "queue-held" => "codex-queued-for-holder",
                        _ => "codex-queued-not-resumed"
                    };
                    return ("queued", queueEvidence);
                }
                // A queued message the daemon resumed runs as the thread's next turn. One only parked in the queue (no
                // local daemon) may never run, so it is recorded as uncertain, never as delivered, and never sent again.
                // One left with the thread's holder counts once a new turn took it; until then it is unconfirmed.
                return delivery.Route switch {
                    "queue" => ("submitted", "codex-queued-resumed"),
                    "queue-app" => ("submitted", "codex-queued-in-app"),
                    "queue-held" => ("uncertain", "codex-queued-for-holder"),
                    _ => ("uncertain", "codex-queued-not-resumed")
                };
            }
            if (delivery.Route == "turn") {
                // Only a private server holds the thread for the whole turn; the app's daemon takes steered input meanwhile.
                followed = !server.Live;
                Start("wake:" + requestId + ":" + delivery.TurnId, () => FollowWakeAsync(requestId, to.SessionId, delivery, server, watch,
                    followToken ?? stop, usage));
            }
            else {
                await server.DisposeAsync().ConfigureAwait(false);
                if (usage) await RecordUsageAsync(requestId, "wake", "codex", delivery.Model, TurnTokens.None, null, to.SessionId, stop).ConfigureAwait(false);
            }
            return ("submitted", "codex-" + delivery.Route + "-" + delivery.TurnId);
        } catch (DeliveryUncertainException error) {
            Log("delivery-uncertain", requestId + " " + error.Message);
            return ("uncertain", "codex-delivery-unresolved");
        } catch (CodexDeliveryRefusedException error) {
            if (mode == CodexDeliveryMode.WakeAfterTurn &&
                error.Message is "codex-background-connection-unavailable" or "codex-background-resume-unavailable" or
                    "codex-background-queue-busy" or "codex-background-queue-unavailable") {
                Backoff(retryKey);
                return ("not-submitted", error.Message);
            }
            if (mode == CodexDeliveryMode.Queue && CodexRunner.PassingHold(error.Message)) {
                Defer(retryKey);
                return ("not-submitted", error.Message);
            }
            return ("refused", error.Message);
        } catch (CodexRpcException error) when (error.Message.Contains("is archived", StringComparison.OrdinalIgnoreCase)) {
            // An archived thread can't take input, and retrying won't change that: the delivery ends, unsent.
            Log("delivery-archived", requestId + " " + to.SessionId);
            return (addressed ? "refused" : "uncertain", "codex-thread-archived");
        } catch (CodexRpcException error) when (addressed &&
            (error.Message.Contains("thread not found", StringComparison.OrdinalIgnoreCase) ||
             error.Message.Contains("no rollout found", StringComparison.OrdinalIgnoreCase))) {
            return ("refused", "codex-thread-not-found");
        } catch (Exception error) when (error is IOException or TimeoutException or System.ComponentModel.Win32Exception or
            InvalidOperationException or System.Net.WebSockets.WebSocketException) {
            // Nothing reached the thread: the attempt returns to pending and is retried after a pause that grows each time.
            Log("delivery-not-submitted", requestId + " " + error.Message);
            Backoff(retryKey);
            return (mode == CodexDeliveryMode.Now ? "refused" : "not-submitted", "codex-thread-unreachable");
        } finally {
            if (!followed) _following.TryRemove(to.SessionId, out _);
        }
    }

    /// <summary>Follows the woken turn through its notifications to record its tokens, for at most the policy's window.</summary>
    private async Task FollowWakeAsync(string requestId, string sessionId, CodexDelivery delivery, CodexAppServer server, TurnWatch watch,
        CancellationToken stop, bool usage = true) {
        try { await FollowAsync(requestId, sessionId, delivery, server, watch, stop, usage).ConfigureAwait(false); }
        finally { if (!server.Live) _following.TryRemove(sessionId, out _); }
    }

    /// <summary>Codex threads with a turn this process started and still follows on its private server. Shared by the
    /// Ledger's and the local store's agent instances, which deliver to the same threads.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _following = new(StringComparer.OrdinalIgnoreCase);

    private async Task FollowAsync(string requestId, string sessionId, CodexDelivery delivery, CodexAppServer server, TurnWatch watch,
        CancellationToken stop, bool usage) {
        await using (server) {
            await Task.WhenAny(watch.Completed, server.Ended, Task.Delay(TimeSpan.FromMinutes(_policy.WakeUsageMinutes), stop)).ConfigureAwait(false);
            if (usage) await RecordUsageAsync(requestId, "wake", "codex", delivery.Model, watch.Tokens, null, sessionId, stop).ConfigureAwait(false);
            Log("wake-recorded", requestId + " " + watch.Tokens.Total + " tokens" + (watch.Completed.IsCompleted ? "" : " (partial)"));
            // Closing a private server ends its turn, so it stays open until the requester's turn finishes, the server exits on
            // its own (which ends the turn and frees the thread), or the service stops.
            if (!server.Live && !watch.Completed.IsCompleted)
                try { await Task.WhenAny(watch.Completed, server.Ended).WaitAsync(stop).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Attests the asking session as a current worker on this machine just before delivering to it, keeping an
    /// existing enrollment's identity unchanged.</summary>
    private async Task EnsureRecipientAsync(CoordinationReturnBinding to, CancellationToken stop) {
        var existing = (await _ledger.WorkerStatusAsync(to.Provider, to.SessionId, stop).ConfigureAwait(false)).Worker;
        await _ledger.WorkerAsync(new CoordinationWorker(existing?.Id ?? to.WorkerId, _machineId, to.Provider, true, null,
            DateTimeOffset.UtcNow, to.SessionId, existing?.WorkspaceId, existing?.Candidate, _bootId, existing?.TemporaryWorker ?? false),
            stop).ConfigureAwait(false);
    }

    /// <summary>Retires a finished helper: its thread idle and archived, its workspace empty and removed. Content left in
    /// the workspace holds retirement for review instead of being deleted.</summary>
    private async Task RetireAsync(CoordinationRetirement job, CancellationToken stop) {
        var b = job.Binding;
        var key = LocalFiles.Hash(b.RequestId, b.Generation, b.GrantId)[..24];
        // A helper this service didn't create has no run record here; its workspace can't be checked, so it stays held.
        if (RunRecord.Load(_settings.StateDirectory, b.RequestId, b.Generation) is not { ThreadId: { } thread } run ||
            thread != b.SessionId || run.RequestId != b.RequestId || run.Generation != b.Generation || run.GrantId != b.GrantId ||
            b.WorkspaceId != "ledger-workspace-" + LocalFiles.Hash(b.RequestId, b.Generation)[..40]) {
            Log("retirement-not-owned", b.RequestId);
            return;
        }
        var workspace = run.Workspace;
        if (_active.ContainsKey(RunKey(b.RequestId, b.Generation))) return;
        async Task Step(string stage, string evidence, bool clean = false, string? waitingOn = null) =>
            job = await _ledger.RetireAsync(new CoordinationRetirementReceipt(b, stage, evidence, !clean, !clean, waitingOn, job.Revision),
                stop).ConfigureAwait(false);
        if (job.Evidence.ContainsKey("verified")) {
            run.With(r => r with { Retired = true }).Save(_settings.StateDirectory);
            return;
        }
        // A Claude helper's turns are processes of its run; once the run has ended none is left, and its session is a file
        // Claude keeps for `claude --resume`, with nothing to archive.
        var claude = b.Provider == "claude";
        var checkpoint = CodexRunner.ArchiveTurn(run);
        if (!claude && checkpoint is null) {
            if (job.WaitingOn != "archive-checkpoint-changed")
                await Step("waiting", "archive-checkpoint-" + key, waitingOn: "archive-checkpoint-changed").ConfigureAwait(false);
            return;
        }
        if (!job.Evidence.ContainsKey("processes-released")) {
            var busy = claude
                ? run is { ProcessId: { } pid, ProcessStartedUtc: { } started } && !ClaudeRunner.StopLeftover(pid, started)
                : !await _codex.ArchivedHelperEndedAsync(b.SessionId, workspace, stop).ConfigureAwait(false) &&
                  !await _codex.IdleAsync(b.SessionId, stop).ConfigureAwait(false);
            if (busy) return;
            await Step("processes-released", (claude ? "claude-ended-" : "codex-idle-") + key).ConfigureAwait(false);
        }
        if (!job.Evidence.ContainsKey("descendants-resolved")) {
            try { await Step("descendants-resolved", "descendants-" + key).ConfigureAwait(false); }
            catch (CoordinationCommandRejectedException error) when (error.ErrorCode == "retirement-descendants-unresolved") { return; }
        }
        if (!job.Evidence.ContainsKey("archived")) {
            // Ledger writes above can wait while the user restores the chat. Probe again before recording the archive.
            if (!claude && !await _codex.ArchivedHelperEndedAsync(b.SessionId, workspace, stop, checkpoint).ConfigureAwait(false)) {
                if (!await _codex.IdleAsync(b.SessionId, stop).ConfigureAwait(false)) return;
                var hold = await _codex.ArchiveHelperAsync(run,
                    sending => run = (run with { ArchiveSubmitting = sending }).Save(_settings.StateDirectory), stop).ConfigureAwait(false);
                if (hold is not null) {
                    if (job.WaitingOn != hold) await Step("waiting", hold + "-" + key, waitingOn: hold).ConfigureAwait(false);
                    return;
                }
            }
            if (!claude && job.WaitingOn is { } wait && wait.StartsWith("archive-", StringComparison.Ordinal))
                await Step("resume", "archive-confirmed-" + key, waitingOn: wait).ConfigureAwait(false);
            await Step("archived", (claude ? "claude-session-kept-" : "codex-archived-") + key).ConfigureAwait(false);
        }
        const string review = "workspace-content-review";
        var marker = Path.Combine(workspace, ".ix-ledger-workspace.json");
        var content = Directory.Exists(workspace) &&
            Directory.EnumerateFileSystemEntries(workspace).Any(entry => !string.Equals(entry, marker, StringComparison.OrdinalIgnoreCase));
        if (content) {
            if (job.WaitingOn != review) {
                await Step("waiting", "workspace-content-" + key, waitingOn: review).ConfigureAwait(false);
                Log("retirement-held", b.RequestId + " " + workspace);
            }
            return;
        }
        if (job.WaitingOn == review) await Step("resume", "workspace-empty-" + key, waitingOn: review).ConfigureAwait(false);
        if (!job.Evidence.ContainsKey("source-preserved")) await Step("source-preserved", "workspace-empty-" + key, clean: true).ConfigureAwait(false);
        if (!job.Evidence.ContainsKey("workspace-released")) {
            // A user can reopen, resume and rearchive the helper while the workspace is held.
            const string changed = "archive-checkpoint-changed";
            if (!claude && !await _codex.ArchivedHelperEndedAsync(b.SessionId, workspace, stop, checkpoint).ConfigureAwait(false)) {
                if (job.WaitingOn != changed)
                    await Step("waiting", "workspace-checkpoint-" + key, waitingOn: changed).ConfigureAwait(false);
                Log("retirement-checkpoint-unconfirmed", b.RequestId);
                return;
            }
            if (File.Exists(marker)) File.Delete(marker);
            if (Directory.Exists(workspace)) Directory.Delete(workspace);
            if (job.WaitingOn == changed) await Step("resume", "workspace-confirmed-" + key, waitingOn: changed).ConfigureAwait(false);
            await Step("workspace-released", "workspace-removed-" + key, clean: true).ConfigureAwait(false);
        }
        await Step("verified", "retired-" + key, clean: true).ConfigureAwait(false);
        run.With(r => r with { Retired = true }).Save(_settings.StateDirectory);
        Log("helper-retired", b.RequestId);
    }
}
