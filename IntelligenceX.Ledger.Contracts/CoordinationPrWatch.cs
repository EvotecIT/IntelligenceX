namespace IntelligenceX.Ledger.Contracts;

/// <summary>An opt-in subscription to one pull request's state transitions.</summary>
public sealed record CoordinationPrWatchRequest(string Id, string Project, string Repo, int Number,
    string SessionProvider, string SessionId, string? SessionAddress = null, string[]? Events = null,
    string Action = "notify", string? ExpectedHead = null, bool NotifyOwnerOnBaseChange = false);

/// <summary>The current subscription and its last observed candidate and delivery.</summary>
public sealed record CoordinationPrWatch(string Id, string Repo, int Number, string State, DateTimeOffset CreatedAtUtc,
    string[] Events, DateTimeOffset? ObservedAtUtc = null, string? HeadCommit = null, string? BaseCommit = null, string? NotificationId = null) {
    public string Action { get; init; } = "notify";
    public PrWatchReview? Review { get; init; }
    public string? ReviewHold { get; init; }
    public PrMonitorDecision? Decision { get; init; }
    public PrWatchMerge? Merge { get; init; }
}

/// <summary>Read-only observation. Ready never authorizes a merge.</summary>
public sealed record PrMonitorDecision(string State, string[] Reasons, string[] FailedChecks, int UnresolvedThreads,
    int Observations, int ActionableBatches, int Notifications);

/// <summary>One review bound to both commits reviewed, with the durable result reference when published.</summary>
public sealed record PrWatchReview(string HeadCommit, string BaseCommit, string RequestId, string State, string? ResultRef = null);

public sealed record PrWatchReviewLookup(PrWatchReview? Review);

/// <summary>Recorded merge submission for an explicitly authorized candidate. ReadySince is when the candidate last became
/// ready to merge; FollowUps are the minor review comments settled on the way, for later.</summary>
public sealed record PrWatchMerge(string State, string HeadCommit, string? BaseCommit = null,
    DateTimeOffset? StartedAtUtc = null, string? MergeCommit = null, DateTimeOffset? ReadySince = null, string[]? FollowUps = null);
