namespace IntelligenceX.Ledger.Contracts;

/// <summary>An open stalled turn with fresh Git evidence that the checkout holds local work.</summary>
public sealed record StalledWork(string ItemId, string EpisodeId, string Machine, string Repo, string? PullRequest,
    DateTimeOffset SinceUtc, int? UnpushedCommits, int ChangedFiles, int UntrackedFiles);
