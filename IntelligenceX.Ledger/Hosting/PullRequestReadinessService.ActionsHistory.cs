using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

internal sealed partial class PullRequestReadinessService {
    internal string[] ActionsHistoryRepositories { get; init; } = [];
    internal bool SharesHistory(string repository) =>
        ActionsHistoryRepositories.Contains(repository, StringComparer.OrdinalIgnoreCase);

    private static double? Duration(DateTimeOffset? start, DateTimeOffset? end) =>
        start.HasValue && end >= start ? (end.Value - start.Value).TotalSeconds : null;

    internal static JobTiming Timing(GitHubJobTiming job) => new(job.Id, job.Name, job.Attempt, job.Status, job.Conclusion,
        job.Created, job.Started, job.Completed, Duration(job.Created, job.Started), Duration(job.Started, job.Completed),
        job.Steps?.Select(step => new StepTiming(step.Number, step.Name, step.Status, step.Conclusion, step.Started,
            step.Completed, Duration(step.Started, step.Completed))).ToArray(), job.Omitted);

    private static WorkflowRun RunView(GitHubActionRun row) => new(row.Id, row.Name, row.Attempt, row.Branch,
        row.Sha, row.Event, row.Status, row.Conclusion, row.Created, row.Started, row.Updated, row.WorkflowId);

    internal async Task<ActionsHistory> ReadActionsHistoryAsync(string repository, int page, CancellationToken token,
        string? branch = null, string? headSha = null, string? status = null, string? trigger = null, long? run = null, int? attempt = null, long? workflowId = null) {
        repository = CoordinationProjects.GitHubProject(repository.Trim())?.ToLowerInvariant()
            ?? throw new ArgumentException("Expected owner/name.");
        if (page is < 1 or > 10000 || workflowId <= 0 || run <= 0 || attempt <= 0 ||
            new[] { branch, headSha, status, trigger }.Any(v => v?.Length > 256 || v?.Any(char.IsControl) == true))
            throw new ArgumentException("Invalid Actions query.");
        ActionsHistory Missing(string state) => new(repository, state, DateTimeOffset.UtcNow, page, RunId: run);
        if (!SharesHistory(repository)) return Missing("history-not-enabled");
        if (!enabled) return Missing("access-unavailable");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        async Task<ActionsHistory> Read(GitHubDashboardService github) {
            if (run is not { } id) {
                var runs = await github.FetchRunsAsync(repository, page, branch, headSha, status, trigger, deadline.Token, workflowId);
                return new(repository, "observed", DateTimeOffset.UtcNow, page, runs.Total, runs.Next,
                    Runs: runs.Items.Select(RunView).ToArray()) { Truncated = runs.Truncated };
            }
            // Pin the jobs to the observed attempt even if another rerun starts between reads.
            var observed = await github.FetchRunAsync(repository, id, attempt, deadline.Token);
            var list = await github.FetchRunJobsAsync(repository, id, observed.Attempt, page, deadline.Token);
            var jobs = list.Items.Select(Timing).ToArray();
            return new(repository, "observed", DateTimeOffset.UtcNow, page, list.Total, list.Next, id, Jobs: jobs) {
                Run = RunView(observed), Truncated = list.Truncated,
                MeasuredJobSeconds = jobs.Any(j => j.ExecutionSeconds.HasValue) ? jobs.Sum(j => j.ExecutionSeconds) : null,
                JobsWithoutDuration = jobs.Count(j => !j.ExecutionSeconds.HasValue)
            };
        }
        try {
            var credentials = await GitHubCredentialResolver.ResolveRepositoryAccessAsync(deadline.Token);
            if (!credentials.HasToken) return Missing("access-unavailable");
            using var github = CreateGitHubClient(credentials, "ledger-actions");
            try { return await Read(github); }
            catch (GitHubActionsAccessException) when (credentials is { App: not null, AppFallbackToken: not null }) {
                using var fallback = CreateGitHubClient(new(credentials.AppFallbackToken, credentials.Source), "ledger-actions");
                return await Read(fallback);
            }
        } catch (GitHubActionsAccessException) { return Missing("access-unavailable"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Missing("read-timeout"); }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException
            or KeyNotFoundException or FormatException) { return Missing("read-unavailable"); }
    }
}
