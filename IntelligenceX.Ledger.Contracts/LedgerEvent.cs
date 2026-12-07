using System.Text.Json;
using System.Text.Json.Serialization;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Closed, metadata-only event envelope. Authentication and transcript content are excluded.</summary>
public sealed record LedgerEvent {
    public int SchemaVersion { get; init; } = 1;
    public required Guid EventId { get; init; }
    public required string ReporterId { get; init; }
    public required Guid Epoch { get; init; }
    public required long Sequence { get; init; }
    public required string MachineId { get; init; }
    public required string ItemId { get; init; }
    public string? ParentItemId { get; init; }
    public string? ItemKind { get; init; }
    public required string Provider { get; init; }
    public required string Source { get; init; }
    public string SourceVersion { get; init; } = "1";
    public required DateTimeOffset ObservedAtUtc { get; init; }
    public SessionFact? Session { get; init; }
    public WorkFact? Work { get; init; }
    public WorkerDeclaration? Declaration { get; init; }
    public NativeControlFact? Control { get; init; }
    public SafetyFact? Safety { get; init; }
    /// <summary>A provider on this machine that needs its user to sign in before the agent service can use it.</summary>
    public SignInFact? SignIn { get; init; }
    public DeliveryFact? Delivery { get; init; }
    public ReviewMarkFact? ReviewMark { get; init; }
    public GlobalWorkFact? GlobalWork { get; init; }
    public bool Heartbeat { get; init; }
    public string[]? Coverage { get; init; }
}

/// <summary>Latest provider turn evidence, independent of watcher liveness heuristics.</summary>
public sealed record SessionFact {
    /// <summary>Explicit provider title. Ordinary conversation text is excluded.</summary>
    public string? Title { get; init; }
    public string Origin { get; init; } = "unknown";
    public string? OriginEvidence { get; init; }
    public int? TurnCount { get; init; }
    public DateTimeOffset? CreatedAtUtc { get; init; }
    public TaskScope? Scope { get; init; }
    public string? TurnId { get; init; }
    public string? InputId { get; init; }
    public bool QuestionBlocking { get; init; } = true;
    public Guid? SourceSessionId { get; init; }
    /// <summary>The session that started this one, by its provider and native id, with the evidence that links them
    /// (codex-parent-thread, claude-parent-session or desktop-side-session). Null when no parent was observed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? StartedBySessionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedByProvider { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StartedVia { get; init; }
    /// <summary>Observed structured peer input identity for the current turn; message content is excluded.</summary>
    public Guid? SourceMessageId { get; init; }
    public bool? Archived { get; init; }
    public DateTimeOffset? ArchiveObservedAtUtc { get; init; }
    public bool? TurnOpen { get; init; }
    public DateTimeOffset? TurnStartedAtUtc { get; init; }
    public DateTimeOffset? TurnEndedAtUtc { get; init; }
    public DateTimeOffset? LastActivityAtUtc { get; init; }
    public string Outcome { get; init; } = "unknown";
    public bool UsageLimit { get; init; }
    public string? AccountId { get; init; }
    public bool Question { get; init; }
    public bool InputUnconfirmed { get; init; }
    public DateTimeOffset? QuestionAtUtc { get; init; }
    public bool? AppOwned { get; init; }
    public string? RepositoryBranchKey { get; init; }
    /// <summary>Read-only workspace metadata and bounded changed-file names from the existing reporter.</summary>
    public RepositoryObservation? Repository { get; init; }
}

/// <summary>Independent task/claim/wait updates. Null means unobserved; false/zero and a matching resolved wait explicitly clear state.</summary>
public sealed record WorkFact {
    public TaskScope? Scope { get; init; }
    public string[] OwnedPullRequests { get; init; } = [];
    public string[] CancelledPullRequests { get; init; } = [];
    public bool? ActiveClaim { get; init; }
    public DateTimeOffset? ClaimsAtUtc { get; init; }
    public bool? PullRequestsKnown { get; init; }
    public DateTimeOffset? PullRequestsAtUtc { get; init; }
    public string[] OpenPullRequests { get; init; } = [];
    public bool HadPullRequests { get; init; }
    public bool? GoalHeld { get; init; }
    public DateTimeOffset? GoalHeldAtUtc { get; init; }
    public bool? NeedsApp { get; init; }
    public DateTimeOffset? NeedsAppAtUtc { get; init; }
    public int? QueuedInputs { get; init; }
    public DateTimeOffset? OldestQueuedAtUtc { get; init; }
    public bool? Stalled { get; init; }
    public WaitFact? Wait { get; init; }
}

public sealed record WaitFact(string Kind, string ConditionId, DateTimeOffset RecordedAtUtc, DateTimeOffset? DueAtUtc = null, bool Resolved = false,
    DateTimeOffset? ReviewAfterUtc = null, bool Inferred = false, TaskScope? Scope = null, string? CandidateRef = null);

/// <summary>A single observed delivery stage; later stages do not fill earlier gaps.</summary>
public sealed record DeliveryFact(string DeliveryId, string Stage, DateTimeOffset? AtUtc, string? Outcome = null, string? TargetItemId = null, string? CauseCode = null,
    TaskScope? Scope = null, string? NextActor = null, string? AcceptanceBy = null, string? ResultRef = null);
public sealed record ReviewMarkFact(long TransitionId, string Mark);
public sealed record GlobalWorkFact(DateTimeOffset? ClaimsAtUtc, string[] ActiveClaimItems,
    DateTimeOffset? PullRequestsAtUtc, Dictionary<string, string[]> OpenPullRequestsByBranch,
    PullRequestProof[]? PullRequestProofs = null, Dictionary<string, PullRequestLinks>? LinksByItem = null);
public sealed record PullRequestProof(string Id, string State, DateTimeOffset CheckedAtUtc);
public sealed record PullRequestLinks(string[] Ids, bool Complete, DateTimeOffset CheckedAtUtc, TaskScope? Scope = null);

public static class LedgerJson {
    public const int MaximumBatchBytes = 1024 * 1024;
    public const int MaximumBatchEvents = 100;
    /// <summary>Ordinary Ledger response byte limit, including coordination summaries and pages.</summary>
    public const int MaximumResponseBytes = 2 * 1024 * 1024;
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web) {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };
}
