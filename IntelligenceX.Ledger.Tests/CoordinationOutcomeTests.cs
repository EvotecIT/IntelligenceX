using System.Text.Json;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationOutcomeTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static OwnerDashboard Dashboard(params OwnerCard[] cards) =>
        OwnerProjection.Build(new(Now, Now, [], [], [], false), cards, Now, null, []);
    private static DiscussionView Row(string id) => CoordinationStoreTests.Discussion(id).View with {
        TaskId = id, State = "completed", PeerAccepted = true, UpdatedAtUtc = Now, ExpiresAtUtc = Now.AddDays(1),
        InitiatorEvidence = "private-evidence", PeerEvidence = "secret", Topic = "Private title"
    };

    [Fact]
    public async Task AggregatesAreScopedAndContainNoDiscussionDetails() {
        var aliases = await new ProjectContextService(null, null, new Dictionary<string, string> {
            ["org/project"] = "sample"
        }).RepositoryAliasesAsync(default);
        var passive = Row("passive") with { TaskId = null, Notify = false, Round = 4 };
        var dashboard = Dashboard();
        CoordinationOutcomes.Add(dashboard, "Org/Project", [
            new(passive, false, 0, 0), new(passive with { Id = "repeat" }, false, 0, 0),
            new(Row("other") with { Project = "hidden" }, false, 1, 0),
            new(Row("original") with { Round = 2, State = "agreed", PeerEvidence = null, UpdatedAtUtc = Now.AddDays(-8) }, false, 1, 1)
        ], aliases, new() { [""] = new(22, 10, 8, 8), ["sample"] = new(4, 2, 1, 3) }, 3);
        var m = dashboard.Metrics;
        Assert.Equal(3, m["coordinationSampleSize"]);
        Assert.Equal(6, m["coordinationHandoffReads"]);
        Assert.Equal(1, m["coordinationPassiveReads"]);
        Assert.Equal(3, m["coordinationContextReads"]);
        Assert.Equal(2, m["coordinationNotices"]);
        Assert.Equal(1, m["coordinationDelivered"]);
        Assert.Equal(1, m["coordinationRefused"]);
        Assert.Equal(2, m["coordinationPassiveAgreements"]);
        Assert.Equal(10, m["coordinationAgreementRounds"]);
        Assert.Equal(5, m["coordinationEvidenceReceipts"]);
        Assert.Equal(16, m["coordinationNoWakeTransitions"]);
        Assert.Equal(2, m["coordinationAgreedIn4"]);
        Assert.Equal(1, m["coordinationAgreedIn2"]);
        Assert.Equal(1, m["coordinationStale"]);
        Assert.Equal(1, m["coordinationRepeated"]);
        var json = JsonSerializer.Serialize(dashboard);
        foreach (var value in new[] { "Private title", "private-evidence", "secret", "sample", passive.Peer.SessionId })
            Assert.DoesNotContain(value, json);
    }

    [Theory]
    [InlineData(9, 0, 3, 0)]
    [InlineData(10, 0, 3, 2)]
    [InlineData(10, 1, 3, 0)]
    [InlineData(10, 2, 3, 4)]
    [InlineData(10, 8, 12, 0)]
    [InlineData(10, 0, 1, 0)]
    [InlineData(10, 0, 0, 0)]
    public void AdviceIsBoundedAndUsesOneSamplePerTaskAndPair(int count, int capped, int limit, int suggested) {
        var dashboard = Dashboard();
        var rows = Enumerable.Range(0, count).Select(i => new DiscussionFacts(Row("goal-" + i) with {
            ExchangeLimit = limit, Round = i < capped ? limit : 1, State = i < capped ? "needs-owner" : "completed"
        }, i < capped, 0, 0)).ToList();
        var first = rows[0].View;
        rows.Add(new(first with { Id = "reversed", Initiator = first.Peer, Peer = first.Initiator }, rows[0].HitLimit, 0, 0));
        rows.Add(new(Row("unrelated") with { TaskId = null }, false, 0, 0));
        CoordinationOutcomes.Add(dashboard, null, rows.ToArray(), null, new(), limit);
        Assert.Equal(count, dashboard.Metrics["coordinationTaskSample"]);
        Assert.Equal(suggested, dashboard.Metrics.GetValueOrDefault("coordinationSuggestedLimit"));
        Assert.Equal(limit, dashboard.Metrics["coordinationExchangeLimit"]);
    }

    [Theory]
    [InlineData("open", 3, 0)]
    [InlineData("declined", 3, 0)]
    [InlineData("completed", 4, 0)]
    [InlineData("completed", 3, 10)]
    public void LaterTaskSpendingPreventsAdviceBasedOnEarlySuccess(string state, int limit, int expected) {
        var dashboard = Dashboard();
        var rows = new List<DiscussionFacts>();
        for (var i = 0; i < 10; i++) {
            var first = Row("task-" + i);
            rows.Add(new(first, false, 1, 0));
            rows.Add(new(first with { Id = "next-" + i, PriorExchanges = 1, Round = 2,
                State = state, ExchangeLimit = limit, Initiator = first.Peer, Peer = first.Initiator }, false, 2, 0));
        }
        CoordinationOutcomes.Add(dashboard, null, rows.ToArray(), null, new(), 3);
        Assert.Equal(expected, dashboard.Metrics["coordinationTaskSample"]);
        if (expected > 0) Assert.Equal(3, dashboard.Metrics["coordinationTaskP90"]);
        Assert.DoesNotContain("coordinationSuggestedLimit", dashboard.Metrics.Keys);
    }

    [Theory]
    [InlineData(0, 8, 0)]
    [InlineData(2, 10, 4)]
    public void CapsMustHaveReachedTheConfiguredTaskBudget(int prior, int expected, int suggested) {
        var dashboard = Dashboard();
        var rows = Enumerable.Range(0, 10).Select(i => new DiscussionFacts(Row("goal-" + i) with {
            PriorExchanges = i < 2 ? prior : 0, State = i < 2 ? "needs-owner" : "completed"
        }, i < 2, 0, 0)).ToArray();
        CoordinationOutcomes.Add(dashboard, null, rows, null, new(), 3);
        Assert.Equal(expected, dashboard.Metrics["coordinationTaskSample"]);
        Assert.Equal(suggested, dashboard.Metrics.GetValueOrDefault("coordinationSuggestedLimit"));
    }

    [Fact]
    public async Task OptionalCountersHaveTheirOwnDeadlineAndRespectCallerCancellation() {
        var before = Hosting.ReadAccounting.Missed;
        await Hosting.ReadAccounting.TryRecordAsync(_ => throw new IOException("fixture"), default);
        await Hosting.ReadAccounting.TryRecordAsync(ct => Task.Delay(Timeout.Infinite, ct), default)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Hosting.ReadAccounting.Missed > before);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            await Hosting.ReadAccounting.TryRecordAsync(_ => release.Task, default)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(release.Task.IsCompleted);
        } finally { release.SetResult(); }
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Hosting.ReadAccounting.TryRecordAsync(ct => Task.FromCanceled(ct), caller.Token));
    }

    [Fact]
    public void AgingDoesNotCloseOrEscalateInternalMilestones() {
        var old = new OwnerCard("topic:old", "r", "Delivery", "org/name", "milestone", "active", "Check",
            null, Now.AddDays(-15), null, null, 0, 1) { GoalId = "g" };
        var dashboard = Dashboard(old, old with { Id = "topic:paused", Status = "paused" },
            old with { Id = "topic:recent", UpdatedAtUtc = Now, NextAction = "Existing action" });
        Assert.Equal(1, dashboard.Metrics["staleGoals"]);
        Assert.Equal(2, dashboard.Metrics["milestonesMissingEvidence"]);
        Assert.Empty(dashboard.Attention);
        Assert.Empty(dashboard.Outcomes);
        Assert.Contains("14 days", dashboard.Roadmap.Single(c => c.Id == old.Id).NextAction);
        Assert.Equal("Existing action", dashboard.Roadmap.Single(c => c.Id == "topic:recent").NextAction);
    }
}
