using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Wakes: a session asks to be woken once, when a pull request's checks finish or after a delay, and ends its
/// turn. The service watches the checks without a model; the host on the session's machine delivers the wake once.</summary>
public sealed partial class CoordinationEngine {
    private static readonly Regex RepoName = new("^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant);
    private static bool WakeClosed(CoordinationWake wake) => wake.State is "delivered" or "uncertain" or "cancelled" or "refused";

    // Every session on a machine shares one client, so the limit is per session: a busy or closed session can't use up the
    // others' wakes. The client's own ceiling, for wakes and for pull request watches, only keeps the state bounded.
    private const int MaximumClientWakes = 1024;

    private bool WithinWakeLimit(string owner, string provider, string session, int replaced = 0) {
        var open = state.Wakes.Values.Where(w => w.Owner == owner && !WakeClosed(w)).ToArray();
        return open.Length - replaced < MaximumClientWakes &&
            open.Count(w => w.Provider == provider && w.MatchesSession(session)) - replaced < state.Policy.Ask.MaximumWakes;
    }

    private static bool CodexBackgroundHold(string? evidence) =>
        evidence is "codex-background-connection-unavailable" or "codex-background-resume-unavailable" or
            "codex-background-queue-busy" or "codex-background-queue-unavailable" or "codex-thread-busy" or
            "codex-thread-writer-held" or "codex-thread-state-unavailable";

    private static bool CodexQueueEvidence(string? evidence) =>
        evidence is "codex-queued-resumed" or "codex-queued-for-holder" or "codex-queued-not-resumed";

    // A message sent with mode now is settled by its own attempt and never left in a native queue.
    private static bool CodexMayQueue(CoordinationWake wake) =>
        wake.Provider == "codex" && wake.Message is null or { Mode: "queue" };

    private static bool QueuedCodexWake(CoordinationWake wake) => CodexMayQueue(wake) &&
        wake.State == "uncertain" && wake.Delivery is { Stage: "uncertain" } delivery && CodexQueueEvidence(delivery.EvidenceRef);

    // The writer or the sending host can lose the response after Codex accepts an input.
    internal static bool UnconfirmedCodexEvidence(string? evidence) =>
        evidence is "delivery-unconfirmed" or "delivery-interrupted" or "codex-delivery-unresolved";

    private static bool UnconfirmedCodexWake(CoordinationWake wake) =>
        CodexMayQueue(wake) && wake.State == "uncertain" &&
            wake.Delivery is { Stage: "uncertain" } delivery && UnconfirmedCodexEvidence(delivery.EvidenceRef);

    private static bool CodexWakeAwaitingPickup(CoordinationWake wake) => QueuedCodexWake(wake) || UnconfirmedCodexWake(wake);

    private static bool CodexWakeOccupiesQueue(CoordinationWake wake) =>
        wake.Provider == "codex" && (wake.Delivery is { Stage: "sending" } || CodexWakeAwaitingPickup(wake));

    private static string ClaudeClaim(CoordinationWake wake) => wake.Message is null
        ? CoordinationWakeDeliveryCommand.ClaudeNativeClaim : CoordinationWakeDeliveryCommand.ClaudeMessageClaim;

    private static string ClaudeQueued(CoordinationWake wake) => wake.Message is null
        ? "claude-hook-rewake" : CoordinationWakeDeliveryCommand.ClaudeMessageQueued;

    internal static bool QueuedClaudeWake(CoordinationWake wake) => wake.Provider == "claude" &&
        wake.State == "uncertain" && wake.Delivery is { Stage: "uncertain" } queued && queued.EvidenceRef == ClaudeQueued(wake);

    private static bool ClaudeWakeAwaitingObservation(CoordinationWake wake) => QueuedClaudeWake(wake) ||
        wake.Provider == "claude" && wake.Delivery is { Stage: "sending" or "uncertain" } claim &&
        (claim.EvidenceRef == ClaudeClaim(wake) || RolledBackClaudeMessage(wake, claim));

    // Older writers preserve the native attempt and checkpoint but replace its evidence on timeout.
    // Allow transcript observation only. Neither another send nor a queue receipt can settle this claim.
    private static bool RolledBackClaudeMessage(CoordinationWake wake, CoordinationDelivery claim) =>
        wake.Message is not null && wake.State == "uncertain" &&
        claim is { Stage: "uncertain", EvidenceRef: "delivery-unconfirmed", AtUtc: not null,
            QueueTranscriptStartByte: >= 0, AttemptId.Length: 40 } &&
        claim.AttemptId.StartsWith("message-", StringComparison.Ordinal) &&
        claim.AttemptId.AsSpan(8).IndexOfAnyExcept("0123456789abcdef".AsSpan()) < 0;

    // Keep the durable state readable by a rolled-back writer. Its watch and retention paths already
    // treat uncertain as terminal for sending, while a new writer can expose and confirm known queues.
    private static CoordinationWake WakeDeliveryView(CoordinationWake wake) => QueuedCodexWake(wake) || QueuedClaudeWake(wake)
        ? wake with { State = "queued", Delivery = wake.Delivery! with { Stage = "queued" } }
        : wake;

    /// <summary>Records a wake for a session on the caller's machine. An identical retry returns the existing wake; any
    /// other reuse of the id is rejected. A newer CI wake replaces any unsent one for that session and pull request.</summary>
    public CoordinationWake Wake(CoordinationWakeRequest request, CoordinationPrincipal caller) {
        Require(caller.Role == "client" && Id(caller.MachineId) && caller.RequesterId is null, "wake-role-denied");
        var ci = request?.Repo is not null || request?.Pr is not null;
        // "." and ".." are valid ids but can't be addressed in a URL path segment, so the wake routes could never reach them.
        Require(request is not null && Id(request.Id) && request.Id.Length <= 120 && request.Id is not ("." or "..") && Text(request.Prompt) &&
            request.SessionProvider is "codex" or "claude" && Id(request.SessionId) &&
            (request.SessionAddress is null || request.SessionAddress.Length is > 0 and <= 300 && !request.SessionAddress.Any(char.IsControl)) &&
            (ci ? request.Repo is { } repo && RepoName.IsMatch(repo) && request.Pr is > 0 && request.AfterMinutes is null
                : request.AfterMinutes is { } after && double.IsFinite(after) && after > 0 && after <= 7 * 24 * 60), "invalid-wake");
        var session = CoordinationSessions.Native(request!.SessionProvider, request.SessionId);
        if (state.Wakes.TryGetValue(request.Id, out var existing)) {
            Require(existing.Owner == caller.Id && existing.Provider == request.SessionProvider && existing.MatchesSession(session) &&
                existing.Address == request.SessionAddress && existing.Prompt == request.Prompt && existing.Repo == request.Repo &&
                existing.Pr == request.Pr && existing.AfterMinutes == request.AfterMinutes, "wake-id-conflict");
            return WakeDeliveryView(existing);
        }
        if (request.Repo is { } repository)
            Require(PrincipalCovers(caller, repository) && (configuredPrincipals is null ||
                WatchAuthorized(caller.Id, caller.MachineId, repository)), "project-not-authorized");
        var replaced = ci ? state.Wakes.Values.Where(w => Unsent(w) && SameCiTarget(w, caller.Id, caller.MachineId!,
            request.SessionProvider, session, request.Repo!, request.Pr!.Value)).ToArray() : [];
        // Due wakes count until delivered or expired. The count is taken after the replacement, so replacing a wake at the
        // limit is allowed.
        Require(WithinWakeLimit(caller.Id, request.SessionProvider, session, replaced.Length), "wake-limit-reached");
        foreach (var older in replaced)
            Close(older with { Outcome = "Replaced by wake " + request.Id + "." }, "cancelled", caller.Id);
        // A timed wake's only deadline is its time; the expiry applies to waiting for checks.
        var dueAt = ci ? (DateTimeOffset?)null : now.AddMinutes(request.AfterMinutes!.Value);
        var wake = new CoordinationWake(request.Id, caller.Id, caller.MachineId!, request.SessionProvider, session, request.SessionAddress,
            request.Prompt, request.Repo, request.Pr, now, dueAt, dueAt ?? now.AddHours(state.Policy.Ask.WakeExpiryHours),
            Order: state.Sequence + 1, AfterMinutes: request.AfterMinutes);
        state.Wakes[wake.Id] = wake;
        Note(wake.Id, "wake-requested", caller.Id, 0);
        ApplyWakes();
        return state.Wakes[wake.Id];
    }

    /// <summary>Reads one wake for its owner, the host that delivers it, or an operator.</summary>
    public CoordinationWake WakeStatus(string id, CoordinationPrincipal caller) {
        Require(state.Wakes.TryGetValue(id, out var wake) && WakeVisible(wake, caller), "wake-not-found");
        return WakeDeliveryView(wake);
    }

    private bool WakeVisible(CoordinationWake wake, CoordinationPrincipal caller) =>
        caller.Role == "operator" || caller.Id == wake.Owner || caller.Role == "host" &&
        caller.MachineId == wake.MachineId && !_deferredWatches.Contains(wake.Id);

    /// <summary>Cancels a wake that has not started delivery.</summary>
    public CoordinationWake CancelWake(string id, CoordinationPrincipal caller) {
        Require(state.Wakes.TryGetValue(id, out var wake) && (caller.Role == "operator" || caller.Id == wake.Owner), "wake-not-found");
        if (wake.State == "cancelled") return wake;
        Require(Unsent(wake), "wake-delivery-started");
        return Close(wake, "cancelled", caller.Id);
    }

    /// <summary>Every pull request that waiting wakes watch, for the service's checks reader. The wake limits keep the list
    /// bounded; each read is cached for a minute.</summary>
    public (string Repo, int Pr)[] WatchedPullRequests() => state.Wakes.Values
        .Where(w => w.State == "waiting" && w.Repo is not null && w.Pr is not null && CiAuthorized(w))
        .Select(w => (w.Repo!.ToLowerInvariant(), w.Pr!.Value)).Distinct().ToArray();

    /// <summary>Makes the waiting wakes on the pull request due with the checks' outcome. Called by the service once the
    /// checks on the current head have passed or one has failed, or the pull request is no longer open. Only wakes that existed when GitHub
    /// was read are covered: a wake registered after that read (perhaps after a new push) waits for a fresh one.</summary>
    public int ChecksFinished(string repo, int pr, string outcome, DateTimeOffset observedAtUtc) {
        Require(Text(outcome), "invalid-wake-outcome");
        var due = state.Wakes.Values.Where(w => w.State == "waiting" && w.Pr == pr && w.CreatedAtUtc <= observedAtUtc &&
            string.Equals(w.Repo, repo, StringComparison.OrdinalIgnoreCase) && CiAuthorized(w)).ToArray();
        foreach (var wake in due) MakeDue(wake, outcome);
        return due.Length;
    }

    private bool PrincipalCovers(CoordinationPrincipal principal, string project) =>
        (principal.WithProjectPolicy(state.Policy) with {
            RepositoryAliases = RepositoryAliases ?? principal.RepositoryAliases,
            ExplicitRepositoryProjects = ExplicitRepositoryProjects ?? principal.ExplicitRepositoryProjects,
            RepositoryCatalogAvailable = RepositoryCatalogAvailable
        }).AllowsProject(project);

    internal bool HostsCover(string? machine, string project) {
        // Delivery is machine-wide. During credential rotation every host credential for that
        // machine must be in scope, including a replacement that has not sent its first observation.
        var hosts = configuredPrincipals?.Where(p => p.Role == "host" && p.MachineId == machine).ToArray();
        return hosts is { Length: > 0 } && hosts.All(p => PrincipalCovers(p, project));
    }

    internal bool WatchAuthorized(string owner, string? machine, string project) =>
        HostsCover(machine, project) && configuredPrincipals!.Any(p =>
            p.Role == "client" && p.Id == owner && p.MachineId == machine && PrincipalCovers(p, project));

    // Per transaction only. Re-evaluate the current catalog before each delivery or claim.
    private readonly HashSet<string> _deferredWatches = new(StringComparer.Ordinal);

    internal void DeferProjectWatch(CoordinationWake wake) {
        _deferredWatches.Add(wake.Id);
        if (wake.State == "due" && state.PendingProjectWatches is { } watches &&
            watches[wake.Id] is { DeferredSince: null } current)
            watches[wake.Id] = current with { DeferredSince = now };
    }

    internal void ResumeProjectWatch(CoordinationWake wake) {
        if (state.PendingProjectWatches is not { } watches ||
            watches[wake.Id] is not { DeferredSince: { } since } current) return;
        watches[wake.Id] = current with { DeferredSince = null };
        if (wake.State == "due" && wake.DueAtUtc is { } due && now > since)
            state.Wakes[wake.Id] = wake with { DueAtUtc = due + (now - since) };
    }

    internal void RevokeProjectWatch(CoordinationWake wake) =>
        Close(wake with { Outcome = null }, "cancelled", "service");

    internal void ProjectChanged(CoordinationWake wake) =>
        MakeDue(wake, "A watched project update changed. Read the current evidence before acting.");

    private void ExpireCiWake(CoordinationWake wake) =>
        MakeDue(wake, "The checks on " + wake.Repo + "#" + wake.Pr + " did not finish within " +
            Minutes(wake.ExpiresAtUtc - wake.CreatedAtUtc) + "; this wake expired.");

    private void MakeDue(CoordinationWake wake, string outcome, string? evidence = null) {
        // The first CI result starts the pickup window. A retry or another head cannot extend it.
        var first = wake.Pr is not null ? wake.DueAtUtc : null;
        if (first is not null) evidence ??= RearmedNotice;
        var due = first ?? now;
        state.Wakes[wake.Id] = wake with { State = "due", Outcome = outcome, DueAtUtc = due, Order = state.Sequence + 1 };
        Note(wake.Id, "wake-due", "service", 0, evidence);
    }

    private CoordinationWake Close(CoordinationWake wake, string closed, string principal) {
        wake = wake with { State = closed, ClosedAtUtc = now };
        WakeTable(wake)[wake.Id] = wake;
        Note(wake.Id, "wake-" + closed, principal, 0,
            wake.Message != null && wake.Delivery is { Stage: "observed" or "submitted" or "refused" } &&
            CoordinationThreadMessageOrigin.IsDiscussionNotice(wake.Id) ? "discussion-notice" : null);
        return wake;
    }

    private Dictionary<string, CoordinationWake> WakeTable(CoordinationWake wake) =>
        wake.Message is null ? state.Wakes : state.ThreadMessages;

    /// <summary>Timed wakes fall due, wakes past their expiry are delivered as expired, due wakes no session picks up are
    /// closed, a delivery left sending past the
    /// policy's wait becomes uncertain (never resent), and closed wakes are dropped after the retention period.</summary>
    internal void ApplyWakes() {
        var unconfirmed = TimeSpan.FromMinutes(state.Policy.Ask.DeliveryUnconfirmedMinutes);
        var retain = TimeSpan.FromDays(state.Policy.RetainFinishedDays);
        foreach (var wake in state.Wakes.Values.Concat(state.ThreadMessages.Values).ToArray()) {
            if (wake.Message is null && _deferredWatches.Contains(wake.Id)) continue;
            if (wake.State == "waiting" && wake.Message is not null) {
                if (wake.ExpiresAtUtc <= now) Close(wake with { Outcome = "original-observation-expired" }, "refused", "service");
            } else if (wake.State == "waiting" && wake.Repo is null && wake.DueAtUtc is { } at && at <= now)
                MakeDue(wake, "The " + Minutes(at - wake.CreatedAtUtc) + " you asked to wait have passed.");
            else if (wake.State == "waiting" && wake.Repo is not null && wake.ExpiresAtUtc <= now)
                ExpireCiWake(wake);
            else if (wake.State == "due" && wake.Delivery is { Stage: "sending", AtUtc: { } since } && now - since > unconfirmed)
                Close(wake with { Delivery = wake.Delivery with { Stage = "uncertain", EvidenceRef =
                    ClaudeWakeAwaitingObservation(wake) ? ClaudeClaim(wake) : "delivery-unconfirmed" } }, "uncertain", "service");
            else if (wake.Message is null && wake.State == "due" && wake.AfterMinutes is null && wake.Repo is null &&
                wake.Id.StartsWith("pr-note-", StringComparison.Ordinal) && wake.ExpiresAtUtc <= now &&
                wake.Delivery is null or { Stage: "held" })
                Close(wake with { Outcome = "pr-notice-expired" }, "refused", "service");
            // The session may never open again, so a due wake gets the same time to be picked up as it had to fall due.
            else if (wake.Message is null && wake.State == "due" && wake.Delivery is null or { Stage: "held" } &&
                PickupExpired(wake))
                Close(wake with { Outcome = "wake-not-picked-up" }, "refused", "service");
            else if (wake.Message is not null && wake.State == "due" && wake.Delivery is null or { Stage: "held" }) {
                var reason = !MessageMachineEnabled(wake.MachineId) ? "target-machine-unavailable"
                    : wake.ExpiresAtUtc <= now ? "target-did-not-accept-before-deadline" : null;
                if (reason is not null) Close(wake with { Delivery = null, Outcome = reason }, "refused", "service");
            }
            else if (WakeClosed(wake) && wake.ClosedAtUtc is { } closed && now - closed > retain)
                WakeTable(wake).Remove(wake.Id);
        }
    }

    private bool PickupExpired(CoordinationWake wake) =>
        wake.DueAtUtc is { } due && now - due >= TimeSpan.FromHours(state.Policy.Ask.WakeExpiryHours);

    private static string Minutes(TimeSpan span) => span.TotalMinutes < 120
        ? Math.Round(span.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture) + " minutes"
        : Math.Round(span.TotalHours, 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " hours";

    /// <summary>Due wakes the calling host has to deliver: those for sessions on its machine, not yet sending. The inbox
    /// hook names its own session, so other sessions' backlog can't page its wakes out of reach.</summary>
    public CoordinationWakePage WakesToDeliver(CoordinationPrincipal caller, long afterOrder, string? sessionId = null) {
        Require(caller.Role == "host", "wakes-role-denied");
        var occupiedCodexSessions = state.Wakes.Values.Where(w => w.MachineId == caller.MachineId && CodexWakeOccupiesQueue(w))
            .Select(w => w.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return WakePage(state.Wakes.Values.Where(w => w.Order > afterOrder && w.State == "due" && w.MachineId == caller.MachineId &&
            !_deferredWatches.Contains(w.Id) && (w.Pr is null || !PickupExpired(w) && CiAuthorized(w)) && (sessionId is null || w.MatchesSession(sessionId)) &&
            (w.Provider != "codex" || !occupiedCodexSessions.Contains(w.SessionId)) &&
            w.Delivery is null or { Stage: "held" }));
    }

    // Watch authorization gates new sends. After a send, the original claimant can
    // reconcile the selector-free notice just like an ordinary wake.
    /// <summary>Reads queued Codex wakes this host may confirm by observing the recipient's history.</summary>
    internal static CoordinationWakePage WakesAwaitingCodexPickup(CoordinationState state, CoordinationPrincipal caller, long afterOrder) {
        Require(caller.Role == "host", "wakes-role-denied");
        return WakePage(state.Wakes.Values.Concat(state.ThreadMessages.Values).Where(w => w.Order > afterOrder &&
            w.MachineId == caller.MachineId && (w.Message is null || caller.AllowsProject(w.Message.Project)) &&
            w.Delivery?.Host == caller.Id && CodexWakeAwaitingPickup(w)).Select(WakeDeliveryView));
    }

    internal static CoordinationWakePage WakesAwaitingClaudePickup(CoordinationState state, CoordinationPrincipal caller, long? beforeOrder, string session) {
        Require(caller.Role == "host", "wakes-role-denied");
        // The latest Stop hook is most likely to confirm recently submitted wakes.
        return WakePage(state.Wakes.Values.Where(w => (beforeOrder is null || w.Order < beforeOrder) && w.MachineId == caller.MachineId &&
            w.Delivery?.Host == caller.Id &&
            w.MatchesSession(session) && ClaudeWakeAwaitingObservation(w)).Select(WakeDeliveryView), newestFirst: true);
    }

    internal static CodexArchiveGuard CodexArchiveGuardFor(CoordinationState state, CoordinationPrincipal caller, Guid threadId,
        ILookup<string, CoordinationChange>? noticeHistory = null) {
        Require(caller is { Role: "host", MachineId.Length: > 0 } && threadId != Guid.Empty, "wakes-role-denied");
        bool Target(string machine, string provider, string session) => machine == caller.MachineId && provider == "codex" &&
            Guid.TryParse(session, out var exact) && exact == threadId;
        bool ReturnTo(CoordinationReturnBinding? binding) =>
            binding is not null && Target(binding.MachineId, binding.Provider, binding.SessionId);
        bool ParticipantPending(DiscussionParty party) => Target(party.Machine, party.Provider, party.SessionId);
        var checkedAt = DateTimeOffset.UtcNow;
        var ledgerTurns = state.Wakes.Values.Concat(state.ThreadMessages.Values)
            .Where(wake => wake.Delivery?.Host == caller.Id && Target(wake.MachineId, wake.Provider, wake.SessionId))
            .Select(wake => CodexArchiveGuard.DeliveredTurn(wake.Delivery!.EvidenceRef)).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var otherInput = state.Discussions.Values.Any(d =>
                (d.View.State == "agreed" || d.View.State is "open" or "needs-owner" && d.View.ExpiresAtUtc > checkedAt) &&
                (ParticipantPending(d.View.Initiator) || ParticipantPending(d.View.Peer))) ||
            state.Wakes.Values.Concat(state.ThreadMessages.Values).Any(wake =>
                wake.State is "waiting" or "due" or "queued" or "uncertain" && Target(wake.MachineId, wake.Provider, wake.SessionId)) ||
            state.PrWatches.Values.Any(entry =>
                (entry.View.State == "watching" || entry.Pending is { Length: > 0 }) &&
                    Target(entry.Machine, entry.Request.SessionProvider, entry.Request.SessionId) ||
                entry.Request.NotifyOwnerOnBaseChange && entry.Pending?.Any(notice => notice.Events.Contains("base-changed") &&
                    notice.BaseOwner is { SessionId: not null } owner && Target(owner.Machine, owner.Provider, owner.SessionId)) == true) ||
            state.Work.Values.Any(work => !Terminal.Contains(work.State) && ReturnTo(work.Request.ReturnTo)) ||
            state.Bindings.Values.Any(binding => Target(binding.MachineId, binding.Provider, binding.SessionId) &&
                state.Work.TryGetValue(binding.RequestId, out var work) && Occupied.Contains(work.State)) ||
            state.Work.Values.Any(work => Occupied.Contains(work.State) && work.Assignee is { } workerId &&
                state.Workers.TryGetValue(workerId, out var worker) && worker.SessionId is { } session &&
                Target(worker.MachineId, worker.Provider, session));
        if (otherInput) return new(true) { LedgerTurns = ledgerTurns };
        DateTimeOffset? latest = null;
        // Legacy journal rows lack a notice number. Match newest first and never reuse a receipt.
        var evidence = noticeHistory?.ToDictionary(group => group.Key, group => (
            Through: group.Max(c => c.AtUtc),
            Sends: group.Where(c => c.Stage == "question-uncertain")
                .GroupBy(c => (c.Generation, c.Principal, c.EvidenceRef))
                .ToDictionary(g => g.Key, g => new Queue<DateTimeOffset>(g.Select(c => c.AtUtc).OrderDescending()))));
        foreach (var question in state.Questions.Values.Where(q => q.Kind == "notice" && q.Pickup?.TurnId == null)
                     .OrderByDescending(q => q.AskedAtUtc)) {
            if (!state.Work.TryGetValue(question.RequestId, out var work) || !ReturnTo(work.Request.ReturnTo) ||
                question.Delivery?.Stage == "submitted" && !AwaitingCodexQuestionPickup(question)) continue;
            // A notice is informational. It may have been sent while the task was still queued (generation zero).
            // Preserve Pending for ordinary archive and require journal proof even if the client supplied a send time.
            if (!Terminal.Contains(work.State) || question.Generation < 0 || question.Generation > work.Generation ||
                question.AskedAtUtc == default || question.Pickup != null ||
                question.Delivery is not { Stage: "uncertain", AttemptId.Length: > 0, Host.Length: > 0, EvidenceRef.Length: > 0 } delivery ||
                evidence == null || !evidence.TryGetValue(question.RequestId, out var receipts) ||
                !receipts.Sends.TryGetValue((question.Generation, delivery.Host, delivery.EvidenceRef), out var sends) ||
                !sends.TryDequeue(out var sentAt) || sentAt < question.AskedAtUtc)
                return new(true) { LedgerTurns = ledgerTurns };
            // Use the latest possible instant for this request, including ambiguous extra receipts.
            var through = receipts.Through;
            if (delivery.AtUtc > through) through = delivery.AtUtc.Value;
            if (latest is null || through > latest) latest = through;
        }
        foreach (var result in state.ResultOutbox.Values) {
            if (result.ConsumedAtUtc is not null || !ReturnTo(result.ReturnTo)) continue;
            state.Work.TryGetValue(result.RequestId, out var owner);
            if (result.State == Unverified && owner is not null &&
                state.Goals.TryGetValue(owner.Request.GoalId, out var goal) && !goal.Paused && !goal.Stopped) continue;
            if (result.State != "uncertain" || owner is null || !Terminal.Contains(owner.State) ||
                result.Generation != owner.Generation || result.ResultRef != owner.ResultRef ||
                result.HeldOn != null || string.IsNullOrEmpty(result.AttemptId) ||
                result.SendingAtUtc is not { } sent || sent == default)
                return new(true) { LedgerTurns = ledgerTurns };
            if (latest is null || sent > latest) latest = sent;
        }
        return new(latest.HasValue) { LedgerTurns = ledgerTurns, UncertainResultsThroughUtc = latest };
    }

    private static CoordinationWakePage WakePage(IEnumerable<CoordinationWake> wakes, bool newestFirst = false) {
        var ordered = newestFirst ? wakes.OrderByDescending(w => w.Order) : wakes.OrderBy(w => w.Order);
        var items = ordered.Take(17).ToArray();
        return new(items.Take(16).ToArray(), items.Length > 16 ? items[15].Order : null);
    }

    /// <summary>Starts or records one wake delivery by the host on the session's machine. A sending or uncertain attempt is
    /// never restarted; only a negative observation (not-submitted) or a pre-send hold permits a new attempt id.</summary>
    public CoordinationWake RecordWakeDelivery(string id, CoordinationWakeDeliveryCommand command, CoordinationPrincipal caller) =>
        RecordSessionDelivery(state.Wakes, id, command, caller);

    internal CoordinationWake RecordWakeDelivery(string id, CoordinationWakeDeliveryCommand command, CoordinationPrincipal caller,
        long? expectedOrder) => RecordSessionDelivery(state.Wakes, id, command, caller, expectedOrder);

    internal CoordinationWake RecordThreadMessageDelivery(string id, CoordinationWakeDeliveryCommand command, CoordinationPrincipal caller) =>
        RecordSessionDelivery(state.ThreadMessages, id, command, caller);

    private CoordinationWake RecordSessionDelivery(Dictionary<string, CoordinationWake> table, string id,
        CoordinationWakeDeliveryCommand command, CoordinationPrincipal caller, long? expectedOrder = null) {
        Require(table.TryGetValue(id, out var wake) && caller.Role == "host" && wake.MachineId == caller.MachineId,
            "wake-delivery-owner-conflict");
        Require(wake.Message is not null || !_deferredWatches.Contains(id), "project-directory-unavailable");
        Require(wake.Message is null || caller.AllowsProject(wake.Message.Project), "project-not-authorized");
        var nativeClaim = command.Stage == "sending" && command.EvidenceRef == ClaudeClaim(wake);
        var claudeWake = wake.Provider == "claude";
        var claudeMessage = claudeWake && wake.Message is not null;
        if (claudeMessage) {
            Require(command.Stage switch {
                "sending" => nativeClaim && command.QueueTranscriptStartByte is >= 0,
                "queued" => command.EvidenceRef == ClaudeQueued(wake) && command.QueueTranscriptStartByte is >= 0 &&
                    (wake.Delivery?.Stage == "observed" || wake.Delivery?.QueueTranscriptStartByte == command.QueueTranscriptStartByte),
                "observed" => command.EvidenceRef is { } turn && turn.StartsWith("claude-turn-", StringComparison.Ordinal) &&
                    Guid.TryParseExact(turn["claude-turn-".Length..], "D", out var observed) && observed != Guid.Empty,
                "held" or "not-submitted" => true,
                _ => false
            }, "invalid-delivery-stage");
        }
        Require(Id(command.AttemptId) && (command.EvidenceRef is null || Id(command.EvidenceRef)) &&
            (command.QueueSendStartedAtUtc is null || command.Stage == "queued") &&
            (!nativeClaim || claudeWake) && (command.QueueTranscriptStartByte is null ||
                command.QueueTranscriptStartByte >= 0 && claudeWake && (command.Stage == "queued" || nativeClaim)), "invalid-wake-delivery");
        var current = wake.Delivery;
        if (command.Stage == "observed") {
            Require(current is not null && current.AttemptId == command.AttemptId && current.Host == caller.Id,
                "delivery-attempt-conflict");
            var prefix = wake.Provider + "-turn-";
            Require((CodexMayQueue(wake) || claudeWake) && wake.Provider is "codex" or "claude" &&
                command.EvidenceRef is { } evidence && evidence.StartsWith(prefix, StringComparison.Ordinal) &&
                evidence.Length > prefix.Length, "invalid-delivery-stage");
            if (current.Stage == "observed" && current.EvidenceRef == command.EvidenceRef) return wake;
            Require(CodexWakeAwaitingPickup(wake) || ClaudeWakeAwaitingObservation(wake), "delivery-needs-reconciliation");
            var delivered = Close(wake with { Delivery = new(command.AttemptId, "observed", caller.Id, command.EvidenceRef, now) },
                "delivered", caller.Id);
            ReleaseReplies(wake, caller);
            return delivered;
        }
        if (command.Stage == "sending") {
            // Reject stale inbox pages before taking ownership. A crashed hook cannot
            // otherwise prove that it never printed the replacement.
            Require(expectedOrder is null || expectedOrder == wake.Order, "wake-order-changed");
            if (current is { Stage: "sending" } && current.AttemptId == command.AttemptId && current.Host == caller.Id) return wake;
            Require(CiAuthorized(wake), "project-not-authorized");
            Require(wake.Pr is null || !PickupExpired(wake), "wake-pickup-expired");
            Require(wake.Message is null || wake.ExpiresAtUtc > now, "message-delivery-expired");
            Require(wake.Message is null || NoticeAllowed(wake),
                "discussion-paused");
            Require(wake.Message is null || MessageMachineEnabled(wake.MachineId), "target-machine-unavailable");
            Require(wake.State == "due" && current is null or { Stage: "held" } && current?.AttemptId != command.AttemptId,
                "delivery-needs-reconciliation");
            Require(wake.Message is not null || wake.Provider != "codex" ||
                !state.Wakes.Values.Any(other => other.Id != wake.Id && other.MachineId == wake.MachineId &&
                    string.Equals(other.SessionId, wake.SessionId, StringComparison.OrdinalIgnoreCase) && CodexWakeOccupiesQueue(other)),
                "codex-wake-awaiting-pickup");
            wake = wake with { Delivery = new(command.AttemptId, "sending", caller.Id,
                nativeClaim ? ClaudeClaim(wake) : null, now) {
                    QueueTranscriptStartByte = command.QueueTranscriptStartByte
                } };
        } else if (command.Stage == "held") {
            if (current is { Stage: "held" } && current.EvidenceRef == command.EvidenceRef) return wake;
            Require(wake.State == "due" && current is null or { Stage: "held" } && command.EvidenceRef is not null, "delivery-needs-reconciliation");
            wake = wake with { Delivery = new(command.AttemptId, "held", caller.Id, command.EvidenceRef) };
        } else {
            Require((command.Stage is "submitted" or "uncertain" or "not-submitted" ||
                command.Stage == "queued" && (CodexMayQueue(wake) && CodexQueueEvidence(command.EvidenceRef) ||
                    wake.Provider == "claude" && command.EvidenceRef == ClaudeQueued(wake)) ||
                wake.Message is not null && command.Stage == "refused") && command.EvidenceRef is not null, "invalid-delivery-stage");
            if (current is not null && current.AttemptId == command.AttemptId && current.Stage == command.Stage)
                return WakeDeliveryView(wake);
            if (command.Stage == "not-submitted" && current is { Stage: "held" } && current.AttemptId == command.AttemptId &&
                current.Host == caller.Id && current.EvidenceRef == command.EvidenceRef) return wake;
            if (command.Stage == "queued" && current is not null && current.AttemptId == command.AttemptId &&
                current.Host == caller.Id && current.EvidenceRef == command.EvidenceRef && (QueuedCodexWake(wake) || QueuedClaudeWake(wake)))
                return WakeDeliveryView(wake);
            if (command.Stage == "queued" && current is { Stage: "observed" } &&
                current.AttemptId == command.AttemptId && current.Host == caller.Id) return wake;
            // A later receipt can settle the same unconfirmed attempt. Only evidence
            // that it was never submitted returns the wake to the sendable state.
            var unconfirmedCodex = UnconfirmedCodexWake(wake);
            var unprintedClaude = claudeMessage && wake.State == "uncertain" &&
                current is { Stage: "uncertain", EvidenceRef: CoordinationWakeDeliveryCommand.ClaudeMessageClaim } &&
                command.EvidenceRef == CoordinationWakeDeliveryCommand.ClaudeMessageQueued;
            var confirmedUnsent = (unconfirmedCodex || unprintedClaude) && command.Stage == "not-submitted";
            var confirmedStart = unconfirmedCodex && command.Stage == "submitted" &&
                command.EvidenceRef.StartsWith("codex-turn-", StringComparison.Ordinal) &&
                command.EvidenceRef.Length > "codex-turn-".Length;
            Require(current is not null && current.AttemptId == command.AttemptId && current.Host == caller.Id &&
                (current.Stage == "sending" || confirmedUnsent || confirmedStart || command.Stage == "queued" &&
                    (unconfirmedCodex || current is { Stage: "uncertain" } && current.EvidenceRef == ClaudeClaim(wake))),
                "delivery-attempt-conflict");
            if (command.Stage == "not-submitted") {
                wake = wake with { Delivery = wake.Message?.Mode == "queue" || wake.Message is null && wake.Provider == "codex" && CodexBackgroundHold(command.EvidenceRef)
                    ? new(command.AttemptId, "held", caller.Id, command.EvidenceRef) : null };
                if (confirmedUnsent) wake = wake with { State = "due", ClosedAtUtc = null };
                // A replacement may have arrived while this host owned the send.
                if (wake is { Repo: { } repo, Pr: { } pr } && state.Wakes.Values.FirstOrDefault(other =>
                    other.Order > wake.Order && other.CreatedAtUtc >= wake.CreatedAtUtc &&
                    SameCiTarget(other, wake.Owner, wake.MachineId, wake.Provider, wake.SessionId, repo, pr)) is { } newer)
                    return Close(wake with { Outcome = "Replaced by wake " + newer.Id + "." }, "cancelled", "service");
            }
            else {
                var storedStage = command.Stage == "queued" ? "uncertain" : command.Stage;
                var at = command.QueueSendStartedAtUtc;
                if (command.Stage == "uncertain" && CodexMayQueue(wake) &&
                    UnconfirmedCodexEvidence(command.EvidenceRef)) at = current.AtUtc;
                if (command.Stage == "submitted") ReleaseReplies(wake, caller);
                return WakeDeliveryView(Close(wake with { Delivery = new(command.AttemptId, storedStage, caller.Id, command.EvidenceRef, at) {
                            QueueTranscriptStartByte = command.QueueTranscriptStartByte
                        } },
                    command.Stage == "submitted" ? "delivered" : storedStage, caller.Id));
            }
        }
        table[id] = wake;
        Note(id, "wake-" + command.Stage, caller.Id, 0, command.EvidenceRef);
        return wake;
    }

    /// <summary>Replies to a message wait until it has certainly arrived.</summary>
    private void ReleaseReplies(CoordinationWake original, CoordinationPrincipal caller) {
        if (original.Message is null) return;
        foreach (var reply in state.ThreadMessages.Values.Where(r => r.State == "waiting" && r.Message?.ReplyTo == original.Id &&
            r.ExpiresAtUtc > now).ToArray()) {
            state.ThreadMessages[reply.Id] = reply with { State = "due", DueAtUtc = now, Outcome = null, Order = state.Sequence + 1 };
            Note(reply.Id, "thread-message-ready", caller.Id, 0);
        }
    }
}
