using System.Security.Cryptography;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;
using static IntelligenceX.Ledger.Tests.CoordinationLifecycleTests;

namespace IntelligenceX.Ledger.Tests;

public sealed class DiscussionTaskTests {
    private static readonly DiscussionParty Owner = new("source-host", "codex", "52978311-3d2e-4fcb-8a12-a4ba5ed31551");
    private static readonly DiscussionParty Helper = new("helper-host", "claude", "224949cf-f9b9-4bad-abc5-bbab1e3ad725");

    private static CoordinationState ActiveTask() {
        var state = CreateState();
        StartHelper(new CoordinationEngine(state, Now), state);
        return state;
    }

    private static void StartHelper(CoordinationEngine engine, CoordinationState state) {
        state.Workers[RequesterWorker.Id] = RequesterWorker with { Provider = Owner.Provider, SessionId = Owner.SessionId };
        state.Workers["helper-worker"] = state.Workers["helper-worker"] with { Provider = Helper.Provider, SessionId = Helper.SessionId };
        var request = Help();
        var work = engine.Submit(request with {
            RequiredProvider = Helper.Provider,
            ReturnTo = request.ReturnTo! with { Provider = Owner.Provider, SessionId = Owner.SessionId }
        }, Requester);
        Start(engine, state, work);
    }

    private sealed class TaskStore : IDisposable {
        private readonly string _directory = LedgerTestPaths.NewDirectory("discussion-budget");
        private readonly ECDsa _owner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa _helper = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly CoordinationPrincipal _source = SourceHost with { Token = new string('s', 32), Projects = ["sample"] };
        internal readonly CoordinationPrincipal Destination = HelperHost with { Token = new string('h', 32), Projects = ["sample"] };

        internal CoordinationStore Open(int limit) =>
            new(Path.Combine(_directory, "coordination.sqlite"), Policy, [_source, Destination]) { DiscussionExchangeLimit = limit };

        internal async Task<DiscussionView> Send(CoordinationStore store, DiscussionParty sender, DiscussionCommand command) {
            var host = sender == Owner ? _source : Destination;
            var key = sender == Owner ? _owner : _helper;
            var caller = sender == Owner ? Requester : new CoordinationPrincipal("helper-client", "client", "unused", ["sample"], Helper.Machine);
            var signed = command with { Proof = DiscussionProof.Create(command, key).Attest(host.Token, command) };
            var budget = command.TaskId == null ? null : CoordinationEngine.DiscussionBudget(command.TaskId, sender, command.Peer!);
            var result = await store.DiscussionAsync(command.Id, engine => engine.Discuss(signed, caller), Now, default, budget);
            return Assert.Single(result.Items);
        }

        public void Dispose() {
            _owner.Dispose();
            _helper.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }

    private static async Task InitializeTask(CoordinationStore store) {
        await store.InitializeAsync();
        await store.ExecuteAsync((engine, state) => {
            Initialize(engine, state);
            StartHelper(engine, state);
            return true;
        }, Now);
    }

    private static DiscussionCommand OpenTask(string id, DiscussionParty sender) =>
        new("start", id, sender.Provider, sender.SessionId, Now, "open", Project: "sample", Topic: id,
            Peer: sender == Owner ? Helper : Owner, Terms: new("Build first", "Build", "Review"), TaskId: "task");

    private static DiscussionCommand Respond(DiscussionView view, DiscussionParty sender, string action, string? proposal = null) =>
        new(action, view.Id, sender.Provider, sender.SessionId, Now, action + "-" + view.Round, view.Revision,
            Terms: proposal == null ? null : view.Terms with { Proposal = proposal });

    [Fact]
    public async Task ReopeningWithReversedParticipantsAfterRestartUsesTheRemainingTaskBudget() {
        using var fixture = new TaskStore();
        using (var store = fixture.Open(3)) {
            await InitializeTask(store);
            var start = OpenTask("first", Owner);
            var first = await fixture.Send(store, Owner, start);
            Assert.True(first.Notify);
            Assert.Equal(0, first.PriorExchanges);
            Assert.Equal(first, await fixture.Send(store, Owner, start));
            await fixture.Send(store, Helper, Respond(first, Helper, "decline"));
        }
        using var restarted = fixture.Open(3);
        await restarted.InitializeAsync();
        var reversed = await fixture.Send(restarted, Helper, OpenTask("second", Helper));
        Assert.Equal(1, reversed.PriorExchanges);
        var last = await fixture.Send(restarted, Owner, Respond(reversed, Owner, "counter", "Review first"));
        Assert.Equal(("open", 2), (last.State, last.Round));
        var held = await fixture.Send(restarted, Helper, Respond(last, Helper, "counter", "Review together"));
        Assert.Equal("needs-owner", held.State);
        Assert.Null(held.Delivery);
        await fixture.Send(restarted, Owner, Respond(held, Owner, "cancel"));
        var failure = await Assert.ThrowsAsync<CoordinationConflictException>(() => fixture.Send(restarted, Owner, OpenTask("third", Owner)));
        Assert.Equal("discussion-exchange-limit", failure.Message);
        var outcomes = await restarted.DiscussionFactsAsync(default);
        Assert.Equal("second", Assert.Single(outcomes, f => f.HitLimit).View.Id);
        Assert.Equal(3, outcomes.Sum(f => f.View.Round));
        var notices = (await restarted.ChangesAsync(0, 100)).Where(change => change.Stage == "discussion-notice");
        Assert.Equal(new long[] { 1, 1, 2 }, notices.Select(change => change.Generation));
    }

