namespace IntelligenceX.Ledger.Coordination;

/// <summary>One problem with the Ledger, counted across every report of it.</summary>
public sealed record LedgerProblem(string Id, string Tool, string Kind, string Summary, string? Detail, bool Automatic,
    DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc, int Count, string[] Machines, int? Issue = null, int FiledCount = 0,
    int CheckedCount = 0, DateTimeOffset? FilingFailedUtc = null, string? IssueRepository = null) {
    /// <summary>The issue number, only when it belongs to the repository problems are filed in now.</summary>
    public int? IssueIn(string repository) => IssueRepository is { } filed && filed.Equals(repository, StringComparison.OrdinalIgnoreCase) ? Issue : null;
}
