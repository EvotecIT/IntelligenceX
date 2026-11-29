using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private const int ImmediateDeliverySeconds = 30;
    internal bool ThreadMessageIdRetired { get; init; }

    internal CoordinationThreadMessageStatus SendThreadMessage(CoordinationThreadMessageRequest request,
        CoordinationPrincipal caller, bool idRetired, string? replyTo = null) {
        Require(caller.Role == "client" && Id(caller.MachineId) && caller.RequesterId is null, "message-role-denied");
        Require(request is not null && Id(request.Id) && request.Id.Length <= 120 &&
            request.Id is not ("." or "..") && Id(request.Project) && Id(request.Machine) &&
            request.Provider is "codex" or "claude" && request.SenderProvider is "codex" or "claude" &&
            Guid.TryParseExact(request.SessionId, "D", out _) && Guid.TryParseExact(request.SenderSessionId, "D", out _) &&
            Text(request.Text) && request.Mode is "now" or "queue", "invalid-message");
        Require(caller.Projects.Contains(request.Project, StringComparer.Ordinal), "project-not-authorized");
        var session = request.SessionId.ToLowerInvariant();
        var origin = new CoordinationThreadMessageOrigin(request.Project, caller.MachineId!, request.SenderProvider,
            request.SenderSessionId.ToLowerInvariant(), request.Mode, replyTo);
        if (state.ThreadMessages.TryGetValue(request.Id, out var existing)) {
            Require(existing.Owner == caller.Id && existing.Message == origin && existing.MachineId == request.Machine &&
                existing.Provider == request.Provider && existing.SessionId == session && existing.Prompt == request.Text,
                "message-id-conflict");
            return ThreadMessageView(existing);
        }
        Require(!idRetired, "message-id-retired");
        Require(state.ThreadMessages.Values.Count(w => w.Owner == caller.Id && !WakeClosed(w)) <
            state.Policy.Ask.MaximumWakes, "message-limit-reached");
        var refusal = state.Policy.Machines.Any(machine => machine.Id == request.Machine && machine.Enabled)
            ? request.Provider == "codex" ? null : "native-delivery-unavailable"
            : "target-machine-unavailable";
        if (refusal is null && request.Mode == "now" && !Fresh(request.Machine)) refusal = "target-machine-offline";
        var expiry = request.Mode == "now" ? now.AddSeconds(ImmediateDeliverySeconds) : now.AddHours(state.Policy.Ask.WakeExpiryHours);
        var delivery = new CoordinationWake(request.Id, caller.Id, request.Machine, request.Provider, session, null, request.Text,
            null, null, now, now, expiry, State: refusal is null ? "due" : "refused", Outcome: refusal,
            Order: state.Sequence + 1, ClosedAtUtc: refusal is null ? null : now) { Message = origin };
        state.ThreadMessages[request.Id] = delivery;
        Note(request.Id, "thread-message-accepted", caller.Id, 0, refusal);
        return ThreadMessageView(delivery);
    }

    internal CoordinationThreadMessageStatus ReplyToThreadMessage(string id, CoordinationThreadMessageReply reply,
        CoordinationPrincipal caller, bool idRetired) {
        Require(state.ThreadMessages.TryGetValue(id, out var original) && original.Message is { } &&
            original.State is "delivered" or "queued" && original.MachineId == caller.MachineId &&
            original.Provider == reply.SenderProvider && Guid.TryParseExact(reply.SenderSessionId, "D", out var sender) &&
            original.SessionId == sender.ToString("D"), "message-reply-recipient-conflict");
        var from = original.Message!;
        var sent = SendThreadMessage(new(reply.Id, from.Project, from.Machine, from.Provider, from.SessionId,
            reply.Text, reply.Mode, reply.SenderProvider, reply.SenderSessionId), caller, idRetired, id);
        if (original.State == "queued")
            Close(original with { Delivery = original.Delivery! with { Stage = "submitted", EvidenceRef = "recipient-replied" } },
                "delivered", caller.Id);
        return sent;
    }

    internal CoordinationThreadMessageStatus ThreadMessageStatus(string id, CoordinationPrincipal caller) {
        Require(state.ThreadMessages.TryGetValue(id, out var message) && message.Message is { } origin &&
            (caller.Role == "operator" || caller.Id == message.Owner && caller.Projects.Contains(origin.Project, StringComparer.Ordinal)),
            "message-not-found");
        return ThreadMessageView(message);
    }

    internal CoordinationWakePage ThreadMessagesToDeliver(CoordinationPrincipal caller, long afterOrder) {
        Require(caller.Role == "host", "messages-role-denied");
        var items = state.ThreadMessages.Values.Where(w => w.Order > afterOrder && w.State == "due" && w.MachineId == caller.MachineId &&
            w.ExpiresAtUtc > now && caller.Projects.Contains(w.Message!.Project, StringComparer.Ordinal) &&
            w.Delivery is null or { Stage: "held" }).OrderBy(w => w.Order).Take(17).ToArray();
        return new(items.Take(16).ToArray(), items.Length > 16 ? items[15].Order : null);
    }

    private static CoordinationThreadMessageStatus ThreadMessageView(CoordinationWake message) => new(message.Id,
        message.MachineId, message.Provider, message.SessionId, message.Message!.Mode,
        message.State == "due" ? message.Delivery?.Stage switch {
            "sending" => "sending",
            "held" => "queued",
            _ => "accepted"
        } : message.State, message.Delivery?.EvidenceRef ?? message.Outcome);
}
