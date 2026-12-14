using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private const int MaximumProblems = 200;
    private static readonly TimeSpan ProblemRetention = TimeSpan.FromDays(30);

    /// <summary>Records a problem with the Ledger. Reports of the same problem, judged by tool, kind and the summary
    /// with its numbers left out, count toward one entry, so a repeated failure becomes one issue.</summary>
    public LedgerProblemView ReportProblem(LedgerProblemReport report, CoordinationPrincipal caller) {
        Require(caller.Role is "client" or "host" or "operator", "problem-role-denied");
        Require(report is { Kind: "failure" or "wrong-answer" or "missing" } && Id(report.Tool) && report.Tool.Length <= 80 &&
            !string.IsNullOrWhiteSpace(report.Summary) && report.Summary.Length <= 300 && (report.Detail?.Length ?? 0) <= 2000, "invalid-problem");
        var summary = LedgerProblemText.Clean(report.Summary);
        var detail = string.IsNullOrWhiteSpace(report.Detail) ? null : LedgerProblemText.Clean(report.Detail);
        var id = "problem-" + LedgerScope.Id(report.Tool, report.Kind, LedgerProblemText.Fingerprint(summary))[..16].ToLowerInvariant();
        var machine = caller.MachineId ?? caller.Id;
        if (state.Problems.TryGetValue(id, out var known)) {
            state.Problems[id] = known with { LastSeenUtc = now, Count = known.Count + 1, Detail = known.Detail ?? detail,
                Automatic = known.Automatic && report.Automatic,
                Machines = known.Machines.Append(machine).Distinct(StringComparer.Ordinal).Take(20).ToArray() };
        } else {
            foreach (var old in state.Problems.Values.Where(problem => now - problem.LastSeenUtc > ProblemRetention).ToArray())
                state.Problems.Remove(old.Id);
            Require(state.Problems.Count < MaximumProblems, "problem-limit-reached");
            state.Problems[id] = new(id, report.Tool, report.Kind, summary, detail, report.Automatic, now, now, 1, [machine]);
        }
        Note(id, "problem-reported", caller.Id, 0);
        return ProblemView(state.Problems[id]);
    }

    internal static LedgerProblemView ProblemView(LedgerProblem problem) => new(problem.Id, problem.Kind, problem.Tool, problem.Count,
        problem.Machines.Length, problem.Issue, problem.FirstSeenUtc, problem.LastSeenUtc);

    /// <summary>Problems to file or to add to their issue: a reported one at once, an automatic one once it repeats or
    /// shows up on a second machine, and a filed one when its count reaches the next of 5, 25, 100 and 500.</summary>
    internal LedgerProblem[] ProblemsToFile() => state.Problems.Values
        .Where(problem => problem.Issue is null
            ? !problem.Automatic || problem.Count >= 3 || problem.Machines.Length >= 2
            : Milestone(problem.Count) > Milestone(problem.FiledCount))
        .OrderBy(problem => problem.FirstSeenUtc).Take(5).ToArray();

    /// <summary>Records the issue a problem was filed or updated in, and the count it now reports.</summary>
    internal bool ProblemFiled(string id, int issue, int count) {
        if (!state.Problems.TryGetValue(id, out var problem)) return false;
        state.Problems[id] = problem with { Issue = issue, FiledCount = Math.Max(problem.FiledCount, count) };
        Note(id, "problem-filed", "ledger", 0);
        return true;
    }

    private static int Milestone(int count) => count >= 500 ? 4 : count >= 100 ? 3 : count >= 25 ? 2 : count >= 5 ? 1 : 0;
}
