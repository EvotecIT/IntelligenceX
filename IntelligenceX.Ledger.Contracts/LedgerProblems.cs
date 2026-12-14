namespace IntelligenceX.Ledger.Contracts;

/// <summary>A problem with the Ledger itself, reported by a session or by the tools when a call fails. Kind is
/// "failure" (an error or crash), "wrong-answer" (a result that contradicts GitHub or the machine) or "missing"
/// (something a task needed that no tool offers). Summary and detail must not carry secrets or private paths.</summary>
public sealed record LedgerProblemReport(string Tool, string Kind, string Summary, string? Detail = null, bool Automatic = false);

/// <summary>Where a reported problem stands: how often it was seen, on how many machines, and its issue once filed.</summary>
public sealed record LedgerProblemView(string Id, string Kind, string Tool, int Count, int Machines, int? Issue,
    DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc);
