namespace IntelligenceX.Ledger.Contracts;

/// <summary>One provider/model/effort over UTC calendar days, including today. Cached and written tokens are subsets
/// of input. Reasoning tokens are a subset of output. Null means no counter was observed.</summary>
public sealed record ModelUsageRow(int Days, string Provider, string Model, string? Effort, int Samples, int SessionDays,
    long Input, long? Cached, long? Written, long Output, long? Reasoning, int ReasoningSamples,
    long MedianSessionDay, long P90SessionDay);

/// <summary>Only aggregates travel to the writer. No session identifiers, paths, prompts or replies.</summary>
public sealed record ModelUsageSnapshot(DateTimeOffset ObservedAtUtc, int Files, int IncompleteFiles, int MissingUsage,
    bool Truncated, ModelUsageRow[] Rows);
public sealed record MachineUsage(string Machine, ModelUsageSnapshot? Usage);
public sealed record ModelUsageReport(DateTimeOffset GeneratedAtUtc, int Days, MachineUsage[] Machines);
