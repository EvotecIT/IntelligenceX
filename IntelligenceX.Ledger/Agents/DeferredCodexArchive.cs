using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.OpenAI.Auth;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    private async Task SweepDeferredArchivesAsync(CancellationToken token) {
        if (!File.Exists(_settings.ReporterConfig)) return;
        var settings = JsonSerializer.Deserialize<ReporterSettings>(
            await File.ReadAllTextAsync(_settings.ReporterConfig, token).ConfigureAwait(false), LedgerJson.Options);
        if (settings is null || settings.MachineId != _machineId) return;
        var archive = new DeferredCodexArchive(CodexCli.Resolve(_settings.CodexExecutable),
            async (thread, ct) => (await CodexThreadInputAsync(thread, ct).ConfigureAwait(false)).Pending,
            (path, ct) => WorkspaceHeld(_settings.StateDirectory, path, ct) ||
                WorkspaceHeld(Path.Combine(LocalCoordination.Folder(_settings), "agent"), path, ct));
        await new DeferredArchiveStore(settings).SweepAsync(archive.ProcessAsync, DateTimeOffset.UtcNow, token, archive.CleanupAsync)
            .ConfigureAwait(false);
    }

    /// <summary>Whether a Codex chat still has input on its way in either store (a wake, a message, a watch, a discussion,
    /// a result or question for it), and the turns Ledger deliveries started in it. Archiving such a chat would drop
    /// that input. The instance serving the local store reaches the shared Ledger through the machine's own client.</summary>
    private async Task<CodexArchiveGuard> CodexThreadInputAsync(Guid thread, CancellationToken token) {
        var served = await _ledger.CodexArchiveGuardAsync(thread, token).ConfigureAwait(false);
        CodexArchiveGuard other;
        if (_cachesPolicy) {
            other = await LocalCoordination.CodexArchiveGuardAsync(_settings with { StateDirectory = _settings.HookState }, thread, token)
                .ConfigureAwait(false);
        } else {
            using var shared = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(_settings.CoordinationConfig));
            other = await shared.CodexArchiveGuardAsync(thread, token).ConfigureAwait(false);
        }
        return Combine(served, other);
    }

    /// <summary>Both stores' guards as one: input pending in either, and the turns deliveries from either started.</summary>
    internal static CodexArchiveGuard Combine(CodexArchiveGuard first, CodexArchiveGuard second) =>
        new(first.Pending || second.Pending) {
            LedgerTurns = [.. first.LedgerTurns.Union(second.LedgerTurns, StringComparer.Ordinal)],
            UncertainResultsThroughUtc = first.Pending && first.UncertainResultsThroughUtc is null ||
                second.Pending && second.UncertainResultsThroughUtc is null ? null :
                first.UncertainResultsThroughUtc > second.UncertainResultsThroughUtc ? first.UncertainResultsThroughUtc :
                    second.UncertainResultsThroughUtc ?? first.UncertainResultsThroughUtc
        };

    private static bool WorkspaceHeld(string stateDirectory, string workspace, CancellationToken token, RunRecord? except = null) {
        var folder = Path.Combine(stateDirectory, "runs");
        if (!Directory.Exists(folder)) return false;
        foreach (var file in Directory.EnumerateFiles(folder, "*.json")) {
            token.ThrowIfCancellationRequested();
            if (file.EndsWith(".tokens.json", StringComparison.Ordinal)) continue;
            if (LocalFiles.ReadShared(file) is not { } json) continue;
            var run = JsonSerializer.Deserialize<RunRecord>(json) ?? throw new InvalidDataException("A Ledger workspace receipt is unavailable.");
            if (except != null && run.RequestId == except.RequestId && run.Generation == except.Generation &&
                run.GrantId == except.GrantId && run.ThreadId == except.ThreadId && run.Workspace == except.Workspace) continue;
            if (!run.Retired && (ArchiveCleanupStore.Contains(workspace, run.Workspace) ||
                ArchiveCleanupStore.Contains(run.Workspace, workspace))) return true;
        }
        return false;
    }
}

