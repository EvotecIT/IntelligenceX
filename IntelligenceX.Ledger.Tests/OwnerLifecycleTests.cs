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
    public void MergedWorkStaysListedAfterOpenRequestsWithoutCountingAsWaiting() {
        var config = new WorkBoardSettings { Organization = "org", ProjectNumber = 1, StatusFieldId = 1, AgentFieldId = 2, MachineFieldId = 3 };
        var item = new CatalogBoardItem(1, "DraftIssue", "Review", null, null, Now, false) {
            Status = "Waiting for owner", NextActor = "Przemek", HoldReason = "Human decision"
        };
        TaskVerdictRow Row(string id, string reason, int minutes = 0) => new() { Id = id, Title = id, Repo = "org/project", Source = "board",
            Verdict = TaskVerdicts.DoneClosable, Reason = reason, UpdatedAtUtc = Now.AddMinutes(minutes) };
        var merged = OwnerService.WithBoardContext(Row("board:merged", "pull-requests-merged", 5), item, config);
        var linked = OwnerService.WithBoardContext(Row("board:linked", "pull-request-merged-board-open", 4), item, config);
        var open = OwnerService.WithBoardContext(Row("board:open", "board-waiting-for-you"), item, config);
        // A merge doesn't answer an acceptance step, a question being asked now, or a task it only refers to.
        var acceptance = OwnerService.WithBoardContext(Row("board:acceptance", "pull-requests-merged"), item with { HoldReason = "Acceptance" }, config);
        var question = OwnerService.WithBoardContext(Row("board:question", "pull-requests-merged") with { SessionVerdict = "needs-you" }, item, config);
        var reference = OwnerService.WithBoardContext(Row("board:reference", "referencing-pull-requests-merged"), item, config);

        var view = OwnerProjection.Build(Empty with { Tasks = [merged, linked, open, acceptance, question, reference] }, [], Now, null, []);

        Assert.Equal(["board:merged", "board:linked"], view.Attention.Skip(4).Select(card => card.Id));
        Assert.All(view.Attention.Skip(4), card => Assert.True(card.Merged));
        Assert.All(view.Attention.Take(4), card => Assert.False(card.Merged));
        Assert.Equal(4, view.Metrics["waitingOnOwner"]);
        Assert.Equal(4, view.Metrics["unread"]);
        Assert.Equal(2, view.Metrics["waitingAfterMerge"]);
    }

    [Fact]
    public void ReceiptFromBeforeTheMergeDoesNotKeepTheRequestOpen() {
        var config = new WorkBoardSettings { Organization = "org", ProjectNumber = 1, StatusFieldId = 1, AgentFieldId = 2, MachineFieldId = 3 };
        var item = new CatalogBoardItem(1, "DraftIssue", "Review", null, null, Now, false) { Status = "Waiting for owner" };
        var task = new TaskVerdictRow { Id = "board:1", Title = "Review", Repo = "org/project", Source = "board",
            Verdict = TaskVerdicts.WaitingOnYou, Reason = "board-waiting-for-you", UpdatedAtUtc = Now };
        var before = OwnerProjection.Board(OwnerService.WithBoardContext(task, item, config));
        var seen = OwnerTopics.Respond(before, new(before.Id, before.Revision, "displayed", "strip"), Now)!;
        var after = OwnerService.WithBoardContext(task with { Verdict = TaskVerdicts.DoneClosable, Reason = "pull-requests-merged" }, item, config);

        var view = OwnerProjection.Build(Empty with { Tasks = [after] }, [seen], Now, null, []);

        Assert.True(Assert.Single(view.Attention).Merged);
        Assert.Equal(0, view.Metrics["waitingOnOwner"]);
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
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken });
            var first = await reader.OwnerDashboardAsync(token: token);
            Assert.Contains("work-catalog-not-configured", first.Coverage);
            var card = Assert.Single(first.Attention);
            Assert.Empty((await reader.OwnerDashboardAsync(token: token, id: "topic:absent")).Attention);
            Assert.Equal(card.Id, Assert.Single((await reader.OwnerDashboardAsync(token: token, id: card.Id)).Attention).Id);
            var receipt = new OwnerReceipt(card.Id, card.Revision, "displayed", "strip");
            foreach (var key in new[] { topic, settings.ReadToken, settings.WriteToken })
                Assert.Equal(HttpStatusCode.Unauthorized, await Post(key, "owner-receipt", receipt));
            Assert.Equal(HttpStatusCode.Conflict, await Post(owner, "owner-receipt", receipt with { Revision = "old" }));
            Assert.Equal(HttpStatusCode.OK, await Post(owner, "owner-receipt", receipt));
            Assert.Equal("displayed", Assert.Single((await reader.OwnerDashboardAsync(token: token)).Attention).Receipt);
        }, prepare: settings => File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"),
            JsonSerializer.Serialize(settings with { OwnerToken = owner, TopicToken = topic }, LedgerJson.Options)));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
