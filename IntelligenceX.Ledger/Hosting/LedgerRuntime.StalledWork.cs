using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Hosting;

internal sealed partial class LedgerRuntime {
    internal async Task<StalledWork[]> StalledWorkAsync(DateTimeOffset now, CancellationToken token) {
        var (snapshot, _) = await ReadWorkSnapshotAsync(now, token);
        var items = snapshot.Current.Where(item => item is {
            Kind: "session", Current: { Value: "stuck", ReasonCode: "no-progress", LastKnown: false },
            Session: { TurnOpen: true, Archived: not true, Repository: { Worktree: not null, Commit: not null } }
        } && !string.IsNullOrWhiteSpace(item.Session!.Repository!.Repo)).ToArray();
        var repos = items.Select(item => RepositoryOverlapEvaluator.NormalizeRepo(item.Session!.Repository!.Repo)).Distinct().ToArray();
        var checkouts = (await _store.CheckoutsForReposAsync(repos, token)).ToLookup(row => CheckoutKey(row.Machine, row.Checkout.Repo, row.Checkout.Path));
        return items.SelectMany(item => {
            var repository = item.Session!.Repository!;
            return checkouts[CheckoutKey(item.MachineId, repository.Repo, repository.Worktree!)]
                .Select(row => UnpublishedStall(item, repository, row, now)).OfType<StalledWork>();
        }).OrderByDescending(row => row.SinceUtc).Take(100).ToArray();
    }

    private static (string Machine, string Repo, string? Path) CheckoutKey(string machine, string repo, string path) =>
        (machine, RepositoryOverlapEvaluator.NormalizeRepo(repo), RepositoryOverlapEvaluator.WorktreeKey(path));

    internal static StalledWork? UnpublishedStall(LedgerItem item, RepositoryObservation repository, RepositoryCheckout row, DateTimeOffset now) {
        var checkout = row.Checkout;
        if (checkout.State != "observed" || now - row.ObservedAtUtc > CheckoutScanner.Interval * 2 ||
            !string.Equals(checkout.Commit, repository.Commit, StringComparison.OrdinalIgnoreCase)) return null;
        var changed = checkout.ChangedFiles ?? 0;
        var untracked = checkout.UntrackedFiles ?? 0;
        if (checkout.UnpushedCommits is not > 0 && changed == 0 && untracked == 0) return null;
        var pull = repository.PullRequests.Select(CoordinationAsk.PullRequestReference).Where(value => value is not null).Distinct().Take(2).ToArray();
        var verdict = item.Current!;
        return new(item.Id, verdict.EpisodeId, item.MachineId, repository.Repo, pull.Length == 1 ? pull[0] : null,
            verdict.SinceUtc, checkout.UnpushedCommits, changed, untracked);
    }
}
