using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private const int MaximumProblems = 200;
    private static readonly TimeSpan ProblemRetention = TimeSpan.FromDays(30);

    /// <summary>Records a problem with the Ledger. Reports of the same problem, judged by tool, kind and the summary
    /// with its numbers left out, count toward one entry, so a repeated failure becomes one issue.</summary>
    public LedgerProblemView ReportProblem(LedgerProblemReport report, CoordinationPrincipal caller, string? build = null) {
        Require(caller.Role is "client" or "host" or "operator", "problem-role-denied");
        Require(report is { Kind: "failure" or "wrong-answer" or "missing" } && Id(report.Tool) && report.Tool.Length <= 80 &&
            !string.IsNullOrWhiteSpace(report.Summary) && report.Summary.Length <= 300 && (report.Detail?.Length ?? 0) <= 2000, "invalid-problem");
        var summary = LedgerProblemText.Clean(report.Summary);
        var detail = string.IsNullOrWhiteSpace(report.Detail) ? null : LedgerProblemText.Clean(report.Detail);
        var id = "problem-" + LedgerScope.Id(report.Tool, report.Kind, LedgerProblemText.Fingerprint(summary))[..16].ToLowerInvariant();
        var machine = caller.MachineId ?? caller.Id;
        PruneProblems();
        if (state.Problems.TryGetValue(id, out var known)) {
            state.Problems[id] = known with {
                FirstSeenUtc = now < known.FirstSeenUtc ? now : known.FirstSeenUtc,
                LastSeenUtc = now > known.LastSeenUtc ? now : known.LastSeenUtc, Count = known.Count + 1, Detail = known.Detail ?? detail,
                Automatic = known.Automatic && report.Automatic,
                Machines = known.Machines.Append(machine).Distinct(StringComparer.Ordinal).Take(20).ToArray() };
        } else {
            Require(state.Problems.Count < MaximumProblems, "problem-limit-reached");
            state.Problems[id] = new(id, report.Tool, report.Kind, summary, detail, report.Automatic, now, now, 1, [machine]);
        }
        var revision = ComponentBuild.Read(build, now)?.Commit;
        var first = state.Problems[id].FirstSeenUtc;
        var prior = state.ProblemHistory.TryGetValue(id, out var history) && history.FirstSeenUtc == known?.FirstSeenUtc
            ? history with { FirstSeenUtc = first } : new ProblemHistory(first, []);
        var occurrence = new ReportingBuild(state.Problems[id].Count, now, revision);
        state.ProblemHistory[id] = prior with { Reports = prior.Reports.Append(occurrence).TakeLast(16).ToArray() };
        Note(id, "problem-reported", caller.Id, 0);
        return ProblemView(state.Problems[id]);
    }

    internal static LedgerProblemView ProblemView(LedgerProblem problem) => new(problem.Id, problem.Kind, problem.Tool, problem.Count,
        problem.Machines.Length, problem.Issue, problem.FirstSeenUtc, problem.LastSeenUtc);

    /// <summary>Problems for the filer: an unfiled one when it is due (a reported one at once, an automatic one once it
    /// repeats or shows up on a second machine), and a filed one at each new report, so a closed issue is noticed. A problem
    /// whose filing failed waits an hour, so it never holds back the others.</summary>
    internal LedgerProblem[] ProblemsToFile() => state.Problems.Values
        .Where(problem => now - problem.LastSeenUtc <= ProblemRetention)
        .Where(problem => problem.FilingFailedUtc is not { } failed || now - failed >= TimeSpan.FromHours(1))
        .Where(problem => problem.Issue is null
            ? !problem.Automatic || problem.Count >= 2 || problem.Machines.Length >= 2
            : problem.Count > problem.CheckedCount)
        .OrderBy(problem => problem.Issue is null ? 0 : 1).ThenBy(problem => problem.FirstSeenUtc).Take(5).ToArray();

    /// <summary>Whether an open issue gets a comment: when the count reaches the next of 5, 25, 100 and 500.</summary>
    internal static bool CommentDue(LedgerProblem problem) => Milestone(problem.Count) > Milestone(problem.FiledCount);

    /// <summary>Records the issue a problem is in, the count its issue reports and the count the filer has looked at.</summary>
    internal bool ProblemFiled(string id, string repository, int issue, int filedCount, int checkedCount,
        int? closedIssue = null, DateTimeOffset? closedAt = null, string? closingCommit = null) {
        if (!state.Problems.TryGetValue(id, out var problem)) return false;
        var same = problem.IssueIn(repository) == issue;
        if (closedIssue != null && closedAt != null && problem.IssueIn(repository) == closedIssue) {
            var history = state.ProblemHistory.GetValueOrDefault(id) ?? new(problem.FirstSeenUtc, []);
            state.ProblemHistory[id] = history with { ClosedIssue = closedIssue, ClosedAt = closedAt, ClosingCommit = closingCommit };
        }
        state.Problems[id] = problem with { Issue = issue, IssueRepository = repository,
            FiledCount = same ? Math.Max(problem.FiledCount, filedCount) : filedCount,
            CheckedCount = Math.Max(problem.CheckedCount, checkedCount), FilingFailedUtc = null };
        Note(id, "problem-filed", "ledger", 0);
        return true;
    }

    /// <summary>Sets a problem aside for an hour after its filing failed.</summary>
    internal bool ProblemFilingFailed(string id) {
        if (!state.Problems.TryGetValue(id, out var problem)) return false;
        state.Problems[id] = problem with { FilingFailedUtc = now };
        return true;
    }

    /// <summary>A problem not seen for 30 days is forgotten; if it comes back, it starts again as a new one.</summary>
    private void PruneProblems() {
        foreach (var old in state.Problems.Values.Where(problem => now - problem.LastSeenUtc > ProblemRetention).ToArray())
            state.Problems.Remove(old.Id);
        foreach (var id in state.ProblemHistory.Keys.Where(id => !state.Problems.ContainsKey(id)).ToArray())
            state.ProblemHistory.Remove(id);
    }

    private static int Milestone(int count) => count >= 500 ? 4 : count >= 100 ? 3 : count >= 25 ? 2 : count >= 5 ? 1 : 0;
}
