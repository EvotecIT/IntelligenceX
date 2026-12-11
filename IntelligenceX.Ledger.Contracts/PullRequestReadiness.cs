namespace IntelligenceX.Ledger.Contracts;

/// <summary>Compact read-only merge evidence. Task authorization remains with the caller.</summary>
public sealed record PullRequestReadiness {
    public required string Repo { get; init; }
    public required int Pr { get; init; }
    public string? HeadSha { get; init; }
    public string? HeadBranch { get; init; }
    public string? HeadRepository { get; init; }
    public string? MergeCommit { get; init; }
    public string? BaseSha { get; init; }
    public string? BaseBranch { get; init; }
    public string? PullRequestUrl { get; init; }
    public string? ChecksHeadSha { get; init; }
    public string State { get; init; } = "unknown";
    public string Checks { get; init; } = "unknown";
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FailureVersion { get; init; }
    public FailedCheck[] Failures { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public FeedbackItem[] Feedback { get; init; } = [];
    public string[] FailingChecks { get; init; } = [];
    public string[] PendingChecks { get; init; } = [];
    public int FailingCheckCount { get; init; }
    public int PendingCheckCount { get; init; }
    /// <summary>How many checks the reader holds for the head: those GitHub reported, plus a pending entry for each required
    /// check that hasn't reported yet. Zero means GitHub has reported none and none are required.</summary>
    public int CheckCount { get; init; }
    public int UnresolvedThreads { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] UnresolvedThreadIds { get; init; } = [];
    public PullRequestThread[] Threads { get; init; } = [];
    public bool ReviewerPending { get; init; }
    public string[] PendingReviewers { get; init; } = [];
    public bool RecheckedAfterObservedHead { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; }
    public bool? Draft { get; init; }
    public string Mergeable { get; init; } = "unknown";
    public string MergeState { get; init; } = "unknown";
    public string? ReviewDecision { get; init; }
    public PullRequestProtection? Protection { get; init; }
    public string Verdict { get; init; } = "waiting";
    public string[] Reasons { get; init; } = [];
    public PullRequestCheckout[] Cleanup { get; init; } = [];
    public string[] Coverage { get; init; } = [];
    public bool Truncated { get; init; }
}

public sealed record PullRequestThread(string Path, string Text) {
    public string? Id { get; init; }
    public bool Outdated { get; init; }
}
public sealed record FailedCheck(string Name, string? Conclusion, string? DetailsUrl);
public sealed record FeedbackItem(string Id, string Path, string Body, bool Outdated, int Comments, string Latest, bool Clipped, string Version);
public sealed record FeedbackPage(string State, string? Revision, string? Head, FeedbackItem[] Items,
    string[] Removed, int? NextOffset, bool Reset);
public sealed record PullRequestProtection(bool ReviewsRequired, int Approvals, bool CodeOwners,
    bool LatestPushApproval, bool Conversations, bool StatusChecks, bool UpToDate);
public sealed record PullRequestCheckout(string Machine, string Worktree, string? Branch);
