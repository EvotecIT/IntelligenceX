using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

internal sealed partial class PullRequestReadinessService {
    private const int OverviewPageLimit = 5;
    private const int FailurePreviewLimit = 8;
    private readonly SemaphoreSlim _overviewGate = new(1, 1);
    private readonly Dictionary<(string Repo, string? After), (OverviewSnapshot Snapshot, DateTimeOffset RetryAtUtc)> _overviews = [];

    private sealed record OverviewSnapshot(DateTimeOffset AsOfUtc, GitHubPullRequestOverviewPage Page, string? Coverage);

    internal async Task<PullRequestOverview> ReadOverviewAsync(string repo, string? after, LedgerRuntime runtime,
        CoordinationStore? coordination, CancellationToken token) {
        repo = ValidateOverviewRepo(repo, after);
        var snapshot = await ReadOverviewSnapshotAsync(repo, after, token);
        if (snapshot.Page.Rows.Length == 0)
            return new(repo, snapshot.AsOfUtc, snapshot.Coverage is null ? snapshot.Page.Total : null, [], snapshot.Page.NextCursor, snapshot.Coverage);
        var now = DateTimeOffset.UtcNow;
        var items = runtime.ItemsAsync(now, token);
        var asks = coordination?.ReadAsync(state => OpenPullRequestAsks(state), token) ?? Task.FromResult(Array.Empty<AskOwner>());
        await Task.WhenAll(items, asks);
        return new(repo, snapshot.AsOfUtc, snapshot.Page.Total, snapshot.Page.Rows.Select(pr =>
            OverviewRow(pr, Owners(pr.Url, items.Result, asks.Result))).ToArray(), snapshot.Page.NextCursor, snapshot.Coverage);
    }

    private static string ValidateOverviewRepo(string repo, string? after) {
        repo = RepositoryOverlapEvaluator.NormalizeRepo(repo);
        if (repo.Split('/') is not [var owner, var name] || !Catalog.WorkCatalogSettings.ValidName(owner) ||
            !Catalog.WorkCatalogSettings.ValidName(name) || after is { Length: 0 or > 512 })
            throw new ArgumentException("Expected owner/repo and an optional GitHub cursor.");
        return repo;
    }

