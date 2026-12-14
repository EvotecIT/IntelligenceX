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

    private static FeedbackItem Thread(string id, string body, int comments = 1) => new(id, "src/a.cs", body, false, comments, "", false, id + "-" + comments);

    // A reply can raise a minor comment's severity or ask for a fix, and an edit can relabel it; both hold the merge and wake the owner.
    [Fact]
    public void AMinorCommentThatIsAnsweredOrRelabelledHoldsTheMergeAndWakesItsOwner() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        var pending = Ready(Now) with { Checks = "pending", PendingCheckCount = 1, Verdict = "waiting" };
        Assert.Equal(0, engine.ObservePullRequest(WithThreads(pending, Thread("t1", "🧹 Nitpick\nSpacing")), Now));

        var answered = WithThreads(Ready(Now.AddMinutes(1)), Thread("t1", "🧹 Nitpick\nSpacing", comments: 2));
        Assert.False(ReviewSeverity.OnlyMinorThreadsHold(answered));
        Assert.Equal(1, engine.ObservePullRequest(answered, Now));
        Assert.Equal(0, engine.ObservePullRequest(answered with { CheckedAtUtc = Now.AddMinutes(2) }, Now));

        // A fresh watch, since the notice above is still waiting to be delivered.
        engine = new CoordinationEngine(CreateState(), Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        var relabelled = WithThreads(pending with { CheckedAtUtc = Now.AddMinutes(3) }, Thread("t2", "🟡 Minor\nRename"));
        Assert.Equal(0, engine.ObservePullRequest(relabelled, Now));
        Assert.Equal(1, engine.ObservePullRequest(WithThreads(pending with { CheckedAtUtc = Now.AddMinutes(4) }, Thread("t2", "🟠 Major\nRename")), Now));
    }

    // A merge attempt GitHub refused before writing is retried only after a fresh quiet period.
    [Fact]
    public void ARetriedMergeWaitsForANewQuietPeriodAfterTheCandidateWasHeld() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        engine.ObservePullRequest(Ready(Now), Now);
        var at = Now + Settle;
        var claim = new CoordinationEngine(state, at, [Sessions]).ClaimPullRequestMerge(Ready(at), at, settle: Settle)!;
        Assert.True(new CoordinationEngine(state, at, [Sessions]).FinishPullRequestMerge(claim, "preflight-unavailable", null));

        var held = at.AddMinutes(1);
        engine = new CoordinationEngine(state, held, [Sessions]);
        engine.ObservePullRequest(WithThreads(Ready(held), Thread("t1", "Data is lost here.")), held);
        engine.ObservePullRequest(Ready(held.AddMinutes(1)), held);
        var early = held.AddMinutes(2);
        Assert.Null(new CoordinationEngine(state, early, [Sessions]).ClaimPullRequestMerge(Ready(early), early, settle: Settle));
        var later = held.AddMinutes(1) + Settle;
        Assert.NotNull(new CoordinationEngine(state, later, [Sessions]).ClaimPullRequestMerge(Ready(later), later, settle: Settle));
    }

    // After a push, the session asks for a merge of the new head; the request for the old one must not keep waking it.
    [Fact]
    public void ASessionsNewMergeRequestReplacesItsOlderOneForThatPullRequest() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        engine.WatchPullRequest(Merge with { Id = "other-session", SessionId = "Thread-B" }, Sessions);
        engine.WatchPullRequest(Merge with { Id = "merge-2", ExpectedHead = new('c', 40) }, Sessions);
        Assert.Equal("cancelled", engine.PullRequestWatchStatus("merge", Sessions).State);
        Assert.Equal("watching", engine.PullRequestWatchStatus("merge-2", Sessions).State);
        Assert.Equal("watching", engine.PullRequestWatchStatus("other-session", Sessions).State);
    }

    // A request whose head was pushed over can't merge, so new comments on the newer head are not its business.
    [Fact]
    public void AMergeRequestWhoseHeadMovedOnWakesItsSessionOnlyWhenThePullRequestCloses() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        // The first comment wakes the session; the second waits behind that notice when the push lands.
        Assert.Equal(1, engine.ObservePullRequest(WithThreads(Ready(Now), Thread("t1", "Data is lost here.")), Now));
        Assert.Equal(0, engine.ObservePullRequest(WithThreads(Ready(Now.AddMinutes(1)), Thread("t1", "Data is lost here."),
            Thread("t2", "This crashes.")), Now));
        var pushed = Ready(Now.AddMinutes(2)) with { HeadSha = new('c', 40) };
        Assert.Equal(0, engine.ObservePullRequest(WithThreads(pushed, Thread("t3", "Data is lost here too.")), Now));
        var notified = engine.PullRequestWatchStatus("merge", Sessions).NotificationId!;
        Assert.Empty(state.PrWatches["merge"].Pending!);

        // Once the first notice is gone, the only thing left to report is the close.
        state.Wakes.Remove(notified);
        Assert.Equal(1, engine.ObservePullRequest(pushed with { CheckedAtUtc = Now.AddMinutes(3), State = "merged" }, Now));
    }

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
    [InlineData("The Minor property is discarded when persisting this record.", false)]
    [InlineData("_⚠️ Potential issue_ | _🟡 Minor_\nRename it", true)]
    public void OnlyAnExplicitLowLabelMakesACommentMinor(string body, bool minor) =>
        Assert.Equal(minor, ReviewSeverity.IsMinor(body));

    [Theory]
    [InlineData("nit: use TryGetValue", "src/a.cs: use TryGetValue")]
    [InlineData("P3 Badge  Rename the helper\nMore text", "src/a.cs: Rename the helper")]
    [InlineData("🧹 Nitpick\nSpacing", "src/a.cs: Spacing")]
    public void AFollowUpKeepsTheCommentsOwnText(string body, string summary) =>
        Assert.Equal(summary, ReviewSeverity.Summary(Thread("t", body)));

    // The writer's own reply, left when resolving failed, doesn't count as a reviewer answering.
    [Fact]
    public void OnlyAReplyFromSomeoneElseStopsTheWriterSettlingAThread() {
        Assert.True(ReviewSeverity.Settleable(Thread("t", "🟡 Minor\nRename") with { Comments = 2, Latest = ReviewSeverity.MinorReply }));
        Assert.False(ReviewSeverity.Settleable(Thread("t", "🟡 Minor\nRename") with { Comments = 2, Latest = "Please fix before merging." }));
    }

    // Without a reported check the readiness reader still says green; the quiet period must not start there.
    [Fact]
    public void TheQuietPeriodStartsOnlyOnceAChecksReported() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now, [Sessions]);
        engine.WatchPullRequest(Merge, Sessions);
        engine.ObservePullRequest(Ready(Now) with { CheckCount = 0 }, Now);
        var later = Now + Settle;
        engine.ObservePullRequest(Ready(later), later);
        Assert.Null(new CoordinationEngine(state, later, [Sessions]).ClaimPullRequestMerge(Ready(later), later, settle: Settle));
    }

    [Fact]
    public void ALabelFarDownTheCommentIsProseNotASeverity() =>
        Assert.False(ReviewSeverity.IsMinor(new string('x', 400) + " Minor"));
}
