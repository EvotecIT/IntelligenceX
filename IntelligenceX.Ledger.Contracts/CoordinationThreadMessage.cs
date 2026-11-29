namespace IntelligenceX.Ledger.Contracts;

/// <summary>An immutable message for one exact existing session. Mode is either "now" or "queue".</summary>
public sealed record CoordinationThreadMessageRequest(string Id, string Project, string Machine, string Provider,
    string SessionId, string Text, string Mode, string SenderProvider, string SenderSessionId);

/// <summary>A reply uses the original message's sender as its destination.</summary>
public sealed record CoordinationThreadMessageReply(string Id, string Text, string Mode, string SenderProvider, string SenderSessionId);

/// <summary>Sender identity and authorization scope recorded with the host delivery intent.</summary>
public sealed record CoordinationThreadMessageOrigin(string Project, string Machine, string Provider, string SessionId,
    string Mode, string? ReplyTo = null);

/// <summary>Acceptance and delivery are independent. Reason carries the latest confirmed native disposition.</summary>
public sealed record CoordinationThreadMessageStatus(string Id, string Machine, string Provider, string SessionId,
    string Mode, string State, string? Reason = null);