    [Fact]
    public async Task ExpirationRetainsLimitEvidenceAndSelfWakeCannotImpersonateDelivery() {
        using var fixture = new TaskStore();
        using var store = fixture.Open(1);
        await InitializeTask(store);
        var first = await fixture.Send(store, Owner, OpenTask("capped", Owner));
        var notice = CoordinationEngine.NoticeId(first.Id, 1);
        await store.ExecuteAsync((engine, state) => {
            state.Wakes[notice] = new(notice, "sender", Helper.Machine, "codex", Helper.SessionId, null,
                "Unrelated wake", null, null, Now, Now, Now.AddHours(1), "due");
            engine.RecordWakeDelivery(notice, new("w", "sending"), fixture.Destination);
            return engine.RecordWakeDelivery(notice, new("w", "submitted", "codex-turn-abc"), fixture.Destination);
        }, Now);
        Assert.Equal(0, Assert.Single(await store.DiscussionFactsAsync(default)).Delivered);
        await store.ExecuteAsync((engine, _) => {
            engine.RecordThreadMessageDelivery(notice, new("m", "sending", CoordinationWakeDeliveryCommand.ClaudeMessageClaim) {
                QueueTranscriptStartByte = 0
            }, fixture.Destination);
            return engine.RecordThreadMessageDelivery(notice, new("m", "observed", "claude-turn-" + Guid.NewGuid()), fixture.Destination);
        }, Now);
        await fixture.Send(store, Helper, Respond(first, Helper, "counter", "New terms"));
        await store.ExecuteAsync((engine, _) => { engine.SweepDiscussions(); return true; }, first.ExpiresAtUtc.AddMinutes(1));
        var row = Assert.Single(await store.DiscussionFactsAsync(default));
        Assert.Equal("expired", row.View.State);
        Assert.True(row.HitLimit);
        Assert.Equal(1, row.Delivered);
    }

    [Fact]
    public async Task ExpiringAnUnclaimedNoticeIsNotAHostRefusal() {
        using var fixture = new TaskStore();
        using var store = fixture.Open(3);
        await InitializeTask(store);
        var open = await fixture.Send(store, Owner, OpenTask("timeout", Owner));
        await store.ExecuteAsync((engine, state) => {
            engine.ApplyWakes();
            return true;
        }, open.ExpiresAtUtc.AddMinutes(1));
        Assert.Equal(0, Assert.Single(await store.DiscussionFactsAsync(default)).Refused);
    }

    [Fact]
    public async Task ReauthorizationDoesNotRevivePendingTermsEvenForTheSameTwoSessions() {
        using var fixture = new TaskStore();
        using var store = fixture.Open(3);
        await InitializeTask(store);
        var terms = await fixture.Send(store, Owner, OpenTask("proposal", Owner));
        Assert.True(await store.ExecuteAsync((engine, state) => {
            state.Goals["task"] = state.Goals["task"] with { Revision = 2, ControlRevision = 2 };
            state.Work["help"] = state.Work["help"] with { AuthorizedControlRevision = 2 };
            return engine.SharedDiscussionTask("task", "sample", Owner, Helper);
        }, Now));
        Assert.Empty((await store.ExecuteAsync((e, _) => e.ThreadMessagesToDeliver(fixture.Destination, 0), Now)).Items);
        foreach (var response in new[] { Respond(terms, Helper, "accept"), Respond(terms, Helper, "counter", "New terms") }) {
            var error = await Assert.ThrowsAsync<CoordinationConflictException>(() => fixture.Send(store, Helper, response));
            Assert.Equal("discussion-task-inactive", error.Message);
        }
    }

