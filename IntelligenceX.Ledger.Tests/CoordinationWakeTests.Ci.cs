using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed partial class CoordinationWakeTests {
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReplacingAnUnsentResultFreesItsSlotAndRejectsLateDelivery(bool held) {
        var state = CreateState();
        state.Policy.Ask = state.Policy.Ask with { MaximumWakes = 1 };
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci(), Sessions);
        engine.Wake(Ci("other") with { SessionId = "thread-b" }, Sessions);
        engine.Wake(Ci("claude") with { SessionProvider = "claude" }, Sessions);
        engine.Wake(Ci("client"), Sessions with { Id = "other-client" });
        engine.ChecksFinished("EvotecIT/Sample", 7, "Passed", Now);
        if (held) {
            engine.RecordWakeDelivery("wake-1", new("first", "sending"), PcHost);
            engine.RecordWakeDelivery("wake-1", new("first", "not-submitted", "codex-thread-busy"), PcHost);
            Assert.Equal("held", state.Wakes["wake-1"].Delivery?.Stage);
        }
        Assert.Equal("waiting", engine.Wake(Ci("new") with { Repo = "evotecit/sample" }, Sessions).State);
        Assert.Equal("cancelled", engine.Wake(Ci(), Sessions).State);
        Assert.Equal("delivery-needs-reconciliation", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordWakeDelivery("wake-1", new("late", "sending"), PcHost)).Message);
        Assert.Equal(["other", "claude", "client"], engine.WakesToDeliver(PcHost, 0).Items.Select(w => w.Id));
    }

    [Theory]
    [InlineData("queued", "codex-queued-for-holder", "queued")]
    [InlineData("submitted", "codex-turn-abc", "delivered")]
    [InlineData("uncertain", "delivery-unconfirmed", "uncertain")]
    [InlineData("not-submitted", "codex-thread-busy", "cancelled")]
    public void ReplacementWhileSendingWaitsForProofOfNonSubmission(string stage, string evidence, string expected) {
        var engine = new CoordinationEngine(CreateState(), Now);
        engine.Wake(Ci(), Sessions);
        engine.ChecksFinished("EvotecIT/Sample", 7, "Passed", Now);
        engine.RecordWakeDelivery("wake-1", new("first", "sending"), PcHost);
        engine.Wake(Ci("new"), Sessions);
        Assert.Equal("sending", engine.WakeStatus("wake-1", Sessions).Delivery?.Stage);
        Assert.Equal(expected, engine.RecordWakeDelivery("wake-1", new("first", stage, evidence), PcHost).State);
        Assert.Equal("waiting", engine.WakeStatus("new", Sessions).State);
    }

    private static PullRequestReadiness Green => new() {
        Repo = "EvotecIT/Sample", Pr = 7, State = "open", HeadSha = new string('a', 40),
        RecheckedAfterObservedHead = true, Checks = "green", CheckCount = 1
    };

    private static Task Observe(CoordinationStore store, PullRequestReadiness read, DateTimeOffset cutoff,
        Dictionary<long, string> heads) => store.ExecuteAsync((engine, _) => {
            engine.ObserveCiWakes(read.Repo, read.Pr, read, WakeWatcher.Outcome(read), cutoff, heads);
            return 0;
        }, Now.AddMinutes(1));

    [Theory]
    [InlineData("closed")]
    [InlineData("merged")]
    public async Task BusySessionRetiresOldResultsAfterRestartButKeepsAnExplicitClosureWake(string terminal) {
        var directory = LedgerTestPaths.NewDirectory("ci-retirement");
        var path = Path.Combine(directory, "coordination.sqlite");
        var policy = CreateState().Policy;
        try {
            using (var before = new CoordinationStore(path, policy)) {
                await before.InitializeAsync();
                await before.ExecuteAsync((engine, _) => engine.Wake(Ci(), Sessions), Now);
                await Observe(before, Green, Now, []);
                await before.ExecuteAsync((engine, _) => {
                    engine.RecordWakeDelivery("wake-1", new("try", "sending"), PcHost);
                    return engine.RecordWakeDelivery("wake-1", new("try", "not-submitted", "codex-thread-busy"), PcHost);
                }, Now.AddMinutes(1));
            }
            using var store = new CoordinationStore(path, policy);
            await store.InitializeAsync();
            var (pulls, heads) = await store.CiWatchesAsync(default);
            Assert.Equal([("evotecit/sample", 7)], pulls);
            Assert.Equal(Green.HeadSha, Assert.Single(heads).Value);
            var closed = Green with { State = terminal };
            await Observe(store, closed, Now, heads);
            Assert.Equal("due", await store.ReadAsync(s => s.Wakes["wake-1"].State));
            await store.ExecuteAsync((engine, _) => engine.Wake(Ci("other") with { SessionId = "thread-b" }, Sessions), Now.AddMinutes(2));
            await Observe(store, closed, Now.AddMinutes(3), heads);
            Assert.Equal("cancelled", await store.ReadAsync(s => s.Wakes["wake-1"].State));
            Assert.Equal("other", Assert.Single(await store.ExecuteAsync((engine, _) =>
                engine.WakesToDeliver(PcHost, 0).Items, Now.AddMinutes(4))).Id);
            Assert.Empty((await store.CiWatchesAsync(default)).Pulls);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Theory]
    [InlineData("merged")]
    [InlineData("rejected")]
    [InlineData("uncertain")]
    public async Task ASharedMergeWatchCannotRepublishItsPreflightResult(string result) {
        var engine = new CoordinationEngine(CreateState(), Now);
        engine.Wake(Ci(), Sessions);
        engine.ObserveCiWakes(Green.Repo, Green.Pr, Green, WakeWatcher.Outcome(Green), Now, new Dictionary<long, string>());
        var original = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        var latest = await WakeWatcher.AfterMergeAsync(Green, (result, result == "merged" ? new string('b', 40) : null),
            true, () => Task.FromResult(Green with { State = "closed" }));
        Assert.Equal(result == "merged" ? "merged" : "closed", latest.State);
        engine.ObserveCiWakes(latest.Repo, latest.Pr, latest, WakeWatcher.Outcome(latest), Now,
            new Dictionary<long, string> { [original.Order] = Green.HeadSha! });
        Assert.Equal("cancelled", engine.WakeStatus(original.Id, Sessions).State);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("green")]
    public void ANewHeadCannotExtendAnExpiredWait(string checks) {
        var state = CreateState();
        var wake = new CoordinationEngine(state, Now).Wake(Ci(), Sessions);
        var dueAt = wake.ExpiresAtUtc.AddMinutes(-1);
        var before = new CoordinationEngine(state, dueAt);
        before.ObserveCiWakes(Green.Repo, Green.Pr, Green, WakeWatcher.Outcome(Green), dueAt, new Dictionary<long, string>());
        var order = Assert.Single(before.WakesToDeliver(PcHost, 0).Items).Order;
        var after = new CoordinationEngine(state, wake.ExpiresAtUtc);
        var next = Green with { HeadSha = new string('b', 40), Checks = checks };
        after.ObserveCiWakes(next.Repo, next.Pr, next, WakeWatcher.Outcome(next), wake.ExpiresAtUtc,
            new Dictionary<long, string> { [order] = Green.HeadSha! });
        Assert.Contains("expired", Assert.Single(after.WakesToDeliver(PcHost, order).Items).Outcome);
    }

    [Fact]
    public void APassingRetryRefreshesTheUnsentFailureWithoutRestartingThePickupWindow() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci(), Sessions);
        var failed = Green with { Checks = "failing", FailingCheckCount = 1 };
        engine.ObserveCiWakes(failed.Repo, failed.Pr, failed, WakeWatcher.Outcome(failed), Now, new Dictionary<long, string>());
        var original = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        var after = new CoordinationEngine(state, Now.AddMinutes(2));
        after.ObserveCiWakes(Green.Repo, Green.Pr, Green, WakeWatcher.Outcome(Green), Now.AddMinutes(1),
            new Dictionary<long, string> { [original.Order] = Green.HeadSha! });
        var current = Assert.Single(after.WakesToDeliver(PcHost, original.Order).Items);
        Assert.Equal(original.DueAtUtc, current.DueAtUtc);
        Assert.Equal(WakeWatcher.Outcome(Green), current.Outcome);
    }

    [Fact]
    public void UnsentResultsFollowOnlyAVerifiedHeadAndRespectClaimsAndTheOriginalDeadline() {
        var engine = new CoordinationEngine(CreateState(), Now);
        var original = engine.Wake(Ci(), Sessions);
        var later = Green with { HeadSha = new string('a', 39) + "b", Checks = "pending" };
        Dictionary<long, string> heads = [];
        void Read(PullRequestReadiness read) =>
            engine.ObserveCiWakes(read.Repo, read.Pr, read, WakeWatcher.Outcome(read), Now, heads);
        Read(Green);
        var due = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        heads.Add(due.Order, Green.HeadSha!);
        Read(later with { RecheckedAfterObservedHead = false });
        Read(later with { ChecksHeadSha = Green.HeadSha });
        Read(Green with { State = "unknown" });
        Assert.Equal(due, engine.WakeStatus(due.Id, Sessions));
        Read(later);
        var waiting = engine.WakeStatus(due.Id, Sessions);
        Assert.Equal(("waiting", original.ExpiresAtUtc), (waiting.State, waiting.ExpiresAtUtc));
        Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
        Read(later with { Checks = "green" });
        Read(Green with { State = "merged" });
        var next = Assert.Single(engine.WakesToDeliver(PcHost, due.Order).Items);
        heads.Add(next.Order, later.HeadSha!);
        engine.RecordWakeDelivery(next.Id, new("claim", "sending"), PcHost);
        Read(later with { State = "merged" });
        Assert.Equal("delivered", engine.RecordWakeDelivery(next.Id, new("claim", "submitted", "codex-turn-1"), PcHost).State);
    }
}
