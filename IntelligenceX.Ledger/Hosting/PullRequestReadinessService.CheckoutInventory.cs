using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Storage;

namespace IntelligenceX.Ledger.Hosting;

internal sealed partial class PullRequestReadinessService {
    internal async Task<CheckoutInventory> ReadCheckoutInventoryAsync(string repo, LedgerStore ledger, CancellationToken token) {
        repo = ValidateOverviewRepo(repo, null);
        var now = DateTimeOffset.UtcNow;
        var observation = ReadOverviewSnapshotAsync(repo, null, token);
        var activity = await ledger.RepositoryActivityAsync(repo, now, token, details: true);
        var pulls = await observation;
        var exactHeads = (pulls.Coverage is null ? pulls.Page.Rows : []).ToLookup(row => row.HeadSha, row => row.Number, StringComparer.OrdinalIgnoreCase);
        var coverage = new List<string>();
        if (activity.CheckoutScans is null) coverage.Add("checkout-scans-unavailable");
        if (pulls.Coverage is not null) coverage.Add(pulls.Coverage);
        if (pulls.Page.NextCursor is not null) coverage.Add("open-pr-list-incomplete");
        return new(repo, (activity.Checkouts ?? []).Select(row => ClassifyCheckout(row, exactHeads, now)).ToArray(),
            activity.CheckoutScans ?? [], coverage.ToArray());
    }

    internal static CheckoutInventoryRow ClassifyCheckout(RepositoryCheckout row, ILookup<string, int> exactHeads, DateTimeOffset now) {
        var checkout = row.Checkout;
        var modified = checkout.ChangedFiles + checkout.UntrackedFiles;
        var prs = checkout.Commit is null ? [] : exactHeads[checkout.Commit].Order().ToArray();
        var state = checkout.State != "observed" || now - row.ObservedAtUtc > CheckoutScanner.Interval * 2 ? "unknown"
            : checkout.UnpushedCommits > 0 || checkout.ChangedFiles > 0 || checkout.UntrackedFiles > 0 || checkout.Stashes > 0 ? "local-work"
            : checkout.InDefaultBranch == true && checkout.UnpushedCommits == 0 && modified == 0 ? "merged"
            : prs.Length != 0 && checkout.UnpushedCommits == 0 && modified == 0 ? "covered-by-open-pr"
            : checkout.UnpushedCommits is null || checkout.InDefaultBranch is null || modified is null ? "unknown"
            : "needs-merge-proof";
        return new(row.Machine, checkout.Path, checkout.Branch, checkout.Commit, state, prs.Length == 0 ? null : prs,
            checkout.UnpushedCommits, modified, checkout.UnpushedBranches is { Length: > 0 } branches ? branches : null);
    }
}
