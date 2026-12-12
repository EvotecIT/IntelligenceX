namespace IntelligenceX.Ledger.Contracts;

/// <summary>Protocol features supported by this writer. Availability grants no authorization.</summary>
/// <remarks><c>WatchActions</c> lists actions accepted by <c>pr_watch</c>.
/// Operator-only direct merges use <c>pr_watch_merge</c> and require separate authorization.</remarks>
public sealed record LedgerCapabilities(int Revision, string[] Reads, string[] WatchActions, string[] CodexOnlyEfforts);
