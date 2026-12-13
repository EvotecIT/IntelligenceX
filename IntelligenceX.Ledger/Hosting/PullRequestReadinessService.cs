using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Storage;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Bounded 60-second GitHub cache, joined with the reporter's existing checkout evidence.</summary>
internal sealed partial class PullRequestReadinessService(LedgerStore store, GitHubUsageMeter? usage = null, bool enabled = true) {
    private sealed class Flight {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Users;
    }
    private readonly Dictionary<string, Flight> _flights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private sealed record Entry(PullRequestReadiness Value);
    private readonly GitHubReadRoute _route = new();

    /// <summary>Neither the App nor the user's token can see the repository (or it doesn't exist).</summary>
    internal const string RepositoryNotReadable = "github-repository-not-readable";

    internal async Task<PullRequestReadiness> ReadAsync(string repo, int pr, CancellationToken token, bool forceRefresh = false) {
        repo = RepositoryOverlapEvaluator.NormalizeRepo(repo);
        if (pr <= 0) throw new ArgumentException("A positive pull request number is required.");
        var key = repo + "#" + pr;
        Flight flight;
        lock (_cache) {
            if (!forceRefresh && _cache.TryGetValue(key, out var cached) &&
                DateTimeOffset.UtcNow - cached.Value.CheckedAtUtc < TimeSpan.FromSeconds(60)) return cached.Value;
            if (!_flights.TryGetValue(key, out var active)) _flights[key] = active = new();
            flight = active;
            flight.Users++;
        }
        var entered = false;
        try {
            await flight.Gate.WaitAsync(token);
            entered = true;
            var now = DateTimeOffset.UtcNow;
            Entry? previous;
            lock (_cache) _cache.TryGetValue(key, out previous);
            if (!forceRefresh && previous is not null && now - previous.Value.CheckedAtUtc < TimeSpan.FromSeconds(60)) return previous.Value;
            PullRequestReadiness value;
            try {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                var report = await ReadGitHubAsync(repo, github => github.FetchPullRequestReadinessAsync(repo, pr, deadline.Token), deadline.Token);
                var rechecked = report.HeadSha == report.ObservedHeadSha && !report.Reasons.Contains("head-changed-during-read");
                var checkouts = await store.PullRequestCheckoutsAsync(repo, pr, report.HeadSha, report.HeadBranch, deadline.Token);
                var reasons = report.Reasons.ToList();
                var protection = report.BranchProtection;
                var failures = report.Checks.Where(check => check.State == GitHubReadinessCheckState.Failing).ToArray();
                value = new() {
                    Repo = report.Repository, Pr = pr, HeadSha = report.ObservedHeadSha,
                    HeadBranch = report.HeadBranch, HeadRepository = report.HeadRepository,
                    MergeCommit = report.MergeCommit,
                    BaseSha = report.BaseSha, BaseBranch = report.BaseBranch,
                    PullRequestUrl = report.PullRequestUrl,
                    ChecksHeadSha = report.HeadSha == report.ObservedHeadSha ? null : report.HeadSha, State = report.State.ToLowerInvariant(),
                    Checks = report.ChecksState.ToString().ToLowerInvariant(),
                    FailureVersion = failures.Length == 0 ? null : LedgerScope.Id(failures.Select(check =>
                        LedgerScope.Id(check.Name, check.Status, check.Conclusion ?? "", check.DetailsUrl ?? "")).Order(StringComparer.Ordinal).ToArray()),
                    Failures = failures
                        .Take(10).Select(check => new FailedCheck(check.Name, check.Conclusion, check.DetailsUrl)).ToArray(),
                    FailingChecks = failures.Select(check => check.Name).Take(10).ToArray(),
                    PendingChecks = report.Checks.Where(check => check.State is GitHubReadinessCheckState.Pending or GitHubReadinessCheckState.Unknown).Select(check => check.Name).Take(10).ToArray(),
                    FailingCheckCount = failures.Length,
                    PendingCheckCount = report.Checks.Count(check => check.State is GitHubReadinessCheckState.Pending or GitHubReadinessCheckState.Unknown),
                    CheckCount = report.Checks.Count,
                    UnresolvedThreads = report.UnresolvedThreadCount,
                    UnresolvedThreadIds = report.UnresolvedThreadIds,
                    Feedback = report.FeedbackItems.Select(ToFeedback).ToArray(),
                    Threads = report.UnresolvedThreads.Select(thread => new PullRequestThread(thread.Path, thread.Text) { Id = thread.Id, Outdated = thread.IsOutdated }).ToArray(),
                    ReviewerPending = report.PendingReviewers.Count > 0,
                    PendingReviewers = report.PendingReviewers.Take(5).Select(reviewer => reviewer.Actor).ToArray(),
                    RecheckedAfterObservedHead = rechecked, CheckedAtUtc = report.ObservedAtUtc, Draft = report.IsDraft,
                    Mergeable = report.Mergeable.ToLowerInvariant(), MergeState = report.MergeStateStatus.ToLowerInvariant(),
                    ReviewDecision = report.ReviewDecision?.ToLowerInvariant(),
                    Protection = protection is null ? null : new(protection.RequiresApprovingReviews,
                        protection.RequiredApprovingReviewCount, protection.RequiresCodeOwnerReviews,
                        protection.RequireLastPushApproval, protection.RequiresConversationResolution,
                        protection.RequiresStatusChecks, protection.RequiresStrictStatusChecks),
                    Verdict = report.Verdict.ToString().ToLowerInvariant(),
                    Reasons = reasons.ToArray(), Cleanup = checkouts.Take(5).ToArray(),
                    Coverage = report.EvidenceGaps.Concat(["cache:max-age-60s", "recheck:initial-and-final-head-in-one-call", "cleanup:reporter-observed"]).ToArray(),
                    Truncated = report.UnresolvedThreadCount > report.UnresolvedThreads.Count || failures.Length > 10 ||
                        report.Checks.Count(check => check.State is GitHubReadinessCheckState.Pending or GitHubReadinessCheckState.Unknown) > 10 ||
                        report.PendingReviewers.Count > 5 || checkouts.Length > 5
                };
            } catch (GitHubRepositoryAccessException) {
                value = Unavailable(repo, pr, now, RepositoryNotReadable);
            } catch (Exception error) when (error is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException) {
                value = Unavailable(repo, pr, now, "github-read-unavailable");
            } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                value = Unavailable(repo, pr, now, "github-read-timeout");
            }
            if (forceRefresh && previous is not null && value.Coverage.Contains("github:unavailable") &&
                now - previous.Value.CheckedAtUtc < TimeSpan.FromSeconds(60)) return value;
            lock (_cache) {
                if (_cache.Count >= 32 && !_cache.ContainsKey(key))
                    _cache.Remove(_cache.MinBy(pair => pair.Value.Value.CheckedAtUtc).Key);
                _cache[key] = new(value);
            }
            return value;
        } finally {
            if (entered) flight.Gate.Release();
            lock (_cache) {
                if (--flight.Users == 0) {
                    _flights.Remove(key);
                    flight.Gate.Dispose();
                }
            }
        }
    }

    private static PullRequestReadiness Unavailable(string repo, int pr, DateTimeOffset now, string reason) =>
        new() { Repo = repo, Pr = pr, CheckedAtUtc = now, Reasons = [reason], Coverage = ["github:unavailable"] };

    /// <summary>Whether a wake or watch on this pull request could never fire because the repository can't be read. A slow
    /// or failing read isn't that: the watcher keeps trying.</summary>
    internal async Task<bool> CannotWatchAsync(string repo, int pr, CancellationToken token) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { return (await ReadAsync(repo, pr, deadline.Token)).Reasons.Contains(RepositoryNotReadable); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private async Task<T> ReadGitHubAsync<T>(string repo, Func<GitHubDashboardService, Task<T>> read, CancellationToken token) {
        const string component = "ledger-readiness";
        if (!enabled) throw new InvalidOperationException("GitHub reads are turned off.");
        var credentials = await GitHubCredentialResolver.ResolveRepositoryAccessAsync(token);
        if (!credentials.HasToken) throw new InvalidOperationException("GitHub credentials unavailable.");
        return await _route.ReadAsync(repo, () => CreateGitHubClient(credentials, component),
            credentials is { App: not null, AppFallbackToken: not null }
                ? () => CreateGitHubClient(new(credentials.AppFallbackToken, credentials.Source), component) : null, read);
    }

    private GitHubDashboardService CreateGitHubClient(GitHubCredentialResolution credentials, string component) {
        var network = credentials.WrapHandler(new HttpClientHandler());
        return new GitHubDashboardService(credentials.Token!,
            usage is null ? network : new GitHubUsageHandler(usage, component, network));
    }
}
