namespace IntelligenceX.Ledger.Coordination;

// A side table keeps older writers able to read the strict problem projection during rollback.
internal sealed record ReportingBuild(int Count, DateTimeOffset At, string? Commit);

internal sealed record ProblemHistory(DateTimeOffset FirstSeenUtc, ReportingBuild[] Reports,
    int? ClosedIssue = null, DateTimeOffset? ClosedAt = null, string? ClosingCommit = null) {
    internal static string Classify(LedgerProblem problem, ProblemHistory? history, DateTimeOffset closed, string? revision) {
        if (problem.LastSeenUtc <= closed) return "historical";
        const string unknown = "recurrence-needs-verification";
        if (revision == null || history == null || history.FirstSeenUtc != problem.FirstSeenUtc ||
            history.Reports.LastOrDefault() is not { } latest || history.Reports.Max(r => r.At) != problem.LastSeenUtc ||
            latest.Count != problem.Count) return unknown;
        var batch = history.Reports.Where(r => r.Count > problem.CheckedCount && r.At > closed).ToArray();
        if (batch.Any(r => string.Equals(r.Commit, revision, StringComparison.OrdinalIgnoreCase))) return "possible-regression";
        if (!problem.Automatic || batch.Length == 0 || batch.Length != problem.Count - problem.CheckedCount) return unknown;
        var previous = history.Reports.Where(r => r.At < closed && r.Count <= problem.CheckedCount)
            .Select(r => r.Commit).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return batch.All(r => r.Commit != null && previous.Contains(r.Commit)) ? "previous-build" : unknown;
    }
}

/// <summary>One problem with the Ledger, counted across every report of it.</summary>
public sealed record LedgerProblem(string Id, string Tool, string Kind, string Summary, string? Detail, bool Automatic,
    DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc, int Count, string[] Machines, int? Issue = null, int FiledCount = 0,
    int CheckedCount = 0, DateTimeOffset? FilingFailedUtc = null, string? IssueRepository = null) {
    /// <summary>The issue number, only when it belongs to the repository problems are filed in now.</summary>
    public int? IssueIn(string repository) => IssueRepository is { } filed && filed.Equals(repository, StringComparison.OrdinalIgnoreCase) ? Issue : null;
}
