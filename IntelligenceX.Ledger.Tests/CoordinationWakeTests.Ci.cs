using System.Net;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed partial class CoordinationWakeTests {
    [Fact]
    public void SameCommitRerunWithdrawsUnsentSuccessUntilItFinishes() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var original = engine.Wake(Ci(), Sessions);
        Dictionary<long, string> heads = [];
        void Read(PullRequestReadiness read) =>
            engine.ObserveCiWakes(read.Repo, read.Pr, read, WakeWatcher.Outcome(read), Now, heads);
        Read(Green);
        var due = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        heads.Add(due.Order, Green.HeadSha!);
        Read(Green with { Checks = "pending", PendingCheckCount = 1, RecheckedAfterObservedHead = false });
        Assert.Equal(due, engine.WakeStatus(due.Id, Sessions));
        Read(Green with { Checks = "pending", PendingCheckCount = 1 });
        Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
        var failed = Green with { Checks = "failing", FailingCheckCount = 1 };
        Read(failed);
        var current = Assert.Single(engine.WakesToDeliver(PcHost, due.Order).Items);
        Assert.Equal((original.ExpiresAtUtc, due.DueAtUtc, WakeWatcher.Outcome(failed)),
            (current.ExpiresAtUtc, current.DueAtUtc, current.Outcome));
    }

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
    [InlineData("closed", false, false)]
    [InlineData("merged", false, false)]
    [InlineData("closed", true, false)]
    [InlineData("merged", true, false)]
    [InlineData("merged", true, true)]
    public async Task BusySessionRetiresOldResultsAfterRestartButKeepsAnExplicitClosureWake(string terminal, bool rearm, bool loseAccess) {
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
            var (pulls, heads, _) = await store.CiWatchesAsync(default);
            Assert.Equal([("evotecit/sample", 7)], pulls);
            Assert.Equal(Green.HeadSha, Assert.Single(heads).Value);
            var closed = Green with { State = terminal };
            await Observe(store, closed, Now, heads);
            Assert.Equal("due", await store.ReadAsync(s => s.Wakes["wake-1"].State));
            if (rearm) {
                await Observe(store, Green with { HeadSha = new string('b', 40), Checks = "pending" }, Now.AddMinutes(2), heads);
                Assert.Equal("waiting", await store.ReadAsync(s => s.Wakes["wake-1"].State));
                heads = (await store.CiWatchesAsync(default)).Heads;
            }
            if (loseAccess) {
                var unreadable = new PullRequestReadiness { Repo = Green.Repo, Pr = Green.Pr, State = "unknown",
                    Reasons = [PullRequestReadinessService.RepositoryNotReadable] };
                await Observe(store, unreadable, Now.AddMinutes(2), heads);
                Assert.Equal(WakeWatcher.Outcome(unreadable), await store.ReadAsync(s => s.Wakes["wake-1"].Outcome));
                (pulls, heads, _) = await store.CiWatchesAsync(default);
                Assert.Equal([("evotecit/sample", 7)], pulls);
            }
            await store.ExecuteAsync((engine, _) => engine.Wake(Ci("other") with { SessionId = "thread-b" }, Sessions), Now.AddMinutes(2));
            await Observe(store, closed, Now.AddMinutes(3), heads);
            Assert.Equal("cancelled", await store.ReadAsync(s => s.Wakes["wake-1"].State));
            Assert.Equal("other", Assert.Single(await store.ExecuteAsync((engine, _) =>
                engine.WakesToDeliver(PcHost, 0).Items, Now.AddMinutes(4))).Id);
            Assert.Empty((await store.CiWatchesAsync(default)).Pulls);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public async Task AClaimReturnedDuringTheReadIsStillRetiredByTheObservedMerge() {
        var directory = LedgerTestPaths.NewDirectory("ci-return-during-read");
        try {
            using var store = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), CreateState().Policy);
            await store.InitializeAsync();
            var wake = await store.ExecuteAsync((engine, _) => engine.Wake(Ci(), Sessions), Now);
            await Observe(store, Green, Now, []);
            await store.ExecuteAsync((engine, _) => engine.RecordWakeDelivery(wake.Id, new("claim", "sending"), PcHost), Now.AddMinutes(2));
            var snapshot = await store.CiWatchesAsync(default);
            Assert.Equal([("evotecit/sample", 7)], snapshot.Pulls);
            await store.ExecuteAsync((engine, _) => engine.RecordWakeDelivery(wake.Id,
                new("claim", "not-submitted", "codex-thread-busy"), PcHost), Now.AddMinutes(3));
            await Observe(store, Green with { State = "merged" }, Now.AddMinutes(2), snapshot.Heads);
            Assert.Equal("cancelled", await store.ReadAsync(s => s.Wakes[wake.Id].State));
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void CiWakesRespectClientAndHostAccessAtRegistrationObservationAndClaim() {
        var state = CreateState();
        var client = Sessions with { Projects = ["sample"] };
        var host = PcHost with { Projects = ["sample"] };
        var scoped = new CoordinationEngine(state, Now, [client, host]);
        Assert.Equal("project-not-authorized", Assert.Throws<CoordinationConflictException>(() => scoped.Wake(Ci(), client)).Message);
        state.Policy.AllowedRepositoryOwners = ["evotecit"];
        var wake = scoped.Wake(Ci(), client);
        var heads = new Dictionary<long, string>();
        scoped.ObserveCiWakes(Green.Repo, Green.Pr, Green, WakeWatcher.Outcome(Green), Now, heads);
        var due = Assert.Single(scoped.WakesToDeliver(host, 0).Items);
        heads.Add(due.Order, Green.HeadSha!);
        state.Policy.AllowedRepositoryOwners = [];
        var hostDenied = new CoordinationEngine(state, Now, [Sessions, host]);
        var clientDenied = new CoordinationEngine(state, Now, [client, host with { Projects = ["evotecit/sample"] }]);
        foreach (var engine in new[] { hostDenied, clientDenied }) {
            Assert.Empty(engine.CiCandidates());
            var failed = Green with { Checks = "failing", FailingCheckCount = 1 };
            engine.ObserveCiWakes(Green.Repo, Green.Pr, failed, WakeWatcher.Outcome(failed), Now, heads);
            Assert.Equal(due.Outcome, state.Wakes[wake.Id].Outcome);
            Assert.Empty(engine.WakesToDeliver(host, 0).Items);
            Assert.Equal("project-not-authorized", Assert.Throws<CoordinationConflictException>(() =>
                engine.RecordWakeDelivery(wake.Id, new("claim", "sending"), host)).Message);
        }
        var allowed = new CoordinationEngine(state, Now, [client, host]) {
            RepositoryAliases = new Dictionary<string, string> { ["evotecit/sample"] = "sample" }
        };
        Assert.Equal(due, Assert.Single(allowed.CiCandidates()));
        Assert.Equal(due, Assert.Single(allowed.WakesToDeliver(host, 0).Items));
    }

    [Fact]
    public async Task CloseStillRetiresARearmedWaitWhenItsTimerFiresDuringTheRead() {
        var directory = LedgerTestPaths.NewDirectory("ci-close-timeout");
        try {
            using var store = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), CreateState().Policy);
            await store.InitializeAsync();
            var wake = await store.ExecuteAsync((engine, _) => engine.Wake(Ci(), Sessions), Now);
            await Observe(store, Green, Now, []);
            var next = Green with { HeadSha = new string('b', 40), Checks = "pending" };
            await Observe(store, next, Now.AddMinutes(2), (await store.CiWatchesAsync(default)).Heads);
            var snapshot = await store.CiWatchesAsync(default);
            var started = wake.ExpiresAtUtc.AddSeconds(-1);
            await store.ApplyTimersAsync(wake.ExpiresAtUtc, default);
            var timedOut = await store.ReadAsync(s => s.Wakes[wake.Id]);
            Assert.Contains("expired", timedOut.Outcome);
            Assert.False(snapshot.Heads.ContainsKey(timedOut.Order));
            var merged = next with { State = "merged" };
            var result = await store.ExecuteAsync((engine, _) => {
                engine.ObserveCiWakes(merged.Repo, merged.Pr, merged, WakeWatcher.Outcome(merged), started, snapshot.Heads, snapshot.Rearmed);
                return engine.WakeStatus(wake.Id, Sessions);
            }, wake.ExpiresAtUtc.AddSeconds(1));
            Assert.Equal("cancelled", result.State);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void AHostCannotClaimAnExpiredCiResultBetweenTimerPasses() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var wake = engine.Wake(Ci(), Sessions);
        engine.ChecksFinished(Green.Repo, Green.Pr, "Passed", Now);
        var listed = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        var expired = new CoordinationEngine(state, wake.ExpiresAtUtc);
        Assert.Empty(expired.WakesToDeliver(PcHost, 0).Items);
        Assert.Equal("wake-pickup-expired", Assert.Throws<CoordinationConflictException>(() =>
            expired.RecordWakeDelivery(wake.Id, new("claim", "sending"), PcHost, listed.Order)).Message);
        expired.ApplyWakes();
        Assert.Equal("refused", expired.WakeStatus(wake.Id, Sessions).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaudeHookUsesOnlyTheCurrentVerdictWhenTheResultChangesBeforeClaim(bool rolledBackWriter) {
        var directory = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("claude-ci-claim")).FullName;
        var session = Guid.NewGuid().ToString("D");
        var engine = new CoordinationEngine(CreateState(), Now);
        var wake = engine.Wake(Ci() with { SessionProvider = "claude", SessionId = session }, Sessions);
        var failed = Green with { Checks = "failing", FailingCheckCount = 1 };
        engine.ObserveCiWakes(failed.Repo, failed.Pr, failed, WakeWatcher.Outcome(failed), Now, new Dictionary<long, string>());
        var first = engine.WakeStatus(wake.Id, Sessions);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapGet("/api/coordination/v1/results", () => new CoordinationResultPage([], null));
        app.MapGet("/api/coordination/v1/questions", () => new CoordinationQuestionPage([], null));
        app.MapGet("/api/coordination/v1/wakes", () => engine.WakesToDeliver(PcHost, 0, session));
        var stages = new List<string>();
        app.MapPost("/api/coordination/v1/wakes/{id}/delivery", (string id, CoordinationWakeDeliveryCommand command, long? expectedOrder) => {
            stages.Add(command.Stage);
            if (command.Stage == "sending" && engine.WakeStatus(id, Sessions).Order == first.Order)
                engine.ObserveCiWakes(Green.Repo, Green.Pr, Green, WakeWatcher.Outcome(Green), Now,
                    new Dictionary<long, string> { [first.Order] = Green.HeadSha! });
            try { return Results.Ok(engine.RecordWakeDelivery(id, command, PcHost, rolledBackWriter ? null : expectedOrder)); }
            catch (CoordinationConflictException error) { return Results.Conflict(new { error = error.Message }); }
        });
        try {
            await app.StartAsync();
            var host = Path.Combine(directory, "host.json");
            var config = Path.Combine(directory, "agent.json");
            await File.WriteAllTextAsync(host, JsonSerializer.Serialize(new CoordinationClientSettings(app.Urls.Single(), new string('h', 32)), LedgerJson.Options));
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new {
                machineId = "pc", coordinationConfig = host, stateDirectory = directory
            }));
            await File.WriteAllTextAsync(Path.Combine(directory, "boot.json"), """{"BootId":"fixture-boot"}""");
            async Task<string> Hook(string name, int exit, string? prompt = null) {
                using var output = new StringWriter();
                var input = JsonSerializer.Serialize(new { session_id = session, hook_event_name = name, prompt,
                    file_path = LedgerInbox.WakeSignalPath(directory, session) });
                Assert.Equal(exit, await LedgerInbox.RunAsync(config, new StringReader(input), output, LedgerTestLimits.UnhurriedInbox));
                return output.ToString();
            }
            await Hook("SessionStart", 0);
            var trigger = await Hook("FileChanged", 2);
            var refreshed = await Hook("UserPromptSubmit", 0, trigger);
            if (!rolledBackWriter) {
                Assert.Empty(refreshed);
                Assert.Equal(["sending"], stages);
                var released = Assert.Single(engine.WakesToDeliver(PcHost, 0, session).Items);
                Assert.True(released.Order > first.Order);
                Assert.Null(released.Delivery);
                refreshed = await Hook("UserPromptSubmit", 0, trigger);
            }
            Assert.Contains(WakeWatcher.Outcome(Green)!, refreshed);
            Assert.DoesNotContain("failing", refreshed);
            Assert.Equal("queued", engine.WakeStatus(wake.Id, Sessions).State);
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
        var expired = Assert.Single(after.WakesToDeliver(PcHost, order).Items);
        Assert.Contains("expired", expired.Outcome);
        Assert.Equal(dueAt, expired.DueAtUtc);
        var evidence = Assert.Single(after.Changes, c => c.Sequence == expired.Order).EvidenceRef;
        var merged = next with { State = "merged" };
        after.ObserveCiWakes(next.Repo, next.Pr, merged, WakeWatcher.Outcome(merged), wake.ExpiresAtUtc,
            new Dictionary<long, string> { [expired.Order] = Assert.IsType<string>(evidence) });
        Assert.Equal("cancelled", after.WakeStatus(wake.Id, Sessions).State);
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
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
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
        engine = new CoordinationEngine(state, Now.AddMinutes(10));
        Read(later with { Checks = "green" });
        Read(Green with { State = "merged" });
        var next = Assert.Single(engine.WakesToDeliver(PcHost, due.Order).Items);
        Assert.Equal(due.DueAtUtc, next.DueAtUtc);
        heads.Add(next.Order, later.HeadSha!);
        engine.RecordWakeDelivery(next.Id, new("claim", "sending"), PcHost);
        Read(later with { State = "merged" });
        Assert.Equal("delivered", engine.RecordWakeDelivery(next.Id, new("claim", "submitted", "codex-turn-1"), PcHost).State);
    }
}
