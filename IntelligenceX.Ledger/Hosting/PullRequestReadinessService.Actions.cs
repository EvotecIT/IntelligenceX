using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

internal sealed partial class PullRequestReadinessService {
    internal async Task<ActionsJobStatus> ReadActionsJobAsync(string repository, long jobId, CancellationToken token) {
        repository = CoordinationProjects.GitHubProject(repository.Trim())?.ToLowerInvariant()
            ?? throw new ArgumentException("A GitHub repository in owner/name form is required.");
        if (jobId <= 0) throw new ArgumentException("A positive GitHub Actions job ID is required.");
        if (!enabled) return new(repository, jobId, "github-job-access-unavailable", DateTimeOffset.UtcNow);
        try {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            const string component = "ledger-actions";
            var credentials = await GitHubCredentialResolver.ResolveRepositoryAccessAsync(deadline.Token);
            if (!credentials.HasToken) return new(repository, jobId, "github-job-access-unavailable", DateTimeOffset.UtcNow);
            using var github = CreateGitHubClient(credentials, component);
            // Older App installations can lack Actions or runner inventory access. Retain the already configured
            // user route for permission failures, without falling back on timeouts or invalid responses.
            using var fallback = credentials is { App: not null, AppFallbackToken: not null }
                ? CreateGitHubClient(new(credentials.AppFallbackToken, credentials.Source), component)
                : null;
            GitHubActionsJob job;
            try {
                job = await github.FetchActionsJobAsync(repository, jobId, deadline.Token);
            } catch (GitHubActionsAccessException) when (fallback is not null) {
                job = await fallback.FetchActionsJobAsync(repository, jobId, deadline.Token);
            }
            var result = new ActionsJobStatus(repository, jobId, "observed", job.ObservedAtUtc) {
                Timing = SharesHistory(repository) ? Timing(job.Timing) : null,
                RunId = job.RunId, Name = job.Name, JobStatus = job.Status, AssignedRunner = job.RunnerName, Labels = job.Labels
            };
            if (job.Status != "queued" || !job.Labels.Contains("self-hosted", StringComparer.OrdinalIgnoreCase))
                return result;

            var repoInventory = ReadInventoryAsync(github, fallback, repository, job.Labels, "repository", deadline.Token, token);
            var orgInventory = ReadInventoryAsync(github, fallback, repository, job.Labels, "organization", deadline.Token, token);
            return result with {
                RunnerLabelMatches = await Task.WhenAll(repoInventory, orgInventory),
                Coverage = "Label matches only. Runner group access, workflow restrictions and enterprise runners are unverified."
            };
        } catch (GitHubActionsAccessException) {
            return new(repository, jobId, "github-job-access-unavailable", DateTimeOffset.UtcNow);
        } catch (Exception error) when (error is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException
            or KeyNotFoundException or FormatException) {
            return new(repository, jobId, "github-job-read-unavailable", DateTimeOffset.UtcNow);
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            return new(repository, jobId, "github-job-read-timeout", DateTimeOffset.UtcNow);
        }
    }

    private static async Task<ActionsRunnerMatches> ReadInventoryAsync(GitHubDashboardService github, GitHubDashboardService? fallback,
        string repository, string[] labels, string scope, CancellationToken deadline, CancellationToken token) {
        try {
            var organization = scope == "organization";
            var inventory = await github.FetchRunnerInventoryAsync(repository, labels, organization, deadline);
            if (inventory.State == "access-unavailable" && fallback is not null)
                inventory = await fallback.FetchRunnerInventoryAsync(repository, labels, organization, deadline);
            return new(scope, inventory.State, inventory.ObservedAtUtc,
                inventory.OnlineBusy, inventory.OnlineIdle, inventory.Offline, inventory.Unknown);
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            return new(scope, "read-timeout", DateTimeOffset.UtcNow, null, null, null, null);
        }
    }
}
