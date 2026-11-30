namespace IntelligenceX.Ledger.Contracts;

/// <summary>Observed checkouts on scanned machines. These classifications do not authorize deletion.</summary>
public sealed record CheckoutInventory(string Repo, CheckoutInventoryRow[] Checkouts, CheckoutScan[] Scans, string[] Coverage);

/// <summary>One machine's checkout and the exact PR head matches, when any.</summary>
public sealed record CheckoutInventoryRow(string Machine, string Path, string? Branch, string? Commit, string State,
    int[]? PullRequests, int? UnpushedCommits, int? UncommittedFiles, string[]? UnpushedBranches = null);
