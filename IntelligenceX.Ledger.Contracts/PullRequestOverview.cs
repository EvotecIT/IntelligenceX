using System.Text.Json.Serialization;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Observed open pull requests from a repository. Use pr_ready for a specific merge decision.</summary>
public sealed record PullRequestOverview(string Repo, DateTimeOffset ObservedAtUtc, int? Total, PullRequestOverviewRow[] PullRequests,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Coverage = null);

/// <summary>Counts only observed check runs and status contexts. Null counts mark evidence that could not be read.</summary>
public sealed record PullRequestOverviewRow(int Number, string BaseBranch, string BaseCommit, string HeadCommit,
    string Mergeable, string MergeState, int? Passed, int? Failed, int? Pending, int? Skipped, int? UnresolvedThreads, string Ownership) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Draft { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? FailingChecks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PullRequestOwner[]? Owners { get; init; }
}

/// <summary>Exact qualified session ownership or an active ask for the PR. A branch association alone does not qualify.</summary>
public sealed record PullRequestOwner(string Machine, string Provider, string? SessionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AskId = null);
