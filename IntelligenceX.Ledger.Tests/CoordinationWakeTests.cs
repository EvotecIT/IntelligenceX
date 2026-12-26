using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed partial class CoordinationWakeTests {
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly CoordinationPrincipal Sessions = new("pc-sessions", "client", "unused", ["sample", "evotecit/sample"], "pc");
    private static readonly CoordinationPrincipal PcHost = new("pc-host", "host", "unused", ["sample", "evotecit/sample"], "pc");
    private static readonly CoordinationPrincipal MacHost = new("mac-host", "host", "unused", ["sample"], "mac");

    private static CoordinationState CreateState() => new() { Policy = new(1, [
        new("pc", 1, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["codex"]) ]) };

    private static CoordinationWakeRequest Ci(string id = "wake-1", int pr = 7) =>
        new(id, "CI finished: merge if green, otherwise fix it.", "codex", "Thread-A", Repo: "EvotecIT/Sample", Pr: pr);

    [Fact]
    public void ArchiveGuardIncludesOnlyUnsettledInputForTheHostsExactCodexChat() {
        var thread = Guid.NewGuid();
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci() with { SessionId = thread.ToString("D") }, Sessions);
        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
        Assert.False(CoordinationEngine.CodexArchiveGuardFor(state, MacHost, thread).Pending);
        Assert.False(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, Guid.NewGuid()).Pending);
        Assert.Throws<CoordinationConflictException>(() => CoordinationEngine.CodexArchiveGuardFor(state, Sessions, thread));

        engine.CancelWake("wake-1", Sessions);
        Assert.False(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
    }

    // Protects #1586: a helper that registered a CI wake before reporting must not be archived by its retirement, or the
    // follow-up never runs. Retirement waits on the archive guard and resumes once the wake has been delivered or closed.
    [Fact]
    public void RetirementWaitsForTheHelpersOwnWakeBeforeArchivingIt() {
        var helper = Guid.NewGuid();
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci() with { SessionId = helper.ToString("D") }, Sessions);
        bool Pending() => CoordinationEngine.CodexArchiveGuardFor(state, PcHost, helper).Pending;

        Assert.Equal("waiting", AgentService.HelperInputStep(Pending(), waitingOn: null));
        Assert.Equal("waiting", AgentService.HelperInputStep(Pending(), "archive-checkpoint-changed"));
        Assert.Equal("hold", AgentService.HelperInputStep(Pending(), AgentService.HelperInputPending));

        engine.CancelWake("wake-1", Sessions);
        Assert.Equal("resume", AgentService.HelperInputStep(Pending(), AgentService.HelperInputPending));
        Assert.Null(AgentService.HelperInputStep(Pending(), waitingOn: null));
    }

    // A wake that ran a turn in the finished helper's chat moves its archive checkpoint to that turn; a turn the Ledger
    // didn't start (someone reopened the chat) still holds the archive.
    [Fact]
    public async Task RetirementArchivesAfterATurnItsOwnWakeStartedButNotAfterAnotherTurn() {
        var helper = Guid.NewGuid();
        var turn = Guid.NewGuid().ToString("D");
        var state = CreateState();
        new CoordinationEngine(state, Now).Wake(Ci() with { SessionId = helper.ToString("D") }, Sessions);
        state.Wakes["wake-1"] = state.Wakes["wake-1"] with { State = "delivered", ClosedAtUtc = Now,
            Delivery = new("wake-attempt", "observed", PcHost.Id, "codex-turn-" + turn, Now) };
        state.Wakes["other-host"] = state.Wakes["wake-1"] with { Id = "other-host",
            Delivery = new("other", "observed", MacHost.Id, "codex-turn-" + Guid.NewGuid().ToString("D"), Now) };

        var guard = CoordinationEngine.CodexArchiveGuardFor(state, PcHost, helper);
        Assert.False(guard.Pending);
        Assert.Equal([turn], guard.LedgerTurns);
        static Task<string?> Later(string checkpoint, string latest, string[] ledgerTurns) => CodexRunner.LaterArchiveTurnAsync(
            (_, _, _, _) => Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(new {
                data = new[] { latest, checkpoint }.Distinct().Select(id => new { id, status = "completed", itemsView = "summary", items = new[] { new { type = "userMessage" } } })
            })), "thread", checkpoint, ledgerTurns, CancellationToken.None);
        Assert.Equal(turn, await Later("result-turn", turn, guard.LedgerTurns));
        Assert.Null(await Later(turn, turn, guard.LedgerTurns));
        Assert.Null(await Later("result-turn", Guid.NewGuid().ToString("D"), guard.LedgerTurns));
        Assert.Equal(turn, CodexArchiveGuard.DeliveredTurn("codex-app-" + turn));
        // A delivery through the machine's local store counts the same once both stores' guards are combined.
        var local = Guid.NewGuid().ToString("D");
        Assert.Equal(local, await Later(turn, local,
            AgentService.Combine(guard, new(false) { LedgerTurns = [local] }).LedgerTurns));
        Assert.Null(CodexArchiveGuard.DeliveredTurn("codex-delivery-unresolved"));
    }

    // A Ledger that predates delivered turns answers with pending alone; the agent combines that guard with its other
    // store's during a helper's retirement.
    [Fact]
    public void AGuardFromALedgerWithoutDeliveredTurnsReadsAsNoTurns() {
        var old = System.Text.Json.JsonSerializer.Deserialize("""{"pending":false}""", LedgerReadJson.Default.CodexArchiveGuard)!;

        Assert.Empty(old.LedgerTurns);
        var turn = Guid.NewGuid().ToString("D");
        Assert.Equal([turn], AgentService.Combine(old, new(false) { LedgerTurns = [turn] }).LedgerTurns);
    }

    [Fact]
    public void ArchiveGuardHoldsAnAdmittedWorkerBeforeTheNativeBindingExists() {
        var thread = Guid.NewGuid();
        var state = CreateState();
        var checkpoint = new WorkCheckpoint("sample", "master", new string('a', 40), null, "checkpoint", "next");
        var request = new CoordinationRequest("review-1", "goal-1", "review", "windows-shell", "pc", "worker",
            new(AgentSlots: 1), checkpoint, [], 1, "authorization", RequiredProvider: "codex", ReuseSession: true);
        state.Workers["worker"] = new("worker", "pc", "codex", true, null, Now, SessionId: thread.ToString("D"));
        state.Work[request.Id] = new(request, Sessions.Id, 1, "admitted", Now, Machine: "pc", Assignee: "worker", Provider: "codex");

        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
        Assert.False(CoordinationEngine.CodexArchiveGuardFor(state, MacHost, thread).Pending);
        state.Work[request.Id] = state.Work[request.Id] with { State = "cancelled" };
        Assert.False(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
    }

    [Fact]
    public async Task ArchiveGuardReadsThePersistedPrWatchProjection() {
        var directory = LedgerTestPaths.NewDirectory("archive-guard");
        try {
            using var store = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), CreateState().Policy);
            await store.InitializeAsync();
            var thread = Guid.NewGuid();
            var request = new CoordinationPrWatchRequest("watch-1", "sample", "EvotecIT/Sample", 7, "codex", thread.ToString("D"));
            await store.PrWatchAsync(engine => engine.WatchPullRequest(request, Sessions), Now, CancellationToken.None);
            Assert.True((await store.CodexArchiveGuardAsync(PcHost, thread, CancellationToken.None)).Pending);
            Assert.False((await store.CodexArchiveGuardAsync(MacHost, thread, CancellationToken.None)).Pending);
            await store.PrWatchAsync(engine => engine.PullRequestWatchStatus(request.Id, Sessions, cancel: true), Now, CancellationToken.None);
            Assert.False((await store.CodexArchiveGuardAsync(PcHost, thread, CancellationToken.None)).Pending);
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("queued", false, true)]
    [InlineData("queued", true, true)]
    [InlineData("queued", false, false)]
    [InlineData("uncertain", false, false)]
    public async Task TheOwningHostCanConfirmQueuePickupAfterRestartWithoutReopeningTheSend(string initialStage, bool receiptLate, bool hasHostTimestamp) {
        var directory = LedgerTestPaths.NewDirectory("codex-queue-pickup");
        var path = Path.Combine(directory, "coordination.sqlite");
        const string id = "wake-1";
        const string attempt = "attempt-1";
        var agentSendTime = hasHostTimestamp ? Now.AddSeconds(-3) : (DateTimeOffset?)null;
        var queueReceipt = new CoordinationWakeDeliveryCommand(attempt, initialStage, "codex-queued-not-resumed") {
            QueueSendStartedAtUtc = agentSendTime
        };
        var pickup = new CoordinationWakeDeliveryCommand(attempt, "observed", "codex-turn-pickup-1");
        try {
            using (var store = new CoordinationStore(path, CreateState().Policy, [Sessions, PcHost, MacHost])) {
                await store.InitializeAsync();
                await store.ExecuteAsync((engine, _) => {
                    engine.Wake(Ci(), Sessions);
                    engine.ChecksFinished("EvotecIT/Sample", 7, "Passed", Now);
                    return engine.RecordWakeDelivery(id, new(attempt, "sending"), PcHost);
                }, Now);
                if (!receiptLate)
                    await store.ExecuteAsync((engine, _) => engine.RecordWakeDelivery(id, queueReceipt, PcHost), Now);
            }
            using var reopened = new CoordinationStore(path, CreateState().Policy, [Sessions, PcHost, MacHost]);
            await reopened.InitializeAsync();
            var readAt = Now.AddMinutes(CreateState().Policy.Ask.DeliveryUnconfirmedMinutes + 1);
            if (receiptLate)
                await reopened.ExecuteAsync((engine, _) => {
                    engine.ApplyWakes();
                    Assert.Equal("uncertain", engine.WakeStatus(id, Sessions).State);
                    return engine.RecordWakeDelivery(id, queueReceipt, PcHost);
                }, readAt);
            await reopened.ExecuteAsync((engine, state) => {
                var pending = Assert.Single(CoordinationEngine.WakesAwaitingCodexPickup(state, PcHost, 0).Items);
                Assert.Equal("queued", pending.State);
                Assert.Equal("queued", pending.Delivery!.Stage);
                Assert.Equal(agentSendTime, pending.Delivery.AtUtc);
                Assert.Equal("queued", engine.WakeStatus(id, Sessions).State);
                Assert.Equal("uncertain", state.Wakes[id].State);
                Assert.Equal("uncertain", state.Wakes[id].Delivery!.Stage);
                Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
                Assert.Empty(CoordinationEngine.WakesAwaitingCodexPickup(state, MacHost, 0).Items);
                Assert.Throws<CoordinationConflictException>(() =>
                    engine.RecordWakeDelivery(id, new("second-send", "sending"), PcHost));
                Assert.Throws<CoordinationConflictException>(() =>
                    engine.RecordWakeDelivery(id, pickup with { AttemptId = "wrong-attempt" }, PcHost));
                Assert.Throws<CoordinationConflictException>(() => engine.RecordWakeDelivery(id, pickup, MacHost));
                return 0;
            }, readAt);
            await reopened.ExecuteAsync((engine, state) => {
                var delivered = engine.RecordWakeDelivery(id, pickup, PcHost);
                Assert.Equal("delivered", delivered.State);
                Assert.Equal(pickup.EvidenceRef, delivered.Delivery!.EvidenceRef);
                Assert.Equal(delivered, engine.RecordWakeDelivery(id, pickup, PcHost));
                Assert.Empty(CoordinationEngine.WakesAwaitingCodexPickup(state, PcHost, 0).Items);
                Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
                return 0;
            }, readAt.AddMinutes(1));
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void AdditionalWakesForTheSameCodexChatStayDueUntilPickup() {
        var engine = new CoordinationEngine(CreateState(), Now);
        engine.Wake(Ci(), Sessions);
        engine.Wake(Ci("wake-2", pr: 8), Sessions);
        engine.Wake(Ci("wake-3", pr: 9), Sessions);
        engine.Wake(Ci("another-chat", pr: 7) with { SessionId = "Thread-B" }, Sessions);
        foreach (var pr in new[] { 7, 8, 9 })
            engine.ChecksFinished("EvotecIT/Sample", pr, "Passed", Now);

        Assert.Equal(4, engine.WakesToDeliver(PcHost, 0).Items.Length);
        engine.RecordWakeDelivery("wake-1", new("first-attempt", "sending"), PcHost);
        Assert.Equal("another-chat", Assert.Single(engine.WakesToDeliver(PcHost, 0).Items).Id);
        Assert.Equal("codex-wake-awaiting-pickup", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordWakeDelivery("wake-2", new("second-attempt", "sending"), PcHost)).Message);

        engine.RecordWakeDelivery("wake-1", new("first-attempt", "queued", "codex-queued-for-holder"), PcHost);
        Assert.Equal("another-chat", Assert.Single(engine.WakesToDeliver(PcHost, 0).Items).Id);
        Assert.Equal("queued", engine.WakeStatus("wake-1", Sessions).State);
        Assert.Equal("due", engine.WakeStatus("wake-2", Sessions).State);
        Assert.Equal("due", engine.WakeStatus("wake-3", Sessions).State);

        engine.RecordWakeDelivery("wake-1", new("first-attempt", "observed", "codex-turn-pickup"), PcHost);
        Assert.Equal(new[] { "another-chat", "wake-2", "wake-3" }, engine.WakesToDeliver(PcHost, 0).Items.Select(w => w.Id));
        engine.RecordWakeDelivery("wake-2", new("second-attempt", "sending"), PcHost);
        Assert.Equal("another-chat", Assert.Single(engine.WakesToDeliver(PcHost, 0).Items).Id);
    }

    [Theory]
    [InlineData(null, "queued")]
    [InlineData(null, "not-submitted")]
    [InlineData(null, "submitted")]
    [InlineData("delivery-interrupted", "observed")]
    [InlineData("codex-delivery-unresolved", "observed")]
    [InlineData("delivery-interrupted", "not-submitted")]
    [InlineData("codex-delivery-unresolved", "not-submitted")]
    public void AYoungerWakeWaitsUntilTheUnconfirmedAttemptIsResolved(string? hostEvidence, string stage) {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci(), Sessions);
        engine.Wake(Ci("wake-2", pr: 8), Sessions);
        engine.ChecksFinished("EvotecIT/Sample", 7, "Passed", Now);
        engine.ChecksFinished("EvotecIT/Sample", 8, "Passed", Now);
        engine.RecordWakeDelivery("wake-1", new("first", "sending"), PcHost);

        var later = new CoordinationEngine(state, Now.AddMinutes(state.Policy.Ask.DeliveryUnconfirmedMinutes + 1));
        if (hostEvidence is null) later.ApplyWakes();
        else engine.RecordWakeDelivery("wake-1", new("first", "uncertain", hostEvidence), PcHost);
        var pending = later.WakeStatus("wake-1", Sessions);
        Assert.Equal("uncertain", pending.State);
        Assert.Equal(Now, pending.Delivery!.AtUtc);
        Assert.Equal("wake-1", Assert.Single(CoordinationEngine.WakesAwaitingCodexPickup(state, PcHost, 0).Items).Id);
        Assert.Empty(later.WakesToDeliver(PcHost, 0).Items);
        Assert.Equal("codex-wake-awaiting-pickup", Assert.Throws<CoordinationConflictException>(() =>
            later.RecordWakeDelivery("wake-2", new("second", "sending"), PcHost)).Message);

        if (stage is "submitted" or "observed") {
            var started = later.RecordWakeDelivery("wake-1", new("first", stage, "codex-turn-pickup"), PcHost);
            Assert.Equal("delivered", started.State);
            Assert.Equal("wake-2", Assert.Single(later.WakesToDeliver(PcHost, 0).Items).Id);
        } else if (stage == "queued") {
            later.RecordWakeDelivery("wake-1", new("first", stage, "codex-queued-for-holder"), PcHost);
            Assert.Empty(later.WakesToDeliver(PcHost, 0).Items);
            later.RecordWakeDelivery("wake-1", new("first", "observed", "codex-turn-pickup"), PcHost);
            Assert.Equal("wake-2", Assert.Single(later.WakesToDeliver(PcHost, 0).Items).Id);
        } else {
            var unsent = later.RecordWakeDelivery("wake-1", new("first", "not-submitted", "delivery-not-begun"), PcHost);
            Assert.Equal("due", unsent.State);
            Assert.Contains(later.WakesToDeliver(PcHost, 0).Items, wake => wake.Id == "wake-2");
        }
    }

    [Fact]
    public void ABackgroundConnectionHoldRemainsVisibleAndAllowsOnlyAnUnsentWakeToRetry() {
        var engine = new CoordinationEngine(CreateState(), Now);
        engine.Wake(Ci(), Sessions);
        engine.ChecksFinished("EvotecIT/Sample", 7, "Passed", Now);
        engine.RecordWakeDelivery("wake-1", new("first", "sending"), PcHost);
        var unsent = new CoordinationWakeDeliveryCommand("first", "not-submitted", "codex-background-connection-unavailable");
        engine.RecordWakeDelivery("wake-1", unsent, PcHost);
        Assert.Equal("held", engine.WakeStatus("wake-1", Sessions).Delivery!.Stage);
        Assert.Equal(unsent.EvidenceRef, engine.WakeStatus("wake-1", Sessions).Delivery!.EvidenceRef);
        Assert.Equal("wake-1", Assert.Single(engine.WakesToDeliver(PcHost, 0).Items).Id);
        Assert.Equal("held", engine.RecordWakeDelivery("wake-1", unsent, PcHost).Delivery!.Stage);

        engine.RecordWakeDelivery("wake-1", new("second", "sending"), PcHost);
        engine.RecordWakeDelivery("wake-1", new("second", "queued", "codex-queued-for-holder"), PcHost);
        Assert.Equal("queued", engine.WakeStatus("wake-1", Sessions).State);
        Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
    }

    [Fact]
    public async Task ArchivingByOrdinaryCommandKeepsTheTerminalReviewReceipt() {
        var directory = LedgerTestPaths.NewDirectory("pr-review-archive");
        var path = Path.Combine(directory, "coordination.sqlite");
        var old = Now.AddYears(-1);
        var observed = ReadyPull() with { CheckedAtUtc = old, HeadBranch = "feature/sample", HeadRepository = "EvotecIT/Sample" };
        try {
            using var store = new CoordinationStore(path, CreateState().Policy, [Sessions]);
            await store.InitializeAsync();
            await store.PrWatchAsync(engine => engine.WatchPullRequest(new("archival-watch", "sample", observed.Repo, observed.Pr,
                "codex", "Thread-A", Action: "review"), Sessions), old, default);
            await store.PrWatchAsync(engine => engine.ObservePullRequest(observed, old), old, default);
            var archivedId = await store.ExecuteAsync((engine, state) => {
                var work = Assert.Single(state.Work).Value;
                state.Work[work.Request.Id] = work with { State = "succeeded", ResultRef = "published-result",
                    Stages = new() { ["accepted"] = old } };
                engine.Schedule();
                return Assert.Single(engine.Archived).RequestId;
            }, Now);

            var receipt = await store.PrWatchAsync(engine => engine.PullRequestReviewStatus("sample", observed.Repo, observed.Pr,
                observed.HeadSha!, observed.BaseSha!, Sessions), Now, default);
            Assert.Equal((archivedId, "succeeded", "published-result"), (receipt?.RequestId, receipt?.State, receipt?.ResultRef));
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void TimedWakeWithPrNoticePrefixDoesNotExpireAsAServiceNotice() {
        var state = CreateState();
        new CoordinationEngine(state, Now).Wake(new("pr-note-reminder", "A timed reminder.", "codex", "Thread-A", AfterMinutes: 1), Sessions);
        var due = new CoordinationEngine(state, Now.AddMinutes(1));
        due.ApplyWakes();
        var later = new CoordinationEngine(state, Now.AddMinutes(2));
        later.ApplyWakes();
        Assert.Equal("pr-note-reminder", Assert.Single(later.WakesToDeliver(PcHost, 0).Items).Id);
    }

    [Fact]
    public void AWatchOfAnUnreadableRepositorySaysSoOnceAndStays() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.WatchPullRequest(new("watch", "sample", "EvotecIT/Sample", 7, "codex", "Thread-A"), Sessions);
        Assert.Equal(1, engine.PullRequestNotReadable("evotecit/sample", 7, "Can't read it."));
        Assert.Equal(0, engine.PullRequestNotReadable("evotecit/sample", 7, "Can't read it."));
        Assert.Equal("Can't read it.", Assert.Single(engine.WakesToDeliver(PcHost, 0).Items).Outcome);
        Assert.Equal("watching", engine.PullRequestWatchStatus("watch", Sessions).State);
        engine.PullRequestWatchStatus("watch", Sessions, cancel: true);
        Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
    }

    [Fact]
    public void QuietMonitorBatchesInitialFailuresAndFeedbackAndSuppressesRoutineTransitions() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        foreach (var action in new[] { "attention", "observe" })
            engine.WatchPullRequest(new(action, "sample", "EvotecIT/Sample", 7, "codex", "Thread-A", Action: action), Sessions);
        var read = new PullRequestReadiness {
            Repo = "EvotecIT/Sample", Pr = 7, State = "open", Checks = "failing", FailingChecks = ["linux"],
            RecheckedAfterObservedHead = true, HeadSha = new('a', 40), BaseSha = new('b', 40), CheckedAtUtc = Now,
            UnresolvedThreads = 1, UnresolvedThreadIds = ["first"]
        };
        Assert.Equal(1, engine.ObservePullRequest(read, Now));
        var notice = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        Assert.Contains("checks-failing", notice.Outcome);
        Assert.Contains("review-thread", notice.Outcome);
        Assert.Equal("agent-required", engine.PullRequestWatchStatus("observe", Sessions).Decision!.State);
        Assert.Equal(0, engine.ObservePullRequest(read with { CheckedAtUtc = Now.AddMinutes(1) }, Now));
        Assert.Empty(state.PrWatches["attention"].Pending!);
        var added = read with { CheckedAtUtc = Now.AddSeconds(70), UnresolvedThreads = 2,
            UnresolvedThreadIds = ["first", "transient"] };
        engine.ObservePullRequest(added, Now);
        Assert.Single(state.PrWatches["attention"].Pending!);
        engine.ObservePullRequest(read with { CheckedAtUtc = Now.AddSeconds(80) }, Now);
        Assert.Empty(state.PrWatches["attention"].Pending!);
        var ready = read with { Checks = "green", FailingChecks = [], UnresolvedThreads = 0, UnresolvedThreadIds = [],
            Mergeable = "mergeable", Verdict = "ready", CheckedAtUtc = Now.AddMinutes(2) };
        Assert.Equal(0, engine.ObservePullRequest(ready, Now));
        Assert.Equal("ready", engine.PullRequestWatchStatus("observe", Sessions).Decision!.State);
        Assert.Equal(0, engine.ObservePullRequest(ready with { State = "merged", CheckedAtUtc = Now.AddMinutes(3) }, Now));
        Assert.Equal(0, engine.PullRequestWatchStatus("observe", Sessions).Decision!.Notifications);
        Assert.Equal(2, engine.PullRequestWatchStatus("observe", Sessions).Decision!.ActionableBatches);
        Assert.Equal(1, engine.PullRequestWatchStatus("attention", Sessions).Decision!.Notifications);
        Assert.Empty(state.Work);
    }

    [Fact]
    public async Task PullRequestWatchPersistsTransitionsAndDetectsNewThreadWithUnchangedCount() {
        var directory = LedgerTestPaths.NewDirectory("pr-watch-restart");
        var path = Path.Combine(directory, "coordination.sqlite");
        var policy = CreateState().Policy;
        var before = new PullRequestReadiness {
            Repo = "EvotecIT/Sample", Pr = 7, State = "open", Checks = "green", CheckCount = 4,
            Mergeable = "mergeable", Verdict = "blocked", RecheckedAfterObservedHead = true,
            CheckedAtUtc = Now.AddMinutes(1), HeadSha = new('a', 40), BaseSha = new('b', 40),
            UnresolvedThreads = 1, UnresolvedThreadIds = ["first-thread"]
        };
        try {
            using (var store = new CoordinationStore(path, policy)) {
                await store.InitializeAsync();
                await store.PrWatchAsync(engine => engine.WatchPullRequest(new("sample-watch", "sample",
                    "EvotecIT/Sample", 7, "codex", "Thread-A"), Sessions), Now, default);
                await store.PrWatchAsync(engine => engine.WatchPullRequest(new("pilot", "sample",
                    "EvotecIT/Sample", 7, "codex", "Thread-A", Action: "observe"), Sessions), Now, default);
                Assert.Equal(0, await store.PrWatchAsync(engine => engine.ObservePullRequest(before, Now), Now.AddMinutes(1), default));
            }

            using var recovered = new CoordinationStore(path, policy);
            await recovered.InitializeAsync();
            var at = Now.AddMinutes(2);
            var changed = before with { BaseSha = new('c', 40), CheckedAtUtc = at, UnresolvedThreadIds = ["replacement-thread"] };
            var mixed = changed with { Reasons = ["base-changed-during-read"] };
            Assert.Equal(0, await recovered.PrWatchAsync(engine => engine.ObservePullRequest(mixed, at), at, default));
            Assert.Equal(1, await recovered.PrWatchAsync(engine => engine.ObservePullRequest(changed, at), at, default));
            Assert.Equal(0, await recovered.PrWatchAsync(engine => engine.ObservePullRequest(changed, at), at, default));
            var pilot = await recovered.PrWatchAsync(engine => engine.PullRequestWatchStatus("pilot", Sessions), at, default);
            Assert.Equal(2, pilot.Decision!.ActionableBatches);
            Assert.Equal(2, pilot.Decision.Observations);
            Assert.Null(pilot.NotificationId);
            var display = await recovered.PrWatchAsync(engine => engine.PullRequestWatchStatus("sample-watch", Sessions), at, default);
            var notice = Assert.Single(await recovered.ExecuteAsync((engine, _) => engine.WakesToDeliver(PcHost, 0).Items, at));
            Assert.Equal(display.NotificationId, notice.Id);
            Assert.Equal(new string('c', 40), display.BaseCommit);
            Assert.Contains("review-thread", notice.Outcome);
            Assert.Contains("base-changed", notice.Outcome);
            Assert.Equal("thread-a", notice.SessionId);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void ReviewWatchesShareOneReadOnlyRequestPerExactHeadAndBase() {
        var state = CreateState();
        var reader = Sessions with { Id = "second-client", Projects = ["EvotecIT/Sample"] };
        var mappedReader = reader with {
            RepositoryAliases = new Dictionary<string, string>(StringComparer.Ordinal) { ["evotecit/sample"] = "sample" }
        };
        var op = Sessions with { Id = "operator", Role = "operator" };
        var engine = new CoordinationEngine(state, Now, [Sessions, reader, op]);
        var watch = new CoordinationPrWatchRequest("review-one", "sample", "EvotecIT/Sample", 7, "codex", "Thread-A", Action: "review");
        engine.WatchPullRequest(watch, mappedReader);
        engine.WatchPullRequest(watch with { Id = "review-two", SessionId = "Thread-B" }, Sessions);
        var observed = ReadyPull() with { HeadBranch = "feature/sample", HeadRepository = "EvotecIT/Sample", CheckCount = 1 };
        engine.WatchPullRequest(watch with { Id = "merge-awaiting-review", Action = "merge",
            Project = "evotecit/sample", ExpectedHead = observed.HeadSha }, op);

        engine.ObservePullRequest(observed, Now);

        var notices = engine.WakesToDeliver(PcHost, 0).Items;
        Assert.NotEmpty(notices);
        Assert.All(notices, wake => Assert.Contains("ready", wake.Outcome));
        var work = Assert.Single(state.Work).Value;
        Assert.True(work.Request.ReadOnly);
        Assert.Equal("review", work.Request.Helper?.Output);
        Assert.Equal(observed.HeadSha, work.Request.Checkpoint.Commit);
        Assert.Contains(observed.BaseSha!, work.Request.TaskBrief!);
        Assert.Equal(work.Request.Id, engine.PullRequestWatchStatus("review-one", mappedReader).Review?.RequestId);
        Assert.Equal(work.Request.Id, engine.PullRequestWatchStatus("review-two", Sessions).Review?.RequestId);
        var receipt = engine.PullRequestReviewStatus("sample", "EvotecIT/Sample", 7, observed.HeadSha!, observed.BaseSha!, mappedReader);
        Assert.Equal(work.Request.Id, receipt?.RequestId);
        var unrelatedProject = reader with { Projects = ["other-project"] };
        Assert.Null(engine.PullRequestReviewStatus("other-project", "EvotecIT/Sample", 7,
            observed.HeadSha!, observed.BaseSha!, unrelatedProject));
        Assert.Equal(work.Request.Id, engine.ReviewForMerge(observed)?.RequestId);
        Assert.Null(engine.PullRequestReviewStatus("sample", "EvotecIT/Sample", 7, observed.HeadSha!, new('c', 40), mappedReader));
        Assert.Null(engine.ClaimPullRequestMerge(observed, Now));
        Assert.Null(engine.ClaimPullRequestMerge(observed with { BaseSha = new('c', 40) }, Now));
    }

    [Fact]
    public void PullRequestWatchRetainsATransientThreadWhileAPriorWakeIsPending() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.WatchPullRequest(new("watch-backlog", "sample", "EvotecIT/Sample", 7, "codex", "Thread-A"), Sessions);
        var ready = ReadyPull();
        Assert.Equal(1, engine.ObservePullRequest(ready, Now));
        var first = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        var at = Now.AddMinutes(1);
        engine = new(state, at);
        Assert.Equal(0, engine.ObservePullRequest(ready with { CheckedAtUtc = at, Verdict = "blocked",
            UnresolvedThreads = 1, UnresolvedThreadIds = ["transient"] }, at));
        at = at.AddMinutes(1);
        engine = new(state, at);
        Assert.Equal(0, engine.ObservePullRequest(ready with { CheckedAtUtc = at }, at));
        engine.RecordWakeDelivery(first.Id, new("first", "sending"), PcHost);
        engine.RecordWakeDelivery(first.Id, new("first", "submitted", "native-turn"), PcHost);

        engine.WatchedPullRequestTransitions();

        var queued = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        Assert.Contains("review-thread", queued.Outcome);
    }

    [Theory]
    [InlineData("uncertain")]
    [InlineData("base-changed")]
    [InlineData("rejected")]
    public void AutomatedMergeClaimsOnlyTheOperatorPinnedFreshHeadAndDoesNotReplayTheAttempt(string outcome) {
        var state = CreateState();
        var op = Sessions with { Id = "operator", Role = "operator" };
        var engine = new CoordinationEngine(state, Now, [op]);
        var request = new CoordinationPrWatchRequest("merge-one", "sample", "EvotecIT/Sample", 7, "codex", "Thread-A",
            Action: "merge", ExpectedHead: new('a', 40));
        engine.WatchPullRequest(request, op);

        var current = ReadyPull();
        Assert.Null(engine.ClaimPullRequestMerge(current with { CheckCount = 0 }, Now));
        Assert.Null(engine.ClaimPullRequestMerge(current with { HeadSha = new('c', 40) }, Now));
        Assert.Null(engine.ClaimPullRequestMerge(current with { ChecksHeadSha = new('c', 40) }, Now));
        Assert.Null(engine.ClaimPullRequestMerge(current with { CheckedAtUtc = Now.AddSeconds(-30) }, Now));
        Assert.Null(engine.ClaimPullRequestMerge(current with { UnresolvedThreads = 1 }, Now));
        var merge = Assert.IsType<PrWatchMergeCommand>(engine.ClaimPullRequestMerge(current, Now));
        Assert.Equal(request.ExpectedHead, merge.HeadCommit);
        Assert.Equal(current.BaseSha, merge.BaseCommit);
        Assert.False(engine.FinishPullRequestMerge(merge with { BaseCommit = new('c', 40) }, "merged", new('d', 40)));
        Assert.True(engine.FinishPullRequestMerge(merge, outcome, null));
        engine.ObservePullRequest(current, Now);
        Assert.False(engine.HasMergeWatch(current.Repo, current.Pr));
        Assert.Null(engine.ClaimPullRequestMerge(current, Now));
        Assert.Equal(outcome, engine.PullRequestWatchStatus(request.Id, op).Merge?.State);
    }

    [Fact]
    public async Task UnsentMergeRetriesOnlyTheSameApprovedCandidateAfterRestart() {
        var directory = LedgerTestPaths.NewDirectory("merge-preflight-restart");
        var path = Path.Combine(directory, "coordination.sqlite");
        var policy = CreateState().Policy;
        var op = Sessions with { Id = "operator", Role = "operator" };
        var current = ReadyPull() with { HeadBranch = "feature/sample", HeadRepository = "EvotecIT/Sample" };
        var review = new CoordinationPrWatchRequest("review-retry", "sample", current.Repo, current.Pr, "codex", "Thread-A", Action: "review");
        var merge = review with { Id = "merge-retry", Action = "merge", ExpectedHead = current.HeadSha };
        const string approval = "approved-review";
        try {
            string reviewRequestId;
            using (var before = new CoordinationStore(path, policy, [Sessions, op])) {
                await before.InitializeAsync();
                reviewRequestId = await before.PrWatchAsync(engine => {
                    engine.WatchPullRequest(review, Sessions);
                    engine.WatchPullRequest(merge, op);
                    engine.ObservePullRequest(current, Now);
                    return Assert.IsType<PrWatchReview>(engine.PullRequestWatchStatus(review.Id, Sessions).Review).RequestId;
                }, Now, default);
                await before.ExecuteAsync((_, state) => state.Work[reviewRequestId] = state.Work[reviewRequestId] with {
                    State = "succeeded", ResultRef = approval
                }, Now);
                await before.PrWatchAsync(engine => {
                    var claim = Assert.IsType<PrWatchMergeCommand>(engine.ClaimPullRequestMerge(current, Now, approval));
                    Assert.True(engine.FinishPullRequestMerge(claim, "preflight-unavailable", null));
                    return true;
                }, Now, default);
            }

            using var recovered = new CoordinationStore(path, policy, [Sessions, op]);
            await recovered.InitializeAsync();
            var at = Now.AddMinutes(1);
            var fresh = current with { CheckedAtUtc = at };
            await recovered.PrWatchAsync(engine => {
                Assert.Equal("preflight-unavailable", engine.PullRequestWatchStatus(merge.Id, op).Merge?.State);
                Assert.True(engine.HasMergeWatch(fresh.Repo, fresh.Pr));
                Assert.Null(engine.ClaimPullRequestMerge(fresh with { HeadSha = new('d', 40) }, at, approval));
                Assert.Null(engine.ClaimPullRequestMerge(fresh with { BaseSha = new('c', 40) }, at, approval));
                Assert.Null(engine.ClaimPullRequestMerge(fresh, at));
                return true;
            }, at, default);
            await recovered.ExecuteAsync((_, state) => state.Work[reviewRequestId] = state.Work[reviewRequestId] with {
                ResultRef = "replacement-review"
            }, at);
            Assert.Null(await recovered.PrWatchAsync(engine => engine.ClaimPullRequestMerge(fresh, at, "replacement-review"), at, default));
            await recovered.ExecuteAsync((_, state) => state.Work[reviewRequestId] = state.Work[reviewRequestId] with { ResultRef = approval }, at);
            await recovered.PrWatchAsync(engine => {
                var retry = Assert.IsType<PrWatchMergeCommand>(engine.ClaimPullRequestMerge(fresh, at, approval));
                Assert.Equal((fresh.HeadSha, fresh.BaseSha), (retry.HeadCommit, retry.BaseCommit));
                Assert.True(engine.FinishPullRequestMerge(retry, "preflight-unavailable", null));
                engine.ObservePullRequest(fresh with { BaseSha = new('c', 40) }, at);
                Assert.Equal("base-changed", engine.PullRequestWatchStatus(merge.Id, op).Merge?.State);
                Assert.Null(engine.ClaimPullRequestMerge(fresh, at, approval));
                return true;
            }, at, default);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    private static PullRequestReadiness ReadyPull() => new() {
        Repo = "EvotecIT/Sample", Pr = 7, State = "open", Checks = "green", CheckCount = 5,
        Mergeable = "mergeable", MergeState = "clean", Verdict = "ready", RecheckedAfterObservedHead = true,
        CheckedAtUtc = Now, HeadSha = new('a', 40), BaseSha = new('b', 40)
    };

    [Fact]
    public async Task TimedAndCiWakesSurviveReopeningTheStoreAndKeepTheirReceipts() {
        var directory = LedgerTestPaths.NewDirectory("wake-restart");
        var path = Path.Combine(directory, "coordination.sqlite");
        var policy = CreateState().Policy;
        try {
            using (var before = new CoordinationStore(path, policy)) {
                await before.InitializeAsync();
                await before.ExecuteAsync((engine, _) => engine.Wake(
                    new("timer", "Check progress.", "codex", "Thread-A", AfterMinutes: 2), Sessions), Now);
                await before.ExecuteAsync((engine, _) => engine.Wake(Ci(), Sessions), Now);
            }
            var recoveredAt = Now.AddMinutes(3);
            using (var recovered = new CoordinationStore(path, policy)) {
                await recovered.InitializeAsync();
                var due = await recovered.ExecuteAsync((engine, _) => {
                    engine.ApplyWakes();
                    Assert.Equal([("evotecit/sample", 7)], engine.WatchedPullRequests());
                    engine.ChecksFinished("EvotecIT/Sample", 7, "Passed.", recoveredAt);
                    return engine.WakesToDeliver(PcHost, 0).Items;
                }, recoveredAt);
                Assert.Equal(["timer", "wake-1"], due.Select(wake => wake.Id));
                await recovered.ExecuteAsync((engine, _) =>
                    engine.RecordWakeDelivery("timer", new("delivery", "sending"), PcHost), recoveredAt);
                await recovered.ExecuteAsync((engine, _) =>
                    engine.RecordWakeDelivery("timer", new("delivery", "submitted", "native-turn"), PcHost), recoveredAt);
            }
            using var checkedAgain = new CoordinationStore(path, policy);
            await checkedAgain.InitializeAsync();
            var remaining = await checkedAgain.ExecuteAsync((engine, _) => engine.WakesToDeliver(PcHost, 0).Items, recoveredAt);
            Assert.Equal("wake-1", Assert.Single(remaining).Id);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void ACiWakeWaitsForTheChecksThenIsDeliveredOnceToItsSession() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var wake = engine.Wake(Ci(), Sessions);
        Assert.Equal(("waiting", "pc", "thread-a"), (wake.State, wake.MachineId, wake.SessionId));
        Assert.Equal([("evotecit/sample", 7)], engine.WatchedPullRequests());
        Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);

        Assert.Equal(1, engine.ChecksFinished("evotecit/sample", 7, "The checks on EvotecIT/Sample#7 passed.", Now));
        var due = Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);
        Assert.Equal("The checks on EvotecIT/Sample#7 passed.", due.Outcome);
        Assert.Empty(engine.WakesToDeliver(MacHost, 0).Items);
        Assert.Equal("wake-delivery-owner-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordWakeDelivery("wake-1", new("attempt-1", "sending"), MacHost)).Message);

        engine.RecordWakeDelivery("wake-1", new("attempt-1", "sending"), PcHost);
        Assert.Empty(engine.WakesToDeliver(PcHost, 0).Items);
        Assert.Equal("delivery-needs-reconciliation", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordWakeDelivery("wake-1", new("attempt-2", "sending"), PcHost)).Message);
        Assert.Equal("delivered", engine.RecordWakeDelivery("wake-1", new("attempt-1", "submitted", "codex-turn-1"), PcHost).State);
        Assert.Equal("wake-delivery-started", Assert.Throws<CoordinationConflictException>(() => engine.CancelWake("wake-1", Sessions)).Message);
        Assert.Empty(engine.WatchedPullRequests());
    }

    [Fact]
    public void ASendNotSubmittedReturnsToTheFeedAndOneLeftSendingBecomesUncertain() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci(), Sessions);
        engine.ChecksFinished("EvotecIT/Sample", 7, "Passed.", Now);
        engine.RecordWakeDelivery("wake-1", new("attempt-1", "sending"), PcHost);
        engine.RecordWakeDelivery("wake-1", new("attempt-1", "not-submitted", "codex-thread-unreachable"), PcHost);
        Assert.Single(engine.WakesToDeliver(PcHost, 0).Items);

        engine.RecordWakeDelivery("wake-1", new("attempt-2", "sending"), PcHost);
        var later = new CoordinationEngine(state, Now.AddMinutes(state.Policy.Ask.DeliveryUnconfirmedMinutes + 1));
        later.ApplyWakes();
        Assert.Equal("uncertain", state.Wakes["wake-1"].State);
        Assert.Empty(later.WakesToDeliver(PcHost, 0).Items);

        var purge = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays + 1));
        purge.ApplyWakes();
        Assert.False(state.Wakes.ContainsKey("wake-1"));
    }

    [Fact]
    public void ATimedWakeFallsDueAndAnUnfinishedCiWakeExpiresWithItsReason() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(new("timer", "Check the reviewer.", "claude", "Session-B", "Session B [abc123]", AfterMinutes: 45), Sessions);
        engine.Wake(Ci(), Sessions);
        Assert.Equal("Session-B", state.Wakes["timer"].SessionId);

        new CoordinationEngine(state, Now.AddMinutes(44)).ApplyWakes();
        Assert.Equal("waiting", state.Wakes["timer"].State);
        var at45 = new CoordinationEngine(state, Now.AddMinutes(45));
        at45.ApplyWakes();
        Assert.Equal(("due", "The 45 minutes you asked to wait have passed."), (state.Wakes["timer"].State, state.Wakes["timer"].Outcome));
        Assert.Equal("waiting", state.Wakes["wake-1"].State);

        engine.Wake(new("long-timer", "Check again in four days.", "codex", "thread-a", AfterMinutes: 4 * 24 * 60), Sessions);
        new CoordinationEngine(state, Now.AddHours(state.Policy.Ask.WakeExpiryHours)).ApplyWakes();
        Assert.Equal("due", state.Wakes["wake-1"].State);
        Assert.Contains("did not finish within 72 hours", state.Wakes["wake-1"].Outcome);
        Assert.Equal("waiting", state.Wakes["long-timer"].State);
    }

    [Fact]
    public void WakesAreValidatedRetriedByIdAndANewerOneForTheSamePullRequestReplacesTheOlder() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Assert.Equal("invalid-wake", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(Ci() with { AfterMinutes = 10 }, Sessions)).Message);
        Assert.Equal("invalid-wake", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(Ci() with { Repo = "not a repo" }, Sessions)).Message);
        Assert.Equal("invalid-wake", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(new("neither", "Nothing to wait for.", "codex", "thread-a"), Sessions)).Message);
        Assert.Equal("wake-role-denied", Assert.Throws<CoordinationConflictException>(() => engine.Wake(Ci(), PcHost)).Message);
        Assert.Equal("invalid-wake", Assert.Throws<CoordinationConflictException>(() => engine.Wake(Ci(".."), Sessions)).Message);

        var first = engine.Wake(Ci(), Sessions);
        Assert.Same(state.Wakes["wake-1"], engine.Wake(Ci(), Sessions));
        Assert.Equal(first, engine.Wake(Ci(), Sessions));
        Assert.Equal("wake-id-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(Ci() with { Prompt = "Something else." }, Sessions)).Message);
        engine.Wake(new("timer", "Later.", "codex", "thread-a", AfterMinutes: 5), Sessions);
        Assert.Equal("wake-id-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(new("timer", "Later.", "codex", "thread-a", AfterMinutes: 60), Sessions)).Message);

        engine.Wake(Ci("wake-2"), Sessions);
        Assert.Equal(("cancelled", "Replaced by wake wake-2."), (state.Wakes["wake-1"].State, state.Wakes["wake-1"].Outcome));
        Assert.Equal("waiting", engine.Wake(Ci("wake-3", pr: 8), Sessions).State);
        Assert.Equal("waiting", state.Wakes["wake-2"].State);
        Assert.Equal("cancelled", engine.CancelWake("wake-3", Sessions).State);
        Assert.Equal("wake-not-found", Assert.Throws<CoordinationConflictException>(() =>
            engine.CancelWake("wake-2", Sessions with { Id = "other-sessions" })).Message);
    }

    [Fact]
    public void AReadMadeBeforeAWakeExistedDoesNotFireItAndDueWakesCountTowardTheLimit() {
        var state = CreateState();
        state.Policy.Ask = state.Policy.Ask with { MaximumWakes = 2 };
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci(), Sessions);
        // A cached read from a minute earlier (perhaps of an older head) leaves the new wake waiting.
        Assert.Equal(0, engine.ChecksFinished("EvotecIT/Sample", 7, "Passed.", Now.AddMinutes(-1)));
        Assert.Equal("waiting", state.Wakes["wake-1"].State);

        engine.ChecksFinished("EvotecIT/Sample", 7, "Passed.", Now);
        engine.Wake(new("timer", "Later.", "codex", "thread-a", AfterMinutes: 5), Sessions);
        Assert.Equal("wake-limit-reached", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(Ci("wake-2", pr: 8), Sessions)).Message);

        // The inbox hook reads only its own session's wakes.
        Assert.Equal("wake-1", Assert.Single(engine.WakesToDeliver(PcHost, 0, "thread-a").Items).Id);

        Assert.Empty(engine.WakesToDeliver(PcHost, 0, "session-b").Items);
    }

    [Fact]
    public void AtTheLimitANewerCiWakeStillReplacesItsSessionsOlderOneButNotAnotherProvidersSession() {
        var state = CreateState();
        state.Policy.Ask = state.Policy.Ask with { MaximumWakes = 1 };
        var engine = new CoordinationEngine(state, Now);
        engine.Wake(Ci(), Sessions);
        Assert.Equal("waiting", engine.Wake(Ci("wake-2"), Sessions).State);
        Assert.Equal("cancelled", state.Wakes["wake-1"].State);
        // A Claude session that shares the Codex thread's id is a different session: nothing to replace, and a limit of its own.
        engine.Wake(new("claude-ci", "Same PR, other provider.", "claude", "thread-a", Repo: "EvotecIT/Sample", Pr: 7), Sessions);
        Assert.Equal("waiting", state.Wakes["wake-2"].State);
        Assert.Equal("wake-limit-reached", Assert.Throws<CoordinationConflictException>(() =>
            engine.Wake(new("claude-timer", "Later.", "claude", "thread-a", AfterMinutes: 5), Sessions)).Message);
    }

    // Protects #1585: a Claude wake registered as claude:<UUID> must reach the native hook, which knows only the bare UUID.
    [Fact]
    public void APrefixedClaudeSessionIsStoredAndSignalledAsItsNativeId() {
        const string Native = "87f043d0-0372-458e-8021-505514a434de";
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);

        var wake = engine.Wake(new("prefixed", "Later.", "claude", "claude:" + Native.ToUpperInvariant(), AfterMinutes: 1), Sessions);
        Assert.Equal(Native, wake.SessionId);
        // A wake stored before the fix kept the prefix; the hook's own id still finds it.
        state.Wakes["stored"] = wake with { Id = "stored", SessionId = "claude:" + Native, Order = wake.Order + 1 };
        new CoordinationEngine(state, Now.AddMinutes(1)).ApplyWakes();
        Assert.Equal(["prefixed", "stored"], new CoordinationEngine(state, Now.AddMinutes(1))
            .WakesToDeliver(PcHost, 0, Native).Items.Select(w => w.Id).Order(StringComparer.Ordinal));
        Assert.Equal(LedgerInbox.WakeSignalPath("state", Native), LedgerInbox.WakeSignalPath("state", "claude:" + Native));
        Assert.Null(LedgerInbox.WakeSignalPath("state", "codex:" + Native));
    }

    // A watch registered before the Ledger stored native ids keeps an idempotent retry.
    [Fact]
    public void AWatchStoredWithAPrefixedSessionAcceptsItsIdenticalRetry() {
        const string Native = "87f043d0-0372-458e-8021-505514a434de";
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var request = new CoordinationPrWatchRequest("watch", "sample", "EvotecIT/Sample", 7, "claude", "claude:" + Native, Action: "observe");
        engine.WatchPullRequest(request, Sessions);
        Assert.Equal(Native, state.PrWatches["watch"].Request.SessionId);
        state.PrWatches["watch"] = state.PrWatches["watch"] with {
            Request = state.PrWatches["watch"].Request with { SessionId = "claude:" + Native } };
        Assert.Equal("watching", engine.WatchPullRequest(request, Sessions).State);
    }

    [Fact]
    public void PullRequestWatchesAreLimitedPerSessionAndBoundedPerClient() {
        var state = CreateState();
        state.Policy.Ask = state.Policy.Ask with { MaximumWakes = 1 };
        var engine = new CoordinationEngine(state, Now);
        string Watch(string id, string session) => Record.Exception(() => engine.WatchPullRequest(
            new(id, "sample", "EvotecIT/Sample", 7, "claude", session, Action: "observe"), Sessions))?.Message ?? "watching";

        Assert.Equal("watching", Watch("first", "Session-B"));
        Assert.Equal("pr-watch-limit-reached", Watch("again", "Session-B"));
        Assert.Equal("watching", Watch("other-session", "session-b"));
        for (var i = state.PrWatches.Count; i < 1024; i++) Assert.Equal("watching", Watch("watch-" + i, "session-" + i));
        Assert.Equal("pr-watch-limit-reached", Watch("over-the-ceiling", "one-more-session"));
    }

    [Fact]
    public void ADueWakeNoSessionPicksUpStopsCountingAfterTheExpiry() {
        var state = CreateState();
        state.Policy.Ask = state.Policy.Ask with { MaximumWakes = 1 };
        new CoordinationEngine(state, Now).Wake(new("timer", "Later.", "claude", "session-b", AfterMinutes: 60), Sessions);
        var due = Now.AddMinutes(60);
        new CoordinationEngine(state, due).ApplyWakes();

        new CoordinationEngine(state, due.AddHours(state.Policy.Ask.WakeExpiryHours).AddMinutes(-1)).ApplyWakes();
        Assert.Equal("due", state.Wakes["timer"].State);
        var expired = new CoordinationEngine(state, due.AddHours(state.Policy.Ask.WakeExpiryHours));
        expired.ApplyWakes();
        Assert.Equal(("refused", "wake-not-picked-up"), (state.Wakes["timer"].State, state.Wakes["timer"].Outcome));
        Assert.Equal("waiting", expired.Wake(new("next", "Later.", "claude", "session-b", AfterMinutes: 5), Sessions).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PullRequestTimeoutDoesNotSkipLaterWatchesButHostCancellationStopsThePass(bool stopping) {
        using var stop = new CancellationTokenSource();
        var visited = new List<int>();
        var pass = WakeWatcher.CheckEachPullRequestAsync([("sample/repo", 7), ("sample/repo", 8)], (_, pr) => {
            visited.Add(pr);
            if (pr != 7) return Task.CompletedTask;
            if (stopping) stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            throw new OperationCanceledException("PR settlement deadline elapsed.");
        }, stop.Token);

        if (stopping) {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
            Assert.Equal([7], visited);
        } else {
            await pass;
            Assert.Equal([7, 8], visited);
        }
    }

    [Theory]
    [InlineData("open", "green", 0, true, null, "The checks on EvotecIT/Sample#7 on abcdef1 passed.")]
    [InlineData("open", "failing", 0, true, null, "The checks on EvotecIT/Sample#7 on abcdef1 finished with 1 failing; read the failures on GitHub.")]
    [InlineData("open", "failing", 2, true, null, "A check on EvotecIT/Sample#7 on abcdef1 failed while 2 still run. Read the failure on GitHub " +
        "and start on the fix now. Just before pushing, read the checks again on GitHub itself, since the Ledger's copy can be a minute old, and fix any other failure in the same push; a push " +
        "cancels the rest of the run where the workflow allows that.")]
    [InlineData("open", "pending", 2, true, null, null)]
    [InlineData("open", "green", 0, false, null, null)]
    [InlineData("open", "green", 0, true, "1234567", null)]
    [InlineData("open", "green", -1, true, null, null)]
    [InlineData("open", "failing", -2, true, null, "The checks on EvotecIT/Sample#7 on abcdef1 finished with a failure; read the failures on GitHub.")]
    [InlineData("merged", "green", 0, true, null, "EvotecIT/Sample#7 was merged.")]
    [InlineData("unknown", "unknown", 0, false, null, null)]
    public void TheWatcherFiresOnPassedChecksTheFirstFailureOrAClosedPullRequest(string state, string checks, int pending,
        bool rechecked, string? checksHead, string? expected) {
        // pending -1 stands for a fresh head with no checks reported yet.
        var read = new PullRequestReadiness {
            Repo = "EvotecIT/Sample", Pr = 7, HeadSha = "abcdef1234567890", ChecksHeadSha = checksHead, State = state, Checks = checks,
            PendingCheckCount = Math.Max(0, pending), CheckCount = pending == -1 ? 0 : 3, FailingCheckCount = checks == "failing" && pending != -2 ? 1 : 0,
            FailingChecks = checks == "failing" && pending != -2 ? ["build"] : [],
            RecheckedAfterObservedHead = rechecked
        };
        Assert.Equal(expected, WakeWatcher.Outcome(read));
    }

    // Protects private repositories: a wake on one the Ledger can't read used to wait three days without a word.
    [Fact]
    public void AWakeOnAnUnreadableRepositorySaysSoInsteadOfWaiting() {
        PullRequestReadiness Unread(string reason) => new() { Repo = "example/private", Pr = 7, State = "unknown", Reasons = [reason] };
        Assert.Contains("can't read example/private", WakeWatcher.Outcome(Unread(PullRequestReadinessService.RepositoryNotReadable)));
        Assert.Null(WakeWatcher.Outcome(Unread("github-read-unavailable")));
    }
}
