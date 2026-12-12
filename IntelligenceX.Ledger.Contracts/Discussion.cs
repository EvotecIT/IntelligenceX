namespace IntelligenceX.Ledger.Contracts;

/// <summary>An exact native session on a particular Ledger host.</summary>
public sealed record DiscussionParty(string Machine, string Provider, string SessionId);

/// <summary>One proposal, including assignments and the source revision on which they depend.</summary>
public sealed record DiscussionTerms(string Proposal, string InitiatorTask, string PeerTask, string? Dependency = null,
    string? Source = null);

/// <summary>Signed client intent. Start and counter propose terms. Accept always names the exact revision.</summary>
public sealed record DiscussionCommand(string Action, string Id, string SenderProvider, string SenderSessionId,
    DateTimeOffset SentAtUtc, string? OperationId = null, string? Revision = null, string? Project = null,
    string? Topic = null, DiscussionParty? Peer = null, DiscussionTerms? Terms = null, bool Notify = false,
    string? Evidence = null, DiscussionProof? Proof = null, string? After = null, string? TaskId = null);

/// <summary>The latest handoff, excluding history and signing material. Delivery is separate from consent.</summary>
public sealed record DiscussionView(string Id, string Project, string Topic, DiscussionParty Initiator, DiscussionParty Peer,
    DiscussionTerms Terms, string Revision, int Round, int Author, bool InitiatorAccepted, bool PeerAccepted,
    string State, DateTimeOffset UpdatedAtUtc, DateTimeOffset ExpiresAtUtc, bool Notify,
    string? InitiatorEvidence = null, string? PeerEvidence = null, string? Delivery = null, string? OwnerAnswer = null,
    string? TaskId = null, int ExchangeLimit = 3, int PriorExchanges = 0, long TaskRevision = 0);

/// <summary>Bounded participant inbox or the result of a command.</summary>
public sealed record DiscussionResult(DiscussionView[] Items, bool Truncated = false, string? Next = null);
