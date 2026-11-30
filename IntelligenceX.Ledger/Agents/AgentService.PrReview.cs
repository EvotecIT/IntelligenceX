using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Agents;

internal sealed record WatchedReviewGitSource(string Directory, string MergeBase);

internal sealed partial class AgentService {
    private readonly SemaphoreSlim _reviewSourceGate = new(1, 1);

    private async Task<WatchedReviewGitSource?> PrepareWatchedReviewSourceAsync(CoordinationWork work, CancellationToken stop) {
        if (WatchedReviewSource.BaseCommit(work.Request) is not { } @base || work.Request.Checkpoint.PullRequest is not { } url ||
            !PullRequestCatalog.TryParse(url, out var repo, out _)) return null;
        var directory = Path.Combine(_settings.StateDirectory, "review-sources", LocalFiles.Hash(repo)[..24]);
        var head = work.Request.Checkpoint.Commit;
        var reference = "refs/ix-ledger/review-bases/" + LocalFiles.Hash(head, @base)[..32];
        await _reviewSourceGate.WaitAsync(stop).ConfigureAwait(false);
        try {
            Directory.CreateDirectory(directory);
            if (!File.Exists(Path.Combine(directory, "HEAD")) &&
                await ReporterWorkspaceCache.GitAsync(directory, ["init", "--bare", "--template="], stop).ConfigureAwait(false) is null) return null;
            var cached = (await ReporterWorkspaceCache.GitAsync(directory, ["rev-parse", "--verify", reference + "^{commit}"], stop)
                .ConfigureAwait(false))?.Trim();
            if (cached is { Length: 40 }) return new(directory, cached);
            var mergeBase = (await ReporterWorkspaceCache.GitAsync(directory, ["merge-base", @base, head], stop).ConfigureAwait(false))?.Trim();
            var remote = "https://github.com/" + repo + ".git";
            if (mergeBase is null) {
                if (await ReporterWorkspaceCache.GitAsync(directory, ["fetch", "--no-tags", "--depth=128", "--no-auto-maintenance",
                    remote, @base, head], stop, TimeSpan.FromMinutes(2)).ConfigureAwait(false) is null) return null;
                mergeBase = (await ReporterWorkspaceCache.GitAsync(directory, ["merge-base", @base, head], stop).ConfigureAwait(false))?.Trim();
            }
            if (mergeBase is not { Length: 40 } || await ReporterWorkspaceCache.GitAsync(directory, ["update-ref", reference, mergeBase], stop)
                .ConfigureAwait(false) is null) return null;
            return new(directory, mergeBase);
        } finally { _reviewSourceGate.Release(); }
    }
}
