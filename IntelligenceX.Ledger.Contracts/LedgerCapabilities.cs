namespace IntelligenceX.Ledger.Contracts;

/// <summary>Protocol features supported by this writer. Availability grants no authorization.</summary>
public sealed record LedgerCapabilities(int Revision, string[] Reads, string[] WatchActions, string[] CodexOnlyEfforts);
