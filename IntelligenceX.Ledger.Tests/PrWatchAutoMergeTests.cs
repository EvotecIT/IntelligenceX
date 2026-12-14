using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

/// <summary>Merges an agent asks for: they wait for a quiet period, and only comments that need a fix hold them.</summary>
public sealed class PrWatchAutoMergeTests {
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(10);
    private static readonly CoordinationPrincipal Sessions = new("pc-sessions", "client", "unused", ["sample"], "pc");
    private static readonly CoordinationPrincipal PcHost = new("pc-host", "host", "unused", ["sample"], "pc");

    private static CoordinationState CreateState() => new() { Policy = new(1, [
        new("pc", 1, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["codex"]) ]) };

    private static readonly CoordinationPrWatchRequest Merge = new("merge", "sample", "EvotecIT/Sample", 7, "codex", "Thread-A",
        Action: "merge", ExpectedHead: new('a', 40));

    private static PullRequestReadiness Ready(DateTimeOffset at) => new() {
        Repo = "EvotecIT/Sample", Pr = 7, State = "open", Draft = false, Checks = "green", CheckCount = 5,
        Mergeable = "mergeable", MergeState = "clean", Verdict = "ready", RecheckedAfterObservedHead = true,
        CheckedAtUtc = at, HeadSha = new('a', 40), BaseSha = new('b', 40)
    };

    private static PullRequestReadiness WithThreads(PullRequestReadiness read, params FeedbackItem[] threads) => read with {
        Verdict = "blocked", Reasons = ["unresolved-review-threads"], MergeState = "blocked",
        UnresolvedThreads = threads.Length, UnresolvedThreadIds = threads.Select(thread => thread.Id).ToArray(), Feedback = threads
    };

    private static FeedbackItem Thread(string id, string body) => new(id, "src/a.cs", body, false, 1, "", false, id + "-1");

    // Reviewers often post a minute or two after the checks; a merge must not beat them.
    [Fact]
    public void AnAgentsMergeWaitsUntilThePullRequestHasStayedReadyForTheQuietPeriod() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        engine.ObservePullRequest(Ready(Now), Now);
        Assert.Null(engine.ClaimPullRequestMerge(Ready(Now), Now, settle: Settle));

        var blip = Now.AddMinutes(5);
        engine.ObservePullRequest(Ready(blip) with { Checks = "pending", Verdict = "waiting" }, blip);
        engine.ObservePullRequest(Ready(blip.AddMinutes(1)), blip);
        var settled = blip.AddMinutes(1) + Settle;
        Assert.Null(new CoordinationEngine(state, Now + Settle, [Sessions]).ClaimPullRequestMerge(Ready(Now + Settle), Now + Settle, settle: Settle));
        var claim = new CoordinationEngine(state, settled, [Sessions]).ClaimPullRequestMerge(Ready(settled), settled, settle: Settle);
        Assert.Equal(Merge.ExpectedHead, Assert.IsType<PrWatchMergeCommand>(claim).HeadCommit);
    }

    // Minor comments are settled by the writer and listed for later; only one that needs a fix wakes the agent.
    [Fact]
    public void OnlyACommentThatHoldsTheMergeWakesItsOwnerAndFollowUpsReachTheMergeNotice() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        Assert.Equal(0, engine.ObservePullRequest(Ready(Now), Now));

        var minor = WithThreads(Ready(Now.AddMinutes(1)), Thread("t1", "🟡 Minor · Quick win\nRename the field"));
        Assert.True(ReviewSeverity.OnlyMinorThreadsHold(minor));
        Assert.Equal(0, engine.ObservePullRequest(minor, Now));
        Assert.True(engine.NoteFollowUps(minor.Repo, minor.Pr, minor.HeadSha!, [ReviewSeverity.Summary(minor.Feedback[0])]));

        var serious = WithThreads(Ready(Now.AddMinutes(2)), minor.Feedback[0],
            Thread("t2", "Two chats can both pass the check before either writes the file."));
        Assert.False(ReviewSeverity.OnlyMinorThreadsHold(serious));
        Assert.Equal(1, engine.ObservePullRequest(serious, Now));
        Assert.Contains("review-thread", Assert.Single(engine.WakesToDeliver(PcHost, 0).Items).Outcome);

        var merged = Ready(Now.AddMinutes(3)) with { State = "merged" };
        engine.ObservePullRequest(merged, Now);
        Assert.Equal(["src/a.cs: Rename the field"], engine.PullRequestWatchStatus(Merge.Id, Sessions).Merge!.FollowUps!);
        Assert.Contains(engine.WakesToDeliver(PcHost, 0).Items, wake => wake.Outcome!.Contains("1 minor review comments were left for later"));
    }

    [Theory]
    [InlineData("P3 Badge  Rename the helper", true)]
    [InlineData("🟡 Minor · Functional Correctness · Quick win\nRecord opt-outs", true)]
    [InlineData("🧹 Nitpick\nSpacing", true)]
    [InlineData("nit: spacing", true)]
    [InlineData("P2 Badge  Revalidate permissions for an adopted host", false)]
    [InlineData("🟠 Major · Minor wording\nRace between hooks", false)]
    [InlineData("Two eligible chats can both pass the live-host check.", false)]
    [InlineData("This is a minor issue, but it loses data.", false)]
    public void OnlyAnExplicitLowLabelMakesACommentMinor(string body, bool minor) =>
        Assert.Equal(minor, ReviewSeverity.IsMinor(body));

    [Fact]
    public void ALabelFarDownTheCommentIsProseNotASeverity() =>
        Assert.False(ReviewSeverity.IsMinor(new string('x', 400) + " Minor"));
}