    private async Task<OverviewSnapshot> ReadOverviewSnapshotAsync(string repo, string? after, CancellationToken token) {
        await _overviewGate.WaitAsync(token);
        try {
            var key = (repo, after);
            var now = DateTimeOffset.UtcNow;
            if (_overviews.TryGetValue(key, out var previous) && now < previous.RetryAtUtc) return previous.Snapshot;
            OverviewSnapshot result;
            try {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                var overview = await ReadGitHubAsync(repo, async github => {
                    var rows = new Dictionary<int, GitHubPullRequestSummary>();
                    var cursor = after;
                    var total = 0;
                    for (var page = 0; page < OverviewPageLimit; page++) {
                        var batch = await github.FetchOpenPullRequestOverviewAsync(repo, cursor, deadline.Token);
                        foreach (var row in batch.Rows) rows[row.Number] = row;
                        cursor = batch.NextCursor;
                        total = batch.Total;
                        if (cursor is null) break;
                    }
                    return new GitHubPullRequestOverviewPage(rows.Values.ToArray(), total, cursor);
                }, deadline.Token);
                result = new(DateTimeOffset.UtcNow, overview, null);
            } catch (GitHubRepositoryAccessException) {
                result = OverviewReadFailure(previous.Snapshot, RepositoryNotReadable);
            } catch (Exception error) when (error is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException) {
                result = OverviewReadFailure(previous.Snapshot, "github-read-unavailable");
            } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                result = OverviewReadFailure(previous.Snapshot, "github-read-timeout");
            }
            if (_overviews.Count >= 16 && !_overviews.ContainsKey(key))
                _overviews.Remove(_overviews.MinBy(pair => pair.Value.RetryAtUtc).Key);
            _overviews[key] = (result, DateTimeOffset.UtcNow.AddSeconds(result.Coverage is null ? 60 : 5));
            return result;
        } finally { _overviewGate.Release(); }
    }

    private static OverviewSnapshot OverviewReadFailure(OverviewSnapshot? previous, string reason) =>
        previous is not null && (previous.Coverage is null || previous.Coverage.StartsWith("stale:", StringComparison.Ordinal))
            ? previous with { Coverage = "stale:" + reason }
            : new(DateTimeOffset.UtcNow, new([], 0, null), reason);

    internal static PullRequestOverviewRow OverviewRow(GitHubPullRequestSummary row, PullRequestOwner[] owners) {
        var groups = row.Checks?.ToLookup(check => check.State);
        var green = groups?[GitHubReadinessCheckState.Green];
        var failures = groups?[GitHubReadinessCheckState.Failing];
        return new(row.Number, row.BaseBranch, row.BaseSha, row.HeadSha, row.Mergeable.ToLowerInvariant(), row.MergeState.ToLowerInvariant(),
            green?.Count(check => check.Conclusion is not ("SKIPPED" or "NEUTRAL")), failures?.Count(),
            groups?[GitHubReadinessCheckState.Pending].Count() + groups?[GitHubReadinessCheckState.Unknown].Count(),
            green?.Count(check => check.Conclusion is "SKIPPED" or "NEUTRAL"), row.UnresolvedThreadIds?.Length,
            owners.Length switch { 0 => "unknown", 1 => "observed", _ => "ambiguous" }) {
            Draft = row.Draft,
            FailingChecks = failures?.Any() == true ? failures.Select(check => check.Name.Length > 120 ? check.Name[..120] : check.Name)
                .Distinct(StringComparer.Ordinal).Take(FailurePreviewLimit).ToArray() : null,
            Owners = owners.Length == 0 ? null : owners.Take(3).ToArray()
        };
    }

    internal sealed record AskOwner(string? PullRequest, PullRequestOwner Owner);

    private static AskOwner[] OpenPullRequestAsks(CoordinationState state) => state.Work.Values
        .Where(work => work.Origin == "ask" && !work.Request.ReadOnly && work.Request.Helper?.Output is not ("review" or "visual-review") &&
            work.State is "queued" or "admitted" or "submitted" or "started" or "question" or "reconcile")
        .Select(work => (Work: work, Binding: state.Bindings.GetValueOrDefault(work.Request.Id)))
        .Where(entry => entry.Work.Request.Checkpoint.PullRequest is not null || entry.Binding?.Generation == entry.Work.Generation)
        .Select(entry => {
            var work = entry.Work;
            var target = entry.Binding?.Generation == work.Generation ? entry.Binding : null;
            var origin = work.Request.ReturnTo;
            return new AskOwner(work.Request.Checkpoint.PullRequest, new(target?.MachineId ?? origin?.MachineId ?? work.Machine ?? "unknown",
                target?.Provider ?? origin?.Provider ?? work.Provider ?? "unknown", target?.SessionId ?? origin?.SessionId, work.Request.Id));
        }).ToArray();

    internal async Task<PullRequestOwner?> ReadExactOwnerAsync(string url, LedgerRuntime runtime, CoordinationStore coordination,
        CancellationToken token) {
        var now = DateTimeOffset.UtcNow;
        var items = runtime.ItemsAsync(now, token);
        var asks = coordination.ReadAsync(OpenPullRequestAsks, token);
        await Task.WhenAll(items, asks);
        var active = items.Result.Where(item => item.Session?.LastActivityAtUtc >= now.AddMinutes(-30) &&
            item.Current is { LastKnown: false, Value: "working" or "waiting" or "needs-you" }).ToArray();
        var owners = Owners(url, active, asks.Result);
        return owners.Length == 1 && owners[0].SessionId is not null ? owners[0] : null;
    }

    internal static PullRequestOwner[] Owners(string url, LedgerItem[] items, AskOwner[] asks) {
        var normalized = url.TrimEnd('/');
        var legacyIds = new[] { normalized, normalized + "/", normalized.ToLowerInvariant(), normalized.ToLowerInvariant() + "/" }
            .Select(link => LocalReporter.ItemId("pr", "github", link)).ToHashSet(StringComparer.Ordinal);
        var reference = CoordinationAsk.PullRequestReference(url);
        var sessions = items.Where(item => item.Kind == "session" && item.Session is { Archived: not true, SourceSessionId: not null } &&
                item.Work?.OwnedPullRequests.Any(id => legacyIds.Contains(id) ||
                    reference is not null && item.Session.Repository?.PullRequests.Any(link =>
                        string.Equals(CoordinationAsk.PullRequestReference(link), reference, StringComparison.OrdinalIgnoreCase) &&
                        LocalReporter.ItemId("pr", "github", link) == id) == true) == true)
            .Select(item => new PullRequestOwner(item.MachineId, item.Provider, item.Session!.SourceSessionId!.Value.ToString())).ToArray();
        var sessionIds = sessions.Select(candidate => (candidate.Machine, candidate.Provider, candidate.SessionId)).ToHashSet();
        var exactAsks = asks.Where(ask => reference is not null && string.Equals(CoordinationAsk.PullRequestReference(ask.PullRequest),
                reference, StringComparison.OrdinalIgnoreCase) ||
            sessionIds.Contains((ask.Owner.Machine, ask.Owner.Provider, ask.Owner.SessionId))).Select(ask => ask.Owner);
        return exactAsks.Concat(sessions).GroupBy(candidate => (candidate.Machine, candidate.Provider, candidate.SessionId,
            Unbound: candidate.SessionId is null ? candidate.AskId : null)).Select(group => group.First()).ToArray();
    }
}
