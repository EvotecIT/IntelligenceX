using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class OwnerLifecycleTests : IDisposable {
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private readonly string _directory = LedgerTestPaths.NewDirectory("owner");
    private LedgerStore Open() => new(Path.Combine(_directory, "ledger.sqlite"), new(new()));
    private static readonly TopicUpdate Question = new("topic:qa", null, "org/project", "Which layout?", "question",
        "waiting", "Layout review", "Pick a sample", Answers: ["Blue", "Green"], Steps: ["Review"]);
    private static readonly WorkReconcileView Empty = new(Now, Now, [], [], [], false);

    [Fact]
    public void ActiveTopicSupersedesClosableDuplicateWithoutHidingDecisions() {
        const string url = "https://github.com/org/project/issues/7";
        var task = new TaskVerdictRow { Id = "board:1", Title = "Review", Repo = "org/project", Source = "board",
            Verdict = TaskVerdicts.DoneClosable, Reason = "done", UpdatedAtUtc = Now, Url = url };
        var active = new OwnerCard("topic:feature", "1", "Feature", "org/project", "task", "active", "testing", url, Now, null, null, 0, 0);
        OwnerDashboard Build(TaskVerdictRow row) => OwnerProjection.Build(Empty with { Tasks = [row] }, [active], Now, null, []);
        Assert.Equal(0, Build(task).Metrics["pendingVerification"]);
        Assert.True(Assert.Single(Build(task with { Verdict = TaskVerdicts.WaitingOnYou }).Attention).WaitingOnOwner);
    }

    [Fact]
    public void CoverageGapsAreBoundedWithinTheDashboardEnvelope() {
        var catalog = Empty with { Coverage = Enumerable.Repeat(new string('界', 160), 3000).ToArray() };
        var view = OwnerProjection.Build(catalog, [], Now, null, []);
        Assert.True(view.Truncated);
        Assert.NotEmpty(view.Coverage);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(view, LedgerJson.Options).Length < 2 * 1024 * 1024);
    }

    [Fact]
    public async Task LateReceiptCannotDisplaceANewerBoardAcknowledgement() {
        using var store = Open();
        await store.InitializeAsync();
        var current = new OwnerCard("board:1", "r2", "Task", "org/project", "decision", "waiting",
            "Review", null, Now, null, null, 0, 0);
        var receipt = new OwnerReceipt(current.Id, current.Revision, "acknowledged", "strip");
        Assert.NotNull(await store.RespondAsync(receipt, () => current, Now, default));
        var live = current with { Revision = "r1" };
        Task<OwnerCard?> delayed;
        await store.WriterGate.WaitAsync();
        try {
            delayed = store.RespondAsync(receipt with { Revision = "r1" }, () => live, Now, default);
            Assert.False(delayed.IsCompleted);
            live = current;
        } finally { store.WriterGate.Release(); }
        Assert.Null(await delayed);
        var stored = Assert.Single(await store.OwnerCardsAsync(default));
        Assert.Equal("r2", stored.Revision);
        Assert.Equal("acknowledged", stored.Receipt);
    }

    [Fact]
    public async Task ResponseToMergedWorkIsStoredWithoutTheDerivedField() {
        using var store = Open();
        await store.InitializeAsync();
        var task = new TaskVerdictRow { Id = "board:1", Title = "Review", Repo = "org/project", Source = "board",
            Verdict = TaskVerdicts.WaitingOnYou, Reason = OwnerService.WaitingAfterMerge, UpdatedAtUtc = Now };
        var live = OwnerProjection.Board(task);
        Assert.True(live.Merged);
        await store.RespondAsync(new(live.Id, live.Revision, "displayed", "strip"), () => live, Now, default);

        var saved = await store.OwnerCardsAsync(default);

        Assert.DoesNotContain("\"merged\":", JsonSerializer.Serialize(Assert.Single(saved), LedgerJson.Options), StringComparison.Ordinal);
        var card = Assert.Single(OwnerProjection.Build(Empty with { Tasks = [task] }, saved, Now, null, []).Attention);
        Assert.Equal(("displayed", true), (card.Receipt, card.Merged));
    }

    [Fact]
    public async Task AnswerSurvivesRestartIsBoundToRevisionAndNeedsExplicitConsumption() {
        string revision;
        using (var store = Open()) {
            await store.InitializeAsync();
            var card = Assert.IsType<OwnerCard>(await store.UpdateTopicAsync(Question, Now, default));
            revision = card.Revision;
            var input = new OwnerReceipt(card.Id, revision, "answer", "strip", Answer: "Green");
            Assert.Null(await store.RespondAsync(input with { Revision = "old" }, null, Now, default));
            await Assert.ThrowsAsync<ArgumentException>(() => store.RespondAsync(input with { Answer = "Other" }, null, Now, default));
            Assert.Equal("answered", (await store.RespondAsync(input, null, Now, default))!.Receipt);
            Assert.Null(await store.RespondAsync(input with { Answer = "Blue", Device = "tablet" }, null, Now, default));
        }
        using var reopened = Open();
        await reopened.InitializeAsync();
        var replay = await reopened.UpdateTopicAsync(Question, Now.AddMinutes(1), default);
        Assert.Equal("Green", replay!.Answer);
        Assert.Equal(Now, replay.ReceivedAtUtc);
        var finish = Question with { ExpectedRevision = revision, Status = "completed", Answers = null, Evidence = ["sample-green"] };
        Assert.Null(await reopened.UpdateTopicAsync(finish, Now, default));
        var result = await reopened.UpdateTopicAsync(finish with { ConsumedAnswer = "Green" }, Now.AddMinutes(3), default);
        Assert.NotEqual(revision, result!.Revision);
        Assert.Null(await reopened.RespondAsync(new(Question.Id, revision, "displayed", "old"), null, Now, default));
        var dashboard = OwnerProjection.Build(Empty, await reopened.OwnerCardsAsync(default), Now, null, []);
        Assert.Empty(dashboard.Attention);
        Assert.Equal("completed", Assert.Single(dashboard.Outcomes).Status);
        await reopened.AddOwnerMetricsAsync(dashboard, null, default);
        Assert.Equal(1, dashboard.Metrics["answeredRevisions7d"]);
        Assert.Equal(0, dashboard.Metrics["answeredMeanSeconds7d"]);
    }

    [Fact]
    public async Task DisplayAfterSnoozeExpiryIsRecordedOncePerRevisionInMetrics() {
        using var store = Open();
        await store.InitializeAsync();
        var card = (await store.UpdateTopicAsync(Question, Now, default))!;
        var display = new OwnerReceipt(card.Id, card.Revision, "displayed", "strip");
        await store.RespondAsync(display, null, Now.AddSeconds(5), default);
        await store.RespondAsync(new(card.Id, card.Revision, "snoozed", "strip", Now.AddMinutes(1)), null, Now.AddSeconds(20), default);
        var after = Now.AddMinutes(2);
        var expired = Assert.Single(OwnerProjection.Build(Empty, await store.OwnerCardsAsync(default), after, null, []).Attention);
        Assert.Null(expired.ReceivedAtUtc);
        await store.RespondAsync(display, null, after, default);
        var view = OwnerProjection.Build(Empty, await store.OwnerCardsAsync(default), after, null, []);
        Assert.Equal("displayed", Assert.Single(view.Attention).Receipt);
        Assert.Equal(after, view.Attention[0].ReceivedAtUtc);
        await store.AddOwnerMetricsAsync(view, "org/project", default);
        Assert.Equal(1, view.Metrics["displayedRevisions7d"]);
        Assert.Equal(5, view.Metrics["displayedMeanSeconds7d"]);
    }

    [Fact]
    public void ParentCannotCompleteWithUnresolvedChildOrDropAcceptance() {
        var root = Question with { Id = "topic:root", Kind = "initiative", Status = "active", Answers = null };
        var first = OwnerTopics.Update(root, new Dictionary<string, OwnerCard>(), Now)!;
        var cards = new Dictionary<string, OwnerCard> { [first.Id] = first };
        var child = OwnerTopics.Update(Question with { ParentId = root.Id }, cards, Now)!;
        cards[child.Id] = child;
        var done = root with { Status = "completed", ExpectedRevision = first.Revision, Evidence = ["verified"] };
        Assert.Null(OwnerTopics.Update(done, cards, Now));
        Assert.Throws<ArgumentException>(() => OwnerTopics.Update(done with { Evidence = [] }, cards, Now));
        Assert.Null(OwnerTopics.Update(done with { Steps = ["different"] }, cards, Now));
        Assert.Null(OwnerTopics.Update(Question with { Id = "topic:orphan", ParentId = "topic:unknown" }, cards, Now));
        Assert.Null(OwnerTopics.Update(root with { Title = "bad stale checkpoint" }, cards, Now));
    }

    [Fact]
    public void AcknowledgingDoesNotCloseOrAuthorizeAndSnoozeExpires() {
        var card = OwnerTopics.Update(Question, new Dictionary<string, OwnerCard>(), Now)!;
        var response = new OwnerReceipt(card.Id, card.Revision, "snoozed", "pc", Now.AddMinutes(2));
        var held = OwnerTopics.Respond(card, response, Now)!;
        Assert.Equal(0, OwnerProjection.Build(Empty, [held], Now, null, []).Metrics["waitingOnOwner"]);
        Assert.Equal(1, OwnerProjection.Build(Empty, [held], Now.AddMinutes(3), null, []).Metrics["waitingOnOwner"]);
        var ack = OwnerTopics.Respond(held, new(card.Id, card.Revision, "acknowledged", "mac"), Now)!;
        Assert.Equal("waiting", ack.Status);
        Assert.Null(ack.Answer);
        Assert.Same(ack, OwnerTopics.Respond(ack, new(card.Id, card.Revision, "displayed", "mac"), Now));
        Assert.Throws<ArgumentException>(() => OwnerTopics.Respond(card, response with { SnoozeUntilUtc = Now.AddDays(8) }, Now));
        Assert.Throws<ArgumentException>(() => OwnerTopics.Respond(card, new(card.Id, card.Revision, "approve", "pc"), Now));
    }

    [Fact]
    public void SessionQuestionWithoutNamedActorSurvivesOrdinaryBoardStatus() {
        var config = new WorkBoardSettings { Organization = "org", ProjectNumber = 1, StatusFieldId = 1,
            AgentFieldId = 2, MachineFieldId = 3 };
        var task = new TaskVerdictRow { Id = "board:1", Title = "Review", Repo = "org/project", Source = "board",
            Verdict = TaskVerdicts.WaitingOnYou, Reason = "session-question" };
        var item = new CatalogBoardItem(1, "DraftIssue", task.Title, null, null, Now, false) { Status = "Active" };
        var question = OwnerService.WithBoardContext(task, item, config);
        Assert.True(OwnerTopics.Attention(OwnerProjection.Board(question)));
        var limit = OwnerService.WithBoardContext(task with { Reason = "session-usage-limit" }, item, config);
        Assert.False(OwnerTopics.Attention(OwnerProjection.Board(limit)));
        var closed = OwnerService.WithBoardContext(task with { Reason = "issue-closed-board-open",
            Verdict = TaskVerdicts.DoneClosable }, item with { NextActor = "Przemek" }, config);
        Assert.False(OwnerTopics.Attention(OwnerProjection.Board(closed)));
    }

    [Fact]
    public void BoardHoldSurvivesMergeAndDoesNotAlertOnInternalWork() {
        var task = new TaskVerdictRow { Id = "board:1", Title = "Review", Repo = "org/project", Source = "board",
            Verdict = TaskVerdicts.DoneClosable, Reason = "pull-requests-merged" };
        var item = new CatalogBoardItem(1, "DraftIssue", task.Title, null, null, Now, false) { Status = "Waiting for owner" };
        var held = OwnerService.WithBoardContext(task, item, new WorkBoardSettings {
            Organization = "org", ProjectNumber = 1, StatusFieldId = 1, AgentFieldId = 2, MachineFieldId = 3
        });
        var helper = OwnerService.WithBoardContext(held, item with { HoldReason = "Acceptance", NextActor = "Claude / Mac" },
            new WorkBoardSettings { Organization = "org", ProjectNumber = 1, StatusFieldId = 1, AgentFieldId = 2, MachineFieldId = 3 });
        Assert.Empty(OwnerProjection.Build(Empty with { Tasks = [helper] }, [], Now, null, []).Attention);
        var snapshot = Empty with { Tasks = [held, task with { Id = "board:2" }], Truncated = true };
        var view = OwnerProjection.Build(snapshot, [], Now.AddMinutes(8), null, []);
        Assert.Equal("board:1", Assert.Single(view.Attention).Id);
        Assert.Equal("board:2", Assert.Single(view.Roadmap).Id);
        Assert.Contains("projection-stale", view.Coverage);
        Assert.True(view.Truncated);
        Assert.Empty(OwnerProjection.Build(snapshot, [], Now, "other/project", []).Attention);
    }

    [Fact]
    public async Task DisplayAndTopicCredentialsAreSeparateEvenOnAlternateRouteCasing() {
        var owner = new string('o', 32);
        var topic = new string('t', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("machine", 1, 1, 4, 4096, ["test"])]),
            Principals = [new("host", "host", new string('h', 32), ["sample"], "machine")]
        }, async (endpoint, settings, token) => {
            using var client = new HttpClient { BaseAddress = new Uri(endpoint + "api/ledger/v1/") };
            async Task<HttpStatusCode> Post(string key, string path, object payload) {
                client.DefaultRequestHeaders.Authorization = new("Bearer", key);
                using var result = await client.PostAsJsonAsync(path, payload, token);
                return result.StatusCode;
            }
            foreach (var key in new[] { owner, settings.ReadToken, settings.WriteToken })
                Assert.Equal(HttpStatusCode.Unauthorized, await Post(key, "TOPICS/", Question));
            Assert.Equal(HttpStatusCode.OK, await Post(topic, "topics", Question));
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            var first = await reader.OwnerDashboardAsync(token: token);
            Assert.Contains("work-catalog-not-configured", first.Coverage);
            var card = Assert.Single(first.Attention);
            Assert.Empty((await reader.OwnerDashboardAsync(token: token, id: "topic:absent")).Attention);
            Assert.Equal(card.Id, Assert.Single((await reader.OwnerDashboardAsync(token: token, id: card.Id)).Attention).Id);
            var receipt = new OwnerReceipt(card.Id, card.Revision, "displayed", "strip");
            foreach (var key in new[] { topic, settings.ReadToken, settings.WriteToken })
                Assert.Equal(HttpStatusCode.Unauthorized, await Post(key, "owner-receipt", receipt));
            Assert.Equal(HttpStatusCode.Conflict, await Post(owner, "owner-receipt", receipt with { Revision = "old" }));
            using var person = LedgerReadClient.ForOwner(new() { Endpoint = endpoint, OwnerToken = owner }, LedgerTestLimits.Unhurried);
            Assert.Null(await person.RespondAsync(receipt with { Revision = "old" }, token));
            Assert.Equal("displayed", (await person.RespondAsync(receipt, token))?.Receipt);
            Assert.Equal("displayed", Assert.Single((await reader.OwnerDashboardAsync(token: token)).Attention).Receipt);
        }, prepare: settings => File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"),
            JsonSerializer.Serialize(settings with { OwnerToken = owner, TopicToken = topic }, LedgerJson.Options)));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
