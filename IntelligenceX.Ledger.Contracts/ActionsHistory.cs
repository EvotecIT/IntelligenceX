namespace IntelligenceX.Ledger.Contracts;

public sealed record WorkflowRun(long Id, string Name, int Attempt, string Branch, string HeadSha, string Event,
    string Status, string? Conclusion, DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Updated, long? WorkflowId = null);

public sealed record StepTiming(int Number, string Name, string Status, string? Conclusion,
    DateTimeOffset? Started, DateTimeOffset? Completed, double? Seconds);

public sealed record JobTiming(long Id, string Name, int? Attempt, string Status, string? Conclusion,
    DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Completed, double? QueueSeconds, double? ExecutionSeconds,
    StepTiming[]? Steps, int StepsOmitted);

/// <summary>Page totals only. Parallel job seconds overlap. Missing or reversed timestamps are unknown.</summary>
public sealed record ActionsHistory(string Repository, string State, DateTimeOffset ObservedAtUtc, int Page, int? Total = null,
    int? NextPage = null, long? RunId = null, WorkflowRun[]? Runs = null, JobTiming[]? Jobs = null) {
    public WorkflowRun? Run { get; init; }
    public bool Truncated { get; init; }
    public double? MeasuredJobSeconds { get; init; }
    public int? JobsWithoutDuration { get; init; }
}

/// <summary>Measured durations for a job or step. A workflow dependency graph is not inferred.</summary>
public sealed record SlowAction(long JobId, string Job, string? Step, double Seconds);

public sealed record ActionsTiming(string Repository, long RunId, int? Attempt, string State, DateTimeOffset ObservedAtUtc,
    int Page, int? NextPage, bool Truncated, int? TotalJobs, double? MeasuredJobSeconds, int? JobsWithoutDuration,
    int? JobsWithoutQueue, int? JobsWithPartialSteps, SlowAction[] LongestQueues, SlowAction[] LongestJobs, SlowAction[] SlowestSteps) {
    public static ActionsTiming FromPage(ActionsHistory page) {
        var jobs = page.Jobs ?? [];
        static SlowAction[] Top(IEnumerable<SlowAction> rows) => rows.OrderByDescending(row => row.Seconds).Take(5).ToArray();
        return new(page.Repository, page.RunId ?? throw new ArgumentException("Expected a run."), page.Run?.Attempt,
            page.State, page.ObservedAtUtc, page.Page, page.NextPage, page.Truncated, page.Total, page.MeasuredJobSeconds,
            page.JobsWithoutDuration, page.Jobs?.Count(j => !j.QueueSeconds.HasValue),
            page.Jobs?.Count(j => j.StepsOmitted > 0 || j.Steps is null || j.Steps.Any(s => s.Seconds is null)),
            Top(jobs.Where(j => j.QueueSeconds.HasValue).Select(j => new SlowAction(j.Id, j.Name, null, j.QueueSeconds!.Value))),
            Top(jobs.Where(j => j.ExecutionSeconds.HasValue).Select(j => new SlowAction(j.Id, j.Name, null, j.ExecutionSeconds!.Value))),
            Top(jobs.SelectMany(j => (j.Steps ?? []).Where(s => s.Seconds.HasValue)
                .Select(s => new SlowAction(j.Id, j.Name, s.Name, s.Seconds!.Value)))));
    }
}

public sealed partial class LedgerReadClient {
    public Task<ActionsHistory> ActionsRunsAsync(string repo, int page = 1, string? branch = null, string? headSha = null,
        string? status = null, string? trigger = null, CancellationToken token = default, long? workflowId = null) =>
        GetAsync("api/ledger/v1/actions-runs?repo=" + Uri.EscapeDataString(repo) + "&page=" + page +
            Filter("branch", branch) + Filter("headSha", headSha) + Filter("status", status) + Filter("trigger", trigger) + (workflowId.HasValue ? "&workflowId=" + workflowId : ""),
            LedgerReadJson.Default.ActionsHistory, token);

    private static string Filter(string name, string? value) =>
        string.IsNullOrEmpty(value) ? "" : "&" + name + "=" + Uri.EscapeDataString(value);

    public Task<ActionsHistory> ActionsRunJobsAsync(string repo, long runId, int? attempt = null, int page = 1,
        CancellationToken token = default) =>
        GetAsync("api/ledger/v1/actions-run-jobs?repo=" + Uri.EscapeDataString(repo) + "&runId=" + runId +
            (attempt.HasValue ? "&attempt=" + attempt : "") + "&page=" + page, LedgerReadJson.Default.ActionsHistory, token);
}