/// <summary>Archives through Codex on the owning machine. Only a definite writer refusal permits another attempt.</summary>
internal sealed class DeferredCodexArchive(string executable, Func<Guid, CancellationToken, Task<bool>> pendingLedgerWork,
    Func<string, CancellationToken, bool> workspaceHeld) {
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(4);

    internal static string NativeSourceRoot() => SourceRootRecord.CreateStableId(
        "codex", UsageSourceKind.LocalLogs, Path.GetFullPath(CodexAuthStore.ResolveCodexHome()));

    internal static async Task<string> CaptureTurnAsync(Guid threadId, string? cwd, string executable, CancellationToken token) {
        await using var native = await CodexAppServer.OpenPrivateAsync(CodexCli.Resolve(executable), token).ConfigureAwait(false);
        var target = Target(threadId);
        if (cwd is null || !await MatchesChatAsync(native, threadId, cwd, token).ConfigureAwait(false))
            throw new InvalidDataException("Codex did not confirm the registered chat's working directory.");
        var turn = await LatestTurnAsync(native, target, token).ConfigureAwait(false);
        return IsCompleted(turn) && Field(turn, "id") is { Length: > 0 } id
            ? id : throw new InvalidDataException("The latest native turn must be completed before registering an archive.");
    }

    internal async Task<string> ProcessAsync(DeferredArchiveRequest job, DeferredArchiveAttempt attempt) {
        var token = attempt.Token;
        if (job.Target.SourceRootId != NativeSourceRoot()) return "native-source-unavailable";
        var threadId = job.Target.ThreadId;
        var cwd = job.Target.WorkingDirectory;
        await using var native = await CodexAppServer.OpenPrivateAsync(executable, token).ConfigureAwait(false);
        attempt.ReportProgress();
        if (await ArchiveListedAsync(native.CallAsync, threadId, cwd, attempt).ConfigureAwait(false))
            return await ConfirmArchiveAsync(native.CallAsync, job, attempt).ConfigureAwait(false);
        if (job.MayHaveSent) return "archive-unconfirmed";
        if (!await MatchesChatAsync(native, threadId, cwd, token).ConfigureAwait(false)) return "checkpoint-changed";
        var target = Target(threadId);
        var turn = await LatestTurnAsync(native, target, token).ConfigureAwait(false);
        if (Field(turn, "id") is not { Length: > 0 } first) return "native-status-unavailable";
        if (first != job.TurnId) return "checkpoint-changed";
        if (!IsCompleted(turn)) return "waiting-for-turn";
        attempt.ReportProgress();
        if (ArchiveCleanupStore.PathState(cwd) != "directory-present") return "checkout-status-unavailable";
        if (await ArchiveCheckout.CaptureAsync(cwd, token).ConfigureAwait(false) != job.Checkout) return "checkpoint-changed";
        if (job.Checkout is { } checkout && await checkout.HoldAsync(attempt).ConfigureAwait(false) is { } hold) return hold;
        attempt.ReportProgress();

        if (await HasOtherChatAsync(native, new JsonObject { ["ancestorThreadId"] = threadId.ToString("D") }, attempt).ConfigureAwait(false))
            return "waiting-for-descendants";
        if (await HasOtherChatAsync(native, new JsonObject { ["attachedToThreadId"] = threadId.ToString("D") }, attempt).ConfigureAwait(false))
            return "waiting-for-descendants";
        if (job.Target.Worktree is { } worktree && await WorktreeHeldAsync(native.CallAsync, job, worktree, attempt).ConfigureAwait(false))
            return "waiting-for-worktree";
        var goal = await native.CallAsync("thread/goal/get", target, CallTimeout, token).ConfigureAwait(false);
        if (!goal.TryGetProperty("goal", out var currentGoal)) return "native-status-unavailable";
        if (currentGoal.ValueKind != JsonValueKind.Null && Field(currentGoal, "status") != "complete") return "waiting-for-goal";
        attempt.ReportProgress();
        if (await CodexArchiveLocalWork.HoldAsync(CodexAuthStore.ResolveCodexHome(), threadId, token).ConfigureAwait(false) is { } localHold)
            return localHold;
        attempt.ReportProgress();
        if (await pendingLedgerWork(threadId, token).ConfigureAwait(false)) return "waiting-for-ledger";
        var queue = await CodexQueueReader.ReadOneAsync(native.CallAsync, threadId, token).ConfigureAwait(false);
        if (queue.Pending > 0) return "waiting-for-queue";
        if (queue is not { State: "known", Complete: true, Pending: 0 }) return "native-status-unavailable";
        attempt.ReportProgress();
        if (!await MatchesChatAsync(native, threadId, cwd, token).ConfigureAwait(false)) return "checkpoint-changed";
        if (await ArchiveCheckout.CaptureAsync(cwd, token).ConfigureAwait(false) != job.Checkout) return "checkpoint-changed";
        if (job.Checkout is { } checkedOut && await checkedOut.LocalChangesHoldAsync(token).ConfigureAwait(false) is { } localChanges)
            return localChanges;
        if (job.Helper is { } helper) {
            if (job.DeleteWorktree || job.Target.Scratch.Length != 0 || !helper.ValidFor(threadId, job.TurnId))
                return "checkpoint-changed";
            if (!await helper.ConfirmAsync(cwd, token).ConfigureAwait(false)) {
                // A manual archive can race the live-row check. Verify the same lineage and native turn without sending.
                if (!await helper.ConfirmAsync(cwd, token, archived: true).ConfigureAwait(false)) return "checkpoint-changed";
                return await ConfirmArchiveAsync(native.CallAsync, job, attempt).ConfigureAwait(false);
            }
        }
        turn = await LatestTurnAsync(native, target, token).ConfigureAwait(false);
        if (Field(turn, "id") != job.TurnId || !IsCompleted(turn)) return "checkpoint-changed";

        // The archive RPC has no conditional turn or queue parameter. Use the private native server so
        // an existing writer can refuse the operation, and persist the attempt before sending it.
        token.ThrowIfCancellationRequested();
        attempt.RecordSending();
        try {
            await native.CallAsync("thread/archive", target, CallTimeout, token).ConfigureAwait(false);
        } catch (CodexRequestNotSentException) {
            return "archive-not-sent";
        } catch (CodexRpcException error) when (error.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase)) {
            return "waiting-for-writer";
        }
        return await ArchiveListedAsync(native.CallAsync, threadId, cwd, attempt).ConfigureAwait(false)
            ? await ConfirmArchiveAsync(native.CallAsync, job, attempt).ConfigureAwait(false) : "archive-unconfirmed";
    }

    internal static Task<bool> WorktreeHeldAsync(Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request,
        DeferredArchiveRequest job, string worktree, DeferredArchiveAttempt attempt) =>
        // A requester may still be using the same checkout. A helper has no deletion authority,
        // but the app may remove a managed attachment during its own archive operation.
        job.Helper != null && !job.DeleteWorktree
            ? HasNativeWorktreeAsync(request, job.Target.ThreadId, worktree, false, attempt)
            : FindThreadAsync(request, new JsonObject { ["archived"] = false },
                thread => UsesCheckout(thread, job.Target.ThreadId, worktree), attempt.Token, attempt.ReportProgress);

    internal static async Task<string> ConfirmArchiveAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request,
        DeferredArchiveRequest job, DeferredArchiveAttempt attempt) {
        if (job.Helper is null) return "archived";
        var id = job.Target.ThreadId;
        // Each snapshot ends with the archive listing. A restored chat still reports its completed turn.
        async Task<string> CheckAsync() {
            var turn = await LatestTurnAsync(request, Target(id), attempt.Token).ConfigureAwait(false);
            if (!IsCompleted(turn)) return "archive-unconfirmed";
            if (Field(turn, "id") != job.TurnId) return "checkpoint-changed";
            return await ArchiveListedAsync(request, id, job.Target.WorkingDirectory, attempt).ConfigureAwait(false)
                ? "archived" : "archive-unconfirmed";
        }
        var first = await CheckAsync().ConfigureAwait(false);
        return first == "archived" ? await CheckAsync().ConfigureAwait(false) : first;
    }

    internal async Task<string> CleanupAsync(DeferredArchiveRequest job, DeferredArchiveAttempt attempt) {
        if (!job.CleanupPending || job.Checkout is not { Linked: true } checkout ||
            job.WorktreeIdentity is not { } identity ||
            !ArchiveCheckout.SamePath(job.Target.Worktree, checkout.Root) || job.Target.SourceRootId != NativeSourceRoot())
            return "held:checkout-identity-unconfirmed";
        var token = attempt.Token;
        var rootState = ArchiveCleanupStore.PathState(checkout.Root);
        var registrationState = ArchiveCleanupStore.PathState(checkout.GitDirectory);
        var codexHome = CodexAuthStore.ResolveCodexHome();
        var recovering = rootState == "absent" &&
            ArchiveCleanupStore.PathState(checkout.ObservedRecoveryPath(identity)) != "absent";
        if (!recovering && registrationState == "absent" && checkout.IsRemoved()) return "deleted";
        if (job.WorktreeCleanup == "waiting-native-worktree" ||
            ArchiveCleanupStore.Contains(Path.Combine(codexHome, "worktrees"), checkout.Root)) {
            // The app may remove the directory and registration in separate steps. Once the app owns cleanup, keep
            // observing even if its attachment no longer appears. A replacement registration still holds the receipt.
            if (rootState is not ("absent" or "directory-present") || registrationState is not ("absent" or "directory-present"))
                return "held:checkout-changed";
            var observedIdentity = registrationState == "directory-present" ? checkout.ReadDeletionIdentity() : null;
            if (observedIdentity == identity) return "waiting-native-worktree";
            if (observedIdentity is not null || ArchiveCleanupStore.PathState(checkout.GitDirectory) != "absent")
                return "held:checkout-changed";
            return !recovering && checkout.IsRemoved() ? "deleted" : "waiting-native-worktree";
        }
        if (!recovering && (rootState != "directory-present" || registrationState != "directory-present" ||
            checkout.ReadDeletionIdentity() != identity ||
            await ArchiveCheckout.CaptureAsync(checkout.Root, token).ConfigureAwait(false) != checkout))
            return "held:checkout-changed";

        var threadId = job.Target.ThreadId;
        await using var native = await CodexAppServer.OpenPrivateAsync(executable, token).ConfigureAwait(false);
        async Task<bool> WorkspaceInUse(CancellationToken ct) {
            if (workspaceHeld(checkout.Root, ct) || ClaudeUsesCheckout(checkout.Root, ct) ||
                !await ArchiveListedAsync(native.CallAsync, threadId, job.Target.WorkingDirectory, attempt).ConfigureAwait(false)) return true;
            return await FindThreadAsync(native.CallAsync, new JsonObject { ["archived"] = false, ["includeAttachedThreads"] = true },
                async thread => {
                    if (UsesCheckout(thread, threadId, checkout.Root)) return true;
                    var owner = Guid.Parse(Field(thread, "id")!);
                    return owner != threadId && await HasNativeWorktreeAsync(native.CallAsync, owner, checkout.Root, true, attempt).ConfigureAwait(false);
                }, ct, attempt.ReportProgress).ConfigureAwait(false);
        }

        if (recovering) return await checkout.RecycleLinkedAsync(identity, attempt, WorkspaceInUse).ConfigureAwait(false);
        if (await checkout.HoldAsync(attempt).ConfigureAwait(false) is { } hold) return "held:" + hold;
        if (await HasNativeWorktreeAsync(native.CallAsync, threadId, checkout.Root, false, attempt).ConfigureAwait(false)) return "waiting-native-worktree";
        attempt.ReportProgress();
        if (await CodexArchiveLocalWork.HoldAsync(codexHome, threadId, token).ConfigureAwait(false) is { } localHold)
            return "held:" + localHold;
        if (await pendingLedgerWork(threadId, token).ConfigureAwait(false)) return "held:ledger-work-pending";
        if (!await ArchiveListedAsync(native.CallAsync, threadId, job.Target.WorkingDirectory, attempt).ConfigureAwait(false))
            return "held:archive-unconfirmed";
        var turn = await LatestTurnAsync(native, Target(threadId), token).ConfigureAwait(false);
        if (!IsCompleted(turn) || Field(turn, "id") != job.TurnId) return "held:archive-turn-changed";
        return await checkout.RecycleLinkedAsync(identity, attempt, WorkspaceInUse).ConfigureAwait(false);
    }

    private static readonly InMemoryRawArtifactStore ClaudeObservations = new();

    internal static bool ClaudeUsesCheckout(string checkout, CancellationToken token, RunRecord? owner = null, DateTimeOffset? approved = null) {
        // Several retirements can arrive together. Share parsed observations, always checking for changed logs.
        lock (ClaudeObservations) return ReadClaudeUsers(checkout, token, owner, approved);
    }

    private static bool ReadClaudeUsers(string checkout, CancellationToken token, RunRecord? owner, DateTimeOffset? approved) {
        var roots = LocalAgentWorkStateService.DiscoverRoots().Where(root => root.ProviderId == "claude" && root.SourceKind == UsageSourceKind.LocalLogs);
        var snapshot = LocalAgentWorkStateService.ReadLocal(roots, cancellationToken: token,
            options: new AgentWorkOptions { ActiveWithin = null, LocalSourcesOnly = true, Cache = ClaudeObservations });
        if (snapshot.Diagnostics.Any(diagnostic => diagnostic.Code == "unreadable-source"))
            throw new InvalidDataException("Local Claude workspace coverage is unavailable.");
        return snapshot.Sessions.Any(session => ClaudeSessionHolds(session, checkout, owner, approved));
    }

    internal static bool ClaudeSessionHolds(AgentSessionState session, string checkout, RunRecord? owner, DateTimeOffset? approved) {
        if (owner is { Phase: "done", Bound: true, ThreadId.Length: > 0 } && session.Id == owner.ThreadId) {
            // A stopped helper can leave a transcript with an open turn. New activity, a surviving
            // process, or an incomplete process identity all keep the workspace protected.
            // A user can resume the same session outside Ledger, independently of the original PID.
            if (session.State is AgentWorkState.Running or AgentWorkState.WaitingOnPerson ||
                session.LastActivityAtUtc is not { } last || !(last < approved)) return true;
            if (owner.ProcessId is null && owner.ProcessStartedUtc is null) return false;
            if (owner.ProcessId is not { } pid || owner.ProcessStartedUtc is not { } started) return true;
            try {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                return !process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - started.UtcDateTime).TotalSeconds) <= 2;
            } catch (ArgumentException) { return false; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        }
        return !session.IsArchived && session.WorkingDirectory is { } path &&
            ArchiveCleanupStore.TryNormalize(path, out var normalized, allowRootOrUnc: true) && ArchiveCleanupStore.Contains(checkout, normalized) &&
            (session.State is AgentWorkState.Running or AgentWorkState.WaitingOnPerson || session.LastTurnOutcome == AgentTurnOutcome.Incomplete);
    }

    internal static async Task<bool> HasNativeWorktreeAsync(Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request,
        Guid thread, string checkout, bool includeUnmanaged,
        DeferredArchiveAttempt attempt) {
        var parameters = Target(thread);
        parameters["limit"] = 100;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (true) {
            var result = await request("thread/attachment/list", parameters, CallTimeout, attempt.Token).ConfigureAwait(false);
            if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Native Codex attachment ownership is unavailable.");
            foreach (var attachment in data.EnumerateArray()) {
                if (Field(attachment, "attachmentType") is not { Length: > 0 } type)
                    throw new InvalidDataException("A native Codex attachment has no type.");
                if (type is not ("worktree" or "archived_worktree")) continue;
                if (!ArchiveCleanupStore.TryNormalize(Field(attachment, "identityKey"), out var path))
                    throw new InvalidDataException("A native Codex worktree attachment has an unavailable path.");
                if (!ArchiveCleanupStore.Contains(checkout, path) && !ArchiveCleanupStore.Contains(path, checkout)) continue;
                if (includeUnmanaged || type == "archived_worktree" || !attachment.TryGetProperty("payload", out var payload) ||
                    payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("managed", out var managed) ||
                    managed.ValueKind != JsonValueKind.False) return true;
            }
            attempt.ReportProgress();
            if (!result.TryGetProperty("nextCursor", out var next))
                throw new InvalidDataException("Native Codex attachment ownership could not be fully checked.");
            if (next.ValueKind == JsonValueKind.Null) return false;
            if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 } cursor || !cursors.Add(cursor))
                throw new InvalidDataException("Native Codex attachment ownership could not be fully checked.");
            parameters["cursor"] = cursor;
        }
    }

    private static JsonObject Target(Guid threadId) => new() { ["threadId"] = threadId.ToString("D") };

    internal static string? Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static async Task<bool> MatchesChatAsync(CodexAppServer native, Guid threadId, string cwd, CancellationToken token) {
        var target = Target(threadId);
        target["includeTurns"] = false;
        var result = await native.CallAsync("thread/read", target, CallTimeout, token).ConfigureAwait(false);
        if (!result.TryGetProperty("thread", out var thread) || Field(thread, "id") is not { } id || !Guid.TryParse(id, out var exact) ||
            exact != threadId || Field(thread, "cwd") is not { } actual)
            throw new InvalidDataException("Codex did not confirm the exact chat and working directory.");
        return ArchiveCheckout.SamePath(actual, cwd);
    }

    private static Task<JsonElement> LatestTurnAsync(CodexAppServer native, JsonObject target, CancellationToken token) =>
        LatestTurnAsync(native.CallAsync, target, token);

    internal static async Task<JsonElement> LatestTurnAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, JsonObject target, CancellationToken token) {
        var parameters = (JsonObject)target.DeepClone();
        parameters["limit"] = 1;
        parameters["sortDirection"] = "desc";
        parameters["itemsView"] = "notLoaded";
        var result = await request("thread/turns/list", parameters, CallTimeout, token).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Object && result.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 1
            ? data[0] : default;
    }

    private static bool IsCompleted(JsonElement turn) => Field(turn, "status") == "completed" &&
        turn.TryGetProperty("completedAt", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var time) && time > 0;

    internal static bool UsesCheckout(JsonElement thread, Guid target, string checkout) {
        if (!Guid.TryParse(Field(thread, "id"), out var observed))
            throw new InvalidDataException("A native chat has an unavailable identity.");
        if (observed == target) return false;
        if (!ArchiveCleanupStore.TryNormalize(Field(thread, "cwd"), out var path, allowRootOrUnc: true))
            throw new InvalidDataException("A native chat has an unavailable working directory.");
        return ArchiveCleanupStore.Contains(checkout, path);
    }

    internal static Task<bool> ArchiveListedAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request,
        Guid id, string cwd, DeferredArchiveAttempt attempt) =>
        // The registered chat is already indexed. An exact native lookup avoids scanning archived rollout files.
        FindThreadAsync(request, new JsonObject { ["archived"] = true, ["includedThreadIds"] = new JsonArray(id.ToString("D")) },
            thread => Guid.TryParse(Field(thread, "id"), out var observed) && observed == id &&
                ArchiveCheckout.SamePath(Field(thread, "cwd"), cwd), attempt.Token, attempt.ReportProgress);

    private static Task<bool> HasOtherChatAsync(CodexAppServer native, JsonObject filter, DeferredArchiveAttempt attempt) =>
        FindThreadAsync(native.CallAsync, filter, _ => true, attempt.Token, attempt.ReportProgress);

    internal static Task<bool> FindThreadAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request,
        JsonObject filter, Func<JsonElement, bool> matches, CancellationToken token, Action? historyProgress = null) =>
        FindThreadAsync(request, filter, thread => Task.FromResult(matches(thread)), token, historyProgress);

    internal static async Task<bool> FindThreadAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request,
        JsonObject filter, Func<JsonElement, Task<bool>> matches, CancellationToken token, Action? historyProgress = null) {
        filter["limit"] = 100;
        // A private server defaults to its configured provider. The owning chat and other checkout users can use different ones.
        filter["modelProviders"] = new JsonArray();
        filter["sourceKinds"] = new JsonArray("cli", "exec", "appServer", "vscode", "subAgent", "subAgentReview",
            "subAgentCompact", "subAgentThreadSpawn", "subAgentOther", "unknown");
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        // Keep the same live scan while Codex returns valid continuation pages. Never reuse a cursor on a retry.
        while (true) {
            token.ThrowIfCancellationRequested();
            filter["cursor"] = cursor;
            var result = await request("thread/list", filter, CallTimeout, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                !result.TryGetProperty("nextCursor", out var next))
                throw new InvalidDataException("Codex archive status is unavailable.");
            var found = false;
            foreach (var thread in data.EnumerateArray()) {
                if (!await matches(thread).ConfigureAwait(false)) continue;
                found = true;
                break;
            }
            if (found || next.ValueKind == JsonValueKind.Null) {
                historyProgress?.Invoke();
                return found;
            }
            if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 } key || !cursors.Add(key)) break;
            cursor = key;
            historyProgress?.Invoke();
        }
        throw new InvalidDataException("Codex archive history could not be fully checked.");
    }
}
