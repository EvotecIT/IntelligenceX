using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed partial class CoordinationAskTests {
    [Fact]
    public void MixedProviderBlocksExplainBothRoutesAndNotifyOnce() {
        var state = CreateState();
        for (var i = 0; i < 2; i++) {
            var machine = state.Policy.Machines[i];
            state.Policy.Machines[i] = machine with { AllowedCreateProviders = ["codex", "claude"], Capabilities = ["shell"] };
            state.Hosts[machine.Id] = state.Hosts[machine.Id] with {
                Capabilities = ["shell"], ProviderBlocks = new() { ["claude"] = i == 0 ? "signed-out" : "app-chat-closed" }
            };
        }
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask() with { MachineId = null, Capability = "shell", Provider = "claude" }, Sessions);
        Assert.NotNull(work.Blocker);
        Assert.True(work.Blocker.NeedsAction);
        Assert.Contains("pc", work.Blocker.Recovery);
        Assert.Contains("mac", work.Blocker.Recovery);
        engine.Schedule();
        var notice = Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items);
        Assert.Contains("app-chat-closed", notice.Question.Text);
        Assert.Contains("provider-signed-out", notice.Question.Text);
    }

    [Fact]
    public void RecurringSignOutHasOneFreshNoticeAfterTheAppRouteCloses() {
        var state = CreateState();
        state.Policy.Machines[1] = state.Policy.Machines[1] with { AllowedCreateProviders = ["codex", "claude"] };
        state.Hosts["mac"] = state.Hosts["mac"] with { ProviderBlocks = new() { ["claude"] = "signed-out" } };
        var engine = new CoordinationEngine(state, Now);
        var ask = Ask() with { Provider = "claude" };
        engine.Ask(ask, Sessions);
        foreach (var cause in new[] { "signed-out", "app-chat-closed", "signed-out" }) {
            state.Hosts["mac"] = state.Hosts["mac"] with { ProviderBlocks = new() { ["claude"] = cause } };
            engine.Schedule();
            engine.Schedule();
            var notice = Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items).Question;
            Assert.Contains(cause, notice.Text);
            engine.RecordQuestionDelivery(ask.Id, notice.Number, new("question", "claim", "sending"), PcHost);
            engine.RecordQuestionDelivery(ask.Id, notice.Number, new("question", "claim", "submitted", "receipt"), PcHost);
            engine.Schedule();
            Assert.Empty(engine.QuestionsToDeliver(PcHost, 0).Items);
        }
    }

    [Fact]
    public void AUniqueTargetExplainsSignInUntilSchedulingIsDisabled() {
        var state = CreateState();
        state.Policy.Machines[1] = state.Policy.Machines[1] with { AllowedCreateProviders = ["codex", "claude"] };
        state.Hosts["mac"] = state.Hosts["mac"] with { ProviderBlocks = new() { ["claude"] = "signed-out" } };
        var engine = new CoordinationEngine(state, Now);
        var ask = Ask() with { MachineId = null, Capability = "macos-shell", Provider = "claude" };
        var queued = engine.Ask(ask, Sessions);
        Assert.Equal(("mac", "provider-signed-out"), (queued.Blocker?.Machine, queued.Blocker?.Code));
        Assert.Null(queued.Request.MachineId);
        var send = new CoordinationQuestionDeliveryCommand("question", "claim", "sending");
        var accepted = engine.RecordQuestionDelivery(ask.Id, 1, send, PcHost);
        state.Policy = state.Policy with { Enabled = false };
        engine.Schedule();
        Assert.Null(state.Work[ask.Id].Blocker);
        Assert.Equal("coordination-disabled", state.Work[ask.Id].Reason);
        Assert.Equal(accepted, engine.RecordQuestionDelivery(ask.Id, 1, send, PcHost));
    }

    [Fact]
    public void AChangedBlockerReplacesTheUndeliveredReminder() {
        var state = CreateState();
        state.Policy = state.Policy with { Enabled = false };
        var ask = Ask();
        new CoordinationEngine(state, Now).Ask(ask, Sessions);
        var engine = new CoordinationEngine(state, Now.AddMinutes(state.Policy.Ask.AdmissionMinutes + 1));
        engine.Schedule();
        Assert.Contains("disabled", Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items).Question.Text);
        state.Policy = state.Policy with { Enabled = true };
        engine.Schedule();
        engine.Schedule();
        var reminder = Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items);
        Assert.Contains("heartbeat", reminder.Question.Text);
    }

    [Fact]
    public void StrictAskSurvivesSignInRecoveryAndRejectsLateReroute() {
        var state = CreateState();
        state.Policy.Machines[1] = state.Policy.Machines[1] with { AllowedCreateProviders = ["codex", "claude"] };
        state.Hosts["mac"] = state.Hosts["mac"] with { ProviderBlocks = new() { ["claude"] = "signed-out" } };
        var engine = new CoordinationEngine(state, Now);
        var original = Ask() with { Provider = "claude", Model = "opus" };
        var queued = engine.Ask(original, Sessions);
        engine.Schedule();
        Assert.Equal("queued", queued.State);
        Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items);
        var later = Now.AddMinutes(state.Policy.Ask.AdmissionMinutes + 1);
        var recovered = new CoordinationEngine(state, later);
        recovered.ObserveHost(new("mac", "boot", later, ["macos-shell"], CreatableProviders: ["codex", "claude"]), MacHost);
        Assert.Empty(recovered.QuestionsToDeliver(PcHost, 0).Items);
        Assert.Throws<CoordinationConflictException>(() => recovered.RecordQuestionDelivery(original.Id, 1,
            new("question", "late-notice", "sending"), PcHost));
        Assert.Throws<CoordinationConflictException>(() => recovered.Reroute(original.Id,
            new("codex", "requester-thread", "claude", 0, "codex", "gpt-test", "high"), Sessions));
        Assert.Equal(("claude", 1L), (state.Work[original.Id].Provider, state.Work[original.Id].Generation));
    }

    [Fact]
    public void CapacityDoesNotTriggerFallbackAndAHeldGoalCannotBeRerouted() {
        var state = CreateState();
        state.Policy.Machines[1] = state.Policy.Machines[1] with { AllowedCreateProviders = ["codex", "claude"], AgentSlots = 1 };
        state.Hosts["mac"] = state.Hosts["mac"] with { CreatableProviders = ["codex", "claude"] };
        var engine = new CoordinationEngine(state, Now);
        engine.Ask(Ask("occupied"), Sessions);
        var ask = Ask() with { Provider = "claude", Fallback = new("codex", "gpt-test", "high") };
        var waiting = engine.Ask(ask, Sessions);
        Assert.Equal("capacity", waiting.Blocker?.Code);
        Assert.Equal("claude", waiting.Request.RequiredProvider);
        Assert.Null(waiting.Reroute);
        var goal = state.Goals[waiting.Request.GoalId];
        state.Goals[goal.Id] = goal with { Paused = true };
        var change = new ProviderReroute("codex", "requester-thread", "claude", 0, "codex", "gpt-test", "high");
        Assert.Throws<CoordinationConflictException>(() => engine.Reroute(ask.Id, change, Sessions));
        state.Goals[goal.Id] = goal;
        var moved = engine.Reroute(ask.Id, change, Sessions);
        Assert.Equal("queued", moved.State);
        Assert.Equal("codex", moved.Request.RequiredProvider);
        Assert.Throws<CoordinationConflictException>(() => engine.Reroute(ask.Id,
            change with { ExpectedProvider = "codex", Provider = "claude", Model = "opus" }, Sessions));
        Assert.Equal(waiting.Order, moved.Order);
    }

    [Fact]
    public void ApprovedFallbackKeepsOneAskAndDoesNotOverrideVisualReviews() {
        var state = CreateState();
        state.Policy.Machines[1] = state.Policy.Machines[1] with { AllowedCreateProviders = ["codex", "claude"] };
        var engine = new CoordinationEngine(state, Now);
        var ask = Ask() with { Provider = "claude", Model = "opus", Fallback = new("codex", "gpt-test", "high") };
        var routed = engine.Ask(ask, Sessions);
        Assert.Equal(("codex", "gpt-test", "high"), (routed.Provider, routed.Request.Helper?.Model, routed.Request.Helper?.Effort));
        Assert.Equal("fallback", engine.LastAskPreview?.ModelSource);
        Assert.Equal(routed.GrantId, engine.Ask(ask, Sessions).GrantId);
        Assert.Throws<CoordinationConflictException>(() => engine.Ask(ask with { Fallback = null }, Sessions));
        Assert.Throws<CoordinationConflictException>(() => engine.Ask(ask with { Id = "visual", Output = "visual-review" }, Sessions));
        Assert.Single(state.Work);
        Assert.Empty(state.Questions);
    }
}
