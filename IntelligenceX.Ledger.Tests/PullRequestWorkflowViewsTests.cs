using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Tray;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class PullRequestWorkflowViewsTests {
    private const string Pull = "https://github.com/Sample/Library/pull/41";
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AssociatedBranchDoesNotAttributeOwnershipAndExactClaimsKeepConflictingOwners() {
        var pr = LocalReporter.ItemId("pr", "github", Pull);
        var owner = Session("owner", "mac", Guid.NewGuid());
        owner = owner with { Work = new() { OwnedPullRequests = [pr] } };
        var observer = Session("observer", "pc", Guid.NewGuid()) with { Work = new() { OpenPullRequests = [pr] } };
        var ask = new PullRequestReadinessService.AskOwner(null,
            new("mac", "codex", owner.Session!.SourceSessionId.ToString(), "asked"));

        var single = Assert.Single(PullRequestReadinessService.Owners(Pull, [owner, observer], [ask]));
        Assert.Equal("asked", single.AskId);
        Assert.Equal(owner.Session!.SourceSessionId.ToString(), single.SessionId);
        var conflicting = observer with { Work = new() { OwnedPullRequests = [pr] } };
        Assert.Equal(2, PullRequestReadinessService.Owners(Pull, [owner, conflicting], [ask]).Length);
        Assert.Empty(PullRequestReadinessService.Owners(Pull, [observer], [ask]));
    }

    [Fact]
    public void CheckoutCoverageRequiresTheExactCleanHeadAndLeavesLocalOrStaleWorkVisible() {
        var head = new string('a', 40);
        var rows = new[] { (head, 41) }.ToLookup(row => row.head, row => row.Item2);
        var checkout = new CheckoutObservation("Sample/Library", "/work/library", "observed", false, "feature/sample",
            head, ChangedFiles: 0, UntrackedFiles: 0) { UnpushedCommits = 0, InDefaultBranch = false };
        var match = new RepositoryCheckout("studio", Now, checkout);

        Assert.Equal("covered-by-open-pr", PullRequestReadinessService.ClassifyCheckout(match, rows, Now).State);
        Assert.Equal("local-work", PullRequestReadinessService.ClassifyCheckout(match with {
            Checkout = checkout with { ChangedFiles = 1 }
        }, rows, Now).State);
        Assert.Equal("unknown", PullRequestReadinessService.ClassifyCheckout(match with { ObservedAtUtc = Now.AddHours(-1) }, rows, Now).State);
        Assert.Equal("needs-merge-proof", PullRequestReadinessService.ClassifyCheckout(match with {
            Checkout = checkout with { Commit = new string('b', 40) }
        }, rows, Now).State);
        Assert.Equal("merged", PullRequestReadinessService.ClassifyCheckout(match with {
            Checkout = checkout with { InDefaultBranch = true }
        }, rows, Now).State);
        Assert.Equal("unknown", PullRequestReadinessService.ClassifyCheckout(match with {
            Checkout = checkout with { UnpushedCommits = null }
        }, rows, Now).State);
        Assert.Equal("local-work", PullRequestReadinessService.ClassifyCheckout(match with {
            Checkout = checkout with { UnpushedCommits = null, Stashes = 1 }
        }, rows, Now).State);
    }

    private static LedgerItem Session(string id, string machine, Guid sessionId) => new() {
        Id = id, MachineId = machine, Provider = "codex", FirstObservedAtUtc = Now,
        Session = new() { SourceSessionId = sessionId }
    };
}