    [Fact]
    public async Task ZeroBudgetSuppressesPendingAndNewNotificationsButLeavesPassiveDiscussionAvailable() {
        using var fixture = new TaskStore();
        using (var store = fixture.Open(1)) {
            await InitializeTask(store);
            await fixture.Send(store, Owner, OpenTask("pending", Owner));
            Assert.Single((await store.ExecuteAsync((e, _) => e.ThreadMessagesToDeliver(fixture.Destination, 0), Now)).Items);
        }
        using var disabled = fixture.Open(0);
        await disabled.InitializeAsync();
        Assert.Empty((await disabled.ExecuteAsync((e, _) => e.ThreadMessagesToDeliver(fixture.Destination, 0), Now)).Items);
        var existing = Assert.Single(await disabled.ReadDiscussionsAsync(default));
        await fixture.Send(disabled, Owner, Respond(existing, Owner, "cancel"));
        var start = OpenTask("another", Owner);
        var error = await Assert.ThrowsAsync<CoordinationConflictException>(() => fixture.Send(disabled, Owner, start));
        Assert.Equal("discussion-exchange-limit", error.Message);
        var passive = await fixture.Send(disabled, Owner, start with { TaskId = null });
        Assert.False(passive.Notify);
        Assert.Null(passive.Delivery);
    }

    [Fact]
    public void SharedGoalRequiresBothNativeIdentitiesAndTheCurrentControlAuthorization() {
        var state = ActiveTask();
        var engine = new CoordinationEngine(state, Now);
        bool Shared() => engine.SharedDiscussionTask("task", "sample", Owner, Helper);
        var sequence = state.Sequence;
        Assert.True(Shared());
        Assert.True(engine.SharedDiscussionTask("task", "sample", Helper, Owner));
        Assert.False(engine.SharedDiscussionTask("other", "sample", Owner, Helper));
        Assert.False(engine.SharedDiscussionTask("task", "other", Owner, Helper));
        Assert.False(engine.SharedDiscussionTask("task", "sample", Owner, Owner));
        Assert.False(engine.SharedDiscussionTask("task", "sample", Owner with { Machine = "review-host" }, Helper));
        Assert.False(engine.SharedDiscussionTask("task", "sample", Owner, Helper with { Provider = "codex" }));
        Assert.False(engine.SharedDiscussionTask("task", "sample", Owner, Helper with { SessionId = Owner.SessionId }));
        var goal = state.Goals["task"];
        foreach (var held in new[] { goal with { Paused = true }, goal with { Stopped = true }, goal with { Accepted = true },
            goal with { AuthorizationRef = "other" }, goal with { ControlRevision = 2 } }) {
            state.Goals["task"] = held;
            Assert.False(Shared());
        }
        state.Goals["task"] = goal with { Revision = 2, ControlRevision = 1 };
        Assert.True(Shared());
        Assert.Equal(sequence, state.Sequence);
        Assert.Empty(engine.Changes);
    }

    [Fact]
    public void AnAskReturnAddressCannotEnrollAnUnrelatedSessionAsThePeer() {
        var state = ActiveTask();
        var work = state.Work["help"];
        var address = work.Request.ReturnTo! with { WorkerId = Owner.Provider + "-" + Owner.SessionId };
        state.Workers.Remove(RequesterWorker.Id);
        state.Work["help"] = work with {
            Origin = CoordinationEngine.AskOrigin, Request = work.Request with { ReturnTo = address }
        };
        var engine = new CoordinationEngine(state, Now);
        Assert.True(engine.SharedDiscussionTask("task", "sample", Owner, Helper));
        Assert.False(engine.SharedDiscussionTask("task", "sample", Helper, Owner));
        var enrolled = RequesterWorker with { Provider = Owner.Provider, SessionId = Owner.SessionId };
        state.Workers[enrolled.Id] = enrolled;
        Assert.True(engine.SharedDiscussionTask("task", "sample", Owner, Helper));
        Assert.False(engine.SharedDiscussionTask("task", "sample", Helper, Owner));
        state.Workers[enrolled.Id] = enrolled with { BootId = "old-boot" };
        Assert.False(engine.SharedDiscussionTask("task", "sample", Owner, Helper));
    }

    [Fact]
    public void OldGrantsStaleBindingsAndAmbiguousWorkerIdentitiesAreNotMembership() {
        var state = ActiveTask();
        var engine = new CoordinationEngine(state, Now);
        bool Shared() => engine.SharedDiscussionTask("task", "sample", Owner, Helper);
        Assert.True(Shared());
        var work = state.Work["help"];
        foreach (var held in new[] { work with { State = "queued" }, work with { State = "reconcile" },
            work with { State = "succeeded" }, work with { Generation = work.Generation + 1 },
            work with { GrantId = "other" }, work with { RenewByUtc = Now.AddSeconds(-1) }, work with { BootId = "other" } }) {
            state.Work["help"] = held;
            Assert.False(Shared());
        }
        state.Work["help"] = work;
        state.Workers["duplicate"] = state.Workers["helper-worker"] with { Id = "duplicate" };
        Assert.False(Shared());
        state.Workers.Remove("duplicate");
        Assert.True(Shared());
        state.Bindings.Remove("help");
        Assert.False(Shared());
    }
}
