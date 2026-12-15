using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private const int ImmediateDeliverySeconds = 30;
    internal bool ThreadMessageIdRetired { get; init; }

    internal CoordinationThreadMessageStatus SendThreadMessage(CoordinationThreadMessageRequest request,
        CoordinationPrincipal caller, bool idRetired, string? replyTo = null, bool discussion = false) {
        Require(caller.Role == "client" && Id(caller.MachineId) && caller.RequesterId is null, "message-role-denied");
        // Each refusal names the field to change, so a caller can correct it instead of guessing.
        Require(request is not null, "invalid-message");
        request = request! with { Project = CoordinationProjects.ProjectKey(request.Project) };
        if (request.Provider is "codex" or "claude" && request.SessionId is not null)
            request = request with { SessionId = CoordinationSessions.Native(request.Provider, request.SessionId) };
        if (request.SenderProvider is "codex" or "claude" && request.SenderSessionId is not null)
            request = request with { SenderSessionId = CoordinationSessions.Native(request.SenderProvider, request.SenderSessionId) };
        Require(Id(request!.Id) && request.Id.Length <= 120 && request.Id is not ("." or ".."), "invalid-message-id");
        Require(discussion || !CoordinationThreadMessageOrigin.IsDiscussionNotice(request.Id), "invalid-message-id");
        Require(ProjectId(request.Project), "invalid-message-project");
        Require(Id(request.Machine), "invalid-message-machine");
        Require(request.Provider is "codex" or "claude", "invalid-message-provider");
        Require(Guid.TryParseExact(request.SessionId, "D", out var recipient) && recipient != Guid.Empty, "invalid-message-session");
        Require(request.SenderProvider is "codex" or "claude" && Guid.TryParseExact(request.SenderSessionId, "D", out var sender) && sender != Guid.Empty,
            "invalid-message-sender");
        Require(Text(request.Text), "invalid-message-text");
        Require(request.Mode is "now" or "queue", "invalid-message-mode");
        Require(caller.AllowsProject(request.Project), "project-not-authorized");
        var session = recipient.ToString("D");
        var origin = new CoordinationThreadMessageOrigin(request.Project, caller.MachineId!, request.SenderProvider,
            Guid.Parse(request.SenderSessionId).ToString("D"), request.Mode, replyTo);
        if (state.ThreadMessages.TryGetValue(request.Id, out var existing)) {
            Require(existing.Owner == caller.Id && existing.Message is { } previous &&
                caller.ProjectKey(previous.Project) == caller.ProjectKey(origin.Project) &&
                previous with { Project = origin.Project } == origin && existing.MachineId == request.Machine &&
                existing.Provider == request.Provider && existing.SessionId == session && existing.Prompt == request.Text,
                "message-id-conflict");
            return ThreadMessageView(existing);
        }
        Require(!idRetired, "message-id-retired");
        origin = origin with { Project = caller.ProjectKeyForSubmission(origin.Project) };
        Require(state.ThreadMessages.Values.Count(w => w.Owner == caller.Id && !WakeClosed(w)) <
            state.Policy.Ask.MaximumWakes, "message-limit-reached");
        var refusal = MessageMachineEnabled(request.Machine) ? null : "target-machine-unavailable";
        if (refusal is null && request.Mode == "now" && !Fresh(request.Machine)) refusal = "target-machine-offline";
        var expiry = request.Mode == "now" ? now.AddSeconds(ImmediateDeliverySeconds) : now.AddHours(state.Policy.Ask.WakeExpiryHours);
        var delivery = new CoordinationWake(request.Id, caller.Id, request.Machine, request.Provider, session, null, request.Text,
            null, null, now, now, expiry, State: refusal is null ? "due" : "refused", Outcome: refusal,
            Order: state.Sequence + 1, ClosedAtUtc: refusal is null ? null : now) { Message = origin };
        // Claude can compose a reply before its Stop hook confirms the original turn.
        // Do not expose that reply to a delivery host until the original has native evidence.
        // Keep DueAtUtc and Repo null. A rolled-back writer only advances waiting timers or PR watches.
        if (refusal is null && replyTo != null && state.ThreadMessages[replyTo].State != "delivered")
            delivery = delivery with { State = "waiting", DueAtUtc = null, Outcome = "awaiting-original-observation" };
        state.ThreadMessages[request.Id] = delivery;
        Note(request.Id, "thread-message-accepted", caller.Id, 0, refusal);
        return ThreadMessageView(delivery);
    }

    internal CoordinationThreadMessageStatus ReplyToThreadMessage(string id, CoordinationThreadMessageReply reply,
        CoordinationPrincipal caller, bool idRetired) {
        Require(state.ThreadMessages.TryGetValue(id, out var original) && original.Message is { } &&
            !CoordinationThreadMessageOrigin.IsDiscussionNotice(id) &&
            (original.State == "delivered" || reply.Mode == "queue" && (ClaudeWakeAwaitingObservation(original) || CodexMayQueue(original) && CodexWakeOccupiesQueue(original))) &&
            original.MachineId == caller.MachineId &&
            original.Provider == reply.SenderProvider && Guid.TryParseExact(reply.SenderSessionId, "D", out var sender) &&
            original.SessionId == sender.ToString("D"), "message-reply-recipient-conflict");
        var from = original.Message!;
        return SendThreadMessage(new(reply.Id, from.Project, from.Machine, from.Provider, from.SessionId,
            reply.Text, reply.Mode, reply.SenderProvider, reply.SenderSessionId), caller, idRetired, id);
    }

    /// <summary>Withdraws a message whose delivery hasn't begun. One already handed to the session's client can't be recalled.</summary>
    internal CoordinationThreadMessageStatus CancelThreadMessage(string id, CoordinationPrincipal caller) {
        Require(state.ThreadMessages.TryGetValue(id, out var message) && message.Message is { } origin &&
            !CoordinationThreadMessageOrigin.IsDiscussionNotice(id) &&
            (caller.Role == "operator" || caller.Id == message.Owner && caller.AllowsProject(origin.Project)), "message-not-found");
        if (message.State == "cancelled") return ThreadMessageView(message);
        Require(message.State is "waiting" or "due" || message.Delivery is not (null or { Stage: "held" }), "message-already-closed");
        Require(message.State is "waiting" or "due" && message.Delivery is null or { Stage: "held" }, "message-delivery-started");
        return ThreadMessageView(Close(message with { Delivery = null, Outcome = "cancelled-by-sender" }, "cancelled", caller.Id));
    }

    internal CoordinationThreadMessageStatus ThreadMessageStatus(string id, CoordinationPrincipal caller) {
        Require(state.ThreadMessages.TryGetValue(id, out var message) && message.Message is { } origin &&
            (caller.Role == "operator" || caller.Id == message.Owner && caller.AllowsProject(origin.Project)),
            "message-not-found");
        return ThreadMessageView(message);
    }

    internal CoordinationWakePage ThreadMessagesToDeliver(CoordinationPrincipal caller, long afterOrder, string? claudeSession = null) {
        Require(caller.Role == "host", "messages-role-denied");
        if (!MessageMachineEnabled(caller.MachineId)) return new([], null);
        var items = state.ThreadMessages.Values.Where(w => w.Order > afterOrder && w.State == "due" && w.MachineId == caller.MachineId &&
            NoticeAllowed(w) &&
            (claudeSession == null || w.Provider == "claude" && w.MatchesSession(claudeSession)) &&
            w.ExpiresAtUtc > now && caller.AllowsProject(w.Message!.Project) &&
            w.Delivery is null or { Stage: "held" }).OrderBy(w => w.Order).Take(17).ToArray();
        return new(items.Take(16).ToArray(), items.Length > 16 ? items[15].Order : null);
    }

    internal static CoordinationWakePage PendingClaudeMessages(IEnumerable<CoordinationWake> messages, CoordinationPrincipal caller,
        long? beforeOrder, string session) {
        Require(caller.Role == "host", "messages-role-denied");
        return WakePage(messages.Where(w => (beforeOrder is null || w.Order < beforeOrder) &&
            w.MachineId == caller.MachineId && w.Delivery?.Host == caller.Id && w.MatchesSession(session) &&
            w.Message is { } message && caller.AllowsProject(message.Project) && ClaudeWakeAwaitingObservation(w))
            .Select(WakeDeliveryView), newestFirst: true);
    }

    private bool MessageMachineEnabled(string? machineId) =>
        state.Policy.Machines.Any(machine => machine.Id == machineId && machine.Enabled);

    private static CoordinationThreadMessageStatus ThreadMessageView(CoordinationWake message) => new(message.Id,
        message.MachineId, message.Provider, message.SessionId, message.Message!.Mode,
        message.State == "waiting" ? "held" : QueuedClaudeWake(message) || QueuedCodexWake(message) ? "queued" : message.State == "due" ? message.Delivery?.Stage switch {
            "sending" => "sending",
            "held" when message.Provider == "claude" => "held",
            "held" => "queued",
            _ => "accepted"
        } : message.State, message.Delivery?.EvidenceRef ?? message.Outcome);
}
