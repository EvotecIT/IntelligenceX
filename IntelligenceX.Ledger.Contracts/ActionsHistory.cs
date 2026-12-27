namespace IntelligenceX.Ledger.Contracts;

public sealed record WorkflowRun(long Id, string Name, int Attempt, string Branch, string HeadSha, string Event,
    string Status, string? Conclusion, DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Updated);

public sealed record StepTiming(int Number, string Name, string Status, string? Conclusion,
    DateTimeOffset? Started, DateTimeOffset? Completed, double? Seconds);

public sealed record JobTiming(long Id, string Name, int? Attempt, string Status, string? Conclusion,
    DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Completed, double? QueueSeconds, double? ExecutionSeconds,
    StepTiming[]? Steps, int StepsOmitted);

/// <summary>Page totals only. Parallel job seconds overlap. Missing or reversed timestamps are unknown.</summary>
public sealed record ActionsHistory(string Repository, string State, DateTimeOffset ObservedAtUtc, int Page, int? Total = null,
    int? NextPage = null, long? RunId = null, WorkflowRun[]? Runs = null, JobTiming[]? Jobs = null) {
    public double? MeasuredJobSeconds { get; init; }
    public int? JobsWithoutDuration { get; init; }
}

public sealed partial class LedgerReadClient {
    public Task<ActionsHistory> ActionsRunsAsync(string repo, int page = 1, string? branch = null, string? headSha = null,
        string? status = null, string? trigger = null, CancellationToken token = default) =>
        GetAsync("api/ledger/v1/actions-runs?repo=" + Uri.EscapeDataString(repo) + "&page=" + page +
            Filter("branch", branch) + Filter("headSha", headSha) + Filter("status", status) + Filter("trigger", trigger),
            LedgerReadJson.Default.ActionsHistory, token);

    private static string Filter(string name, string? value) =>
        string.IsNullOrEmpty(value) ? "" : "&" + name + "=" + Uri.EscapeDataString(value);

    public Task<ActionsHistory> ActionsRunJobsAsync(string repo, long runId, int? attempt = null, int page = 1,
        CancellationToken token = default) =>
        GetAsync("api/ledger/v1/actions-run-jobs?repo=" + Uri.EscapeDataString(repo) + "&runId=" + runId +
            (attempt.HasValue ? "&attempt=" + attempt : "") + "&page=" + page, LedgerReadJson.Default.ActionsHistory, token);
}
