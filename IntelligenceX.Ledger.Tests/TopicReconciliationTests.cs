using System.Net;
using System.Net.Http.Json;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Storage;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class TopicReconciliationTests : IDisposable {
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Head = new('a', 40);
    private static readonly string Merge = new('b', 40);
    private static readonly TopicUpdate Work = new("topic:release", null, "Org/App", "Release", "work",
        "active", "Awaiting deployment", PullRequests: ["https://github.com/Org/App/pull/42"],
        Steps: ["Review", "Deploy"], Evidence: ["Review passed"], AutoClose: new(Head, "production"));
    private readonly string _root = LedgerTestPaths.NewDirectory("topic-proof");

    [Theory]
    [InlineData("Org/App/pull/42", true)]
    [InlineData("org/app/pull/042", true)]
    [InlineData("Org/App/pull/43", false)]
    [InlineData("Org/Other/pull/42", false)]
    public void LinkedPullUsesRepositoryAndNumber(string path, bool same) =>
        Assert.Equal(same, TopicReconciliation.SamePull(Work.PullRequests![0], "https://github.com/" + path));

    [Fact]
    public void AutomaticCompletionRequiresAnUnlinkedActiveFinalStepAndOneExactPull() {
        var cards = new Dictionary<string, OwnerCard>();
        Assert.NotNull(OwnerTopics.Update(Work, cards, Now));
        foreach (var invalid in new[] {
            Work with { Kind = "decision" }, Work with { Kind = "acceptance" }, Work with { Kind = "milestone" },
            Work with { Status = "paused", NextAction = "Owner review" }, Work with { GoalId = "controlled" },
            Work with { NextAction = "Wait for QA" }, Work with { Url = "https://github.com/Org/App/issues/7" },
            Work with { PullRequests = ["https://github.com/Org/Other/pull/42"] }, Work with { PullRequests = [] },
            Work with { Evidence = [] }, Work with { AutoClose = new("short", "production") },
            Work with { AutoClose = new(Head, "ledger-writer") }, Work with { AutoClose = new(Head, "prod&sha=bad") }
        }) Assert.Throws<ArgumentException>(() => OwnerTopics.Update(invalid, cards, Now));
    }

    [Fact]
    public async Task ReopenedStoreCompletesOnceOnlyAfterFreshMergeAndDeploymentReadback() {
        using (var initial = Open()) {
            await initial.InitializeAsync();
            Assert.NotNull(await initial.UpdateTopicAsync(Work, Now.AddDays(-4), default));
        }
        using var store = Open();
        await store.InitializeAsync();
        using var handler = new GitHub("ready");
        using var catalog = Catalog(store, handler);
        await catalog.RefreshAsync(default);
        var done = Assert.Single(await store.OwnerCardsAsync(default));
        Assert.Equal("completed", done.Status);
        Assert.Equal(2, done.CompletedSteps);
        Assert.Equal("Review passed", done.Evidence[0]);
        Assert.Contains(Head, done.Evidence[1]);
        Assert.Contains(Merge, done.Evidence[1]);
        Assert.Contains("production deployment 25", done.Evidence[1]);
        Assert.Equal(5, handler.ProofReads);
        await catalog.RefreshAsync(default);
        Assert.Equal(5, handler.ProofReads);
        Assert.Empty(await store.PendingTopicChecksAsync("", default));
    }

    [Theory]
    [InlineData("wrong-head")]
    [InlineData("other-repo")]
    [InlineData("not-merged")]
    [InlineData("failed")]
    [InlineData("stale")]
    [InlineData("wrong-environment")]
    [InlineData("wrong-merge")]
    [InlineData("superseded")]
    [InlineData("became-inactive")]
    [InlineData("changed-status-id")]
    [InlineData("changed-status-time")]
    [InlineData("aged-out")]
    [InlineData("unavailable")]
    public async Task MissingContradictoryOrSupersededEvidenceLeavesWorkOpen(string scenario) {
        using var store = Open();
        await store.InitializeAsync();
        var original = await store.UpdateTopicAsync(Work, Now.AddDays(-4), default);
        using var handler = new GitHub(scenario);
        using var catalog = Catalog(store, handler);
        await catalog.RefreshAsync(default);
        Assert.True(handler.ProofReads > 0);
        if (scenario is "became-inactive" or "changed-status-id" or "changed-status-time" or "aged-out")
            Assert.Equal(5, handler.ProofReads);
        Assert.Equal(original!.Revision, Assert.Single(await store.OwnerCardsAsync(default)).Revision);
        Assert.Single(await store.PendingTopicChecksAsync("", default));
    }

    [Fact]
    public async Task StaleProofOrNewerChildDecisionAndManualHoldWinAtCommit() {
        using var store = Open();
        await store.InitializeAsync();
        var first = (await store.UpdateTopicAsync(Work, Now.AddHours(-2), default))!;
        var candidate = Assert.Single(await store.PendingTopicChecksAsync("", default));
        var clock = new FakeTimeProvider(Now);
        var proof = new TopicProof(first.Revision, Merge, 25, Now, Now.AddHours(-1));
        Assert.Null(await store.CompleteVerifiedTopicAsync(candidate, proof with {
            CheckedAt = Now.AddSeconds(-5), StatusAt = Now.AddDays(-1).AddSeconds(-1)
        }, clock, default));
        Assert.Null(await store.CompleteVerifiedTopicAsync(candidate, proof with { Revision = "another" }, clock, default));
        Assert.Null(await store.CompleteVerifiedTopicAsync(candidate, proof with { CheckedAt = Now.AddMinutes(-5) }, clock, default));
        Assert.NotNull(await store.UpdateTopicAsync(new("topic:approval", null, Work.Repo, "Confirm", "decision", "waiting",
            "A new hold", "Owner review", ParentId: Work.Id), Now, default));
        Assert.Null(await store.CompleteVerifiedTopicAsync(candidate, proof, clock, default));
        var hold = await store.UpdateTopicAsync(Work with {
            ExpectedRevision = first.Revision, Status = "paused", NextAction = "Review", AutoClose = null
        }, Now, default);
        Assert.NotNull(hold);
        Assert.Null(await store.CompleteVerifiedTopicAsync(candidate, proof, clock, default));
        Assert.Empty(await store.PendingTopicChecksAsync("", default));
        Assert.Equal("paused", (await store.OwnerCardsAsync(default)).Single(c => c.Id == Work.Id).Status);
    }

    [Theory]
    [InlineData("UPDATE owner_auto_close SET json='{'")]
    [InlineData("DROP TABLE owner_auto_close")]
    public async Task BrokenOptionalRulesLeaveTheCatalogFreshAndTheTopicOpen(string fault) {
        using var store = Open();
        await store.InitializeAsync();
        var original = await store.UpdateTopicAsync(Work, Now, default);
        using var database = new DBAClientX.SQLite();
        await using (var db = await database.OpenSessionAsync(Path.Combine(_root, "ledger.sqlite")))
            await db.ExecuteNonQueryAsync(fault);
        using var handler = new GitHub("ready");
        using var catalog = Catalog(store, handler);
        await catalog.RefreshAsync(default);
        var snapshot = Assert.IsType<WorkCatalogSnapshot>(catalog.Snapshot);
        Assert.Equal("Org/App", Assert.Single(snapshot.Repositories).Repo);
        Assert.Empty(snapshot.Coverage);
        Assert.Equal(0, handler.ProofReads);
        Assert.Equal(original!.Revision, Assert.Single(await store.OwnerCardsAsync(default)).Revision);
    }

    private LedgerStore Open() => new(Path.Combine(_root, "ledger.sqlite"), new(new()));

    private WorkCatalogService Catalog(LedgerStore store, GitHub handler) =>
        new(new() { Organizations = ["Org"] }, store, new() {
            DataDirectory = _root, ReadToken = new('r', 32), WriteToken = new('w', 32), TopicToken = new('t', 32)
        }, handler.Clock, _ => Task.FromResult<HttpClient?>(new(handler, false)));

    private sealed class GitHub(string scenario) : HttpMessageHandler {
        internal int ProofReads { get; private set; }
        internal FakeTimeProvider Clock { get; } = new(Now);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/orgs/Org/repos?type=all&per_page=100")
                return Reply(new[] { new { full_name = "Org/App", owner = new { login = "Org" }, archived = false, fork = false, open_issues_count = 0 } });
            ProofReads++;
            if (scenario == "aged-out" && ProofReads == 5) Clock.Advance(TimeSpan.FromSeconds(2));
            if (scenario == "unavailable") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            return path switch {
                "/repos/Org/App/pulls/42" => Reply(new {
                    number = 42, state = "closed", merged = scenario != "not-merged", merged_at = Now.AddDays(-3), merge_commit_sha = Merge,
                    @base = new { repo = new { full_name = scenario == "other-repo" ? "Org/Other" : "Org/App" } },
                    head = new { sha = scenario == "wrong-head" ? Merge : Head }
                }),
                "/repos/Org/App/deployments?environment=production&per_page=1" => Reply(new[] { new {
                    environment = "production", sha = scenario == "wrong-merge" ? Head : Merge, created_at = Now.AddDays(-2),
                    id = scenario == "superseded" && ProofReads == 4 ? 26 : 25
                } }),
                "/repos/Org/App/deployments/25/statuses?per_page=1" => Reply(new[] { new {
                    id = scenario == "changed-status-id" && ProofReads == 5 ? 43 : 42,
                    state = scenario == "failed" ? "failure" : scenario == "became-inactive" && ProofReads == 5 ? "inactive" : "success",
                    environment = scenario == "wrong-environment" ? "dev" : "production",
                    deployment_url = "https://api.github.com/repos/Org/App/deployments/25",
                    created_at = scenario == "aged-out" ? Now.AddDays(-1).AddSeconds(1) :
                        Now.AddHours(scenario == "stale" ? -25 : scenario == "changed-status-time" && ProofReads == 5 ? -2 : -1)
                } }),
                _ => throw new Xunit.Sdk.XunitException("Unexpected API request: " + path)
            };
        }

        private static Task<HttpResponseMessage> Reply(object body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
    }

    public void Dispose() {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
