using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Mcp;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class ProjectUpdateTests {
    [Theory]
    [InlineData("codex-queued-not-resumed", "verify-original-turn-before-consumption")]
    [InlineData("claude-sendmessage-uncertain", "reconcile-original-attempt-without-resend")]
    public void DiagnosisProtectsUnconfirmedHistory(string evidence, string action) {
        var request = CoordinationLifecycleTests.Help("request");
        var state = new CoordinationState { Policy = new(1, []) };
        var now = DateTimeOffset.UtcNow;
        var work = new CoordinationWork(request, "client", 1, "succeeded", now.AddDays(-7));
        state.ResultOutbox[request.Id] = new(request.Id, 0, "ref", request.Checkpoint,
            new("worker", "machine", "codex", "private-session", request.Checkpoint), "uncertain", EvidenceRef: evidence);
        var diagnosis = CoordinationStore.Classify(state, work, now);
        Assert.Equal(action, diagnosis.NextAction);
        Assert.Null(state.ResultOutbox[request.Id].ConsumedAtUtc);
        Assert.DoesNotContain("private-session", JsonSerializer.Serialize(diagnosis));
    }

    [Fact]
    public void RecoveryIncludesEachOpenRetirementOnceAndKeepsUnknownHoldTextPrivate() {
        var state = new CoordinationState { Policy = new(1, []) };
        var now = DateTimeOffset.UtcNow;
        void Add(string id, string? hold, bool complete = false) {
            var request = CoordinationLifecycleTests.Help(id);
            state.Work[id] = new(request, "client", state.Work.Count + 1, "succeeded", now);
            state.Retirements[id] = new(new(id, 1, "grant", "worker", "machine", "codex", "session", "workspace",
                request.Checkpoint), "ref", [], hold, complete ? now : null);
        }
        Add("review", "workspace-content-review");
        Add("input", "helper-input-pending");
        Add("changed", "archive-checkpoint-changed");
        Add("offline", "workspace-observation-unavailable");
        Add("blocked", "workspace-removal-blocked");
        Add("unknown", "private-host-detail");
        Add("progressing", null);
        Add("done", "workspace-content-review", true);
        var summary = CoordinationStore.Recovery(state, state.Work.Values.ToArray(), now);
        Assert.Equal(new RetirementSummary(7, 6, 1, 1, 1, 1), summary.Retirements);
        Assert.Equal((1, 1), (summary.WorkspaceReviews, summary.PendingHelperInputs));
        Assert.DoesNotContain("private-host-detail", JsonSerializer.Serialize(summary));
        Assert.Equal("verify-latest-archived-turn-before-removal",
            CoordinationStore.Classify(state, state.Work["changed"], now).CleanupAction);
        Assert.Equal(new RetirementSummary(1, 0, 0, 0, 0, 0),
            CoordinationStore.Recovery(state, [state.Work["progressing"], state.Work["done"]], now).Retirements);
    }

    [Fact]
    public void InventoryOnlyOffersPickupWhenTheAttemptSupportsIt() {
        var request = CoordinationLifecycleTests.Help("evidence");
        var legacy = "result-" + LocalFiles.Hash(request.Id, 1, null)[..32];
        var result = new CoordinationResultOutbox(request.Id, 1, "ref", request.Checkpoint,
            new("worker", "machine", "codex", Guid.NewGuid().ToString("D"), request.Checkpoint),
            "uncertain", legacy, EvidenceRef: "codex-queued-not-resumed", SendingAtUtc: DateTimeOffset.UtcNow);
        const string review = "review-original-attempt-without-resend";
        Assert.Equal("manual-preview", ResultInventory.NextReview(result, false));
        Assert.Equal("manual-preview-local", ResultInventory.NextReview(result, true));
        Assert.Equal(review, ResultInventory.NextReview(result with { Generation = 2 }, false));
        var interrupted = result with { EvidenceRef = "delivery-interrupted" };
        Assert.Equal(review, ResultInventory.NextReview(interrupted, true));
        Assert.Equal(review, ResultInventory.NextReview(interrupted with { AttemptId = "pickup-" + Guid.Empty.ToString("N") }, false));
        var tagged = interrupted with { AttemptId = "pickup-" + Guid.NewGuid().ToString("N") };
        Assert.Equal("preview-pickup", ResultInventory.NextReview(tagged, false));
        Assert.Equal("preview-pickup-local", ResultInventory.NextReview(tagged, true));
        Assert.Equal(review, ResultInventory.NextReview(tagged with { SendingAtUtc = null }, false));
        Assert.Equal("check-superseding-work", ResultInventory.NextReview(result with { EvidenceRef = "recipient-archived" }, true));
    }

    [Fact]
    public async Task DashboardCountsOnlyMeasuredCompletionsAndNormalizesCacheReadConventions() {
        var root = LedgerTestPaths.NewDirectory("metrics");
        Directory.CreateDirectory(root);
        var now = DateTimeOffset.UtcNow;
        try {
            using var store = new CoordinationStore(Path.Combine(root, "store.db"), new(1, [new("node", 1, 1, 1, 512, ["test"])]));
            await store.InitializeAsync();
            var reader = new CoordinationPrincipal("client", "client", "", ["sample"]);
            await store.ExecuteAsync((_, state) => {
                void Add(string id, string provider, long input, long cached, long output, long total, string requester = "client") {
                    var request = CoordinationLifecycleTests.Help(id);
                    state.Work[id] = new(request with { Checkpoint = request.Checkpoint with { Project = "sample" } },
                        requester, state.Work.Count + 1, "succeeded", now);
                    state.Usage[id] = [new("worker", provider, "model", input, cached, output, total, "node", now)];
                }
                Add("one", "claude", 30, 100, 8, 138);
                Add("two", "codex", 70, 50, 2, 72);
                Add("missing", "codex", 0, 0, 0, 0);
                Add("other", "codex", 500, 0, 20, 520, "different");
                return true;
            }, now);
            var view = await store.DashboardAsync(reader, "sample", now, _ => "healthy", default);
            var diagnostic = (await store.DashboardAsync(reader, "sample", now, _ => "healthy", default, true)).Diagnosis!;
            Assert.Equal(["one", "two", "missing"], diagnostic.Requests.Select(r => r.Id));
            Assert.NotNull(diagnostic.Writer);
            Assert.Equal(3, diagnostic.ProjectRecovery!.Requests);
            Assert.Null(diagnostic.OperatorRecovery);
            var fleet = await store.DashboardAsync(reader with { Role = "operator" }, "sample", now, _ => "healthy", default, true);
            Assert.Equal(4, fleet.Diagnosis!.OperatorRecovery!.Requests);
            Assert.Empty((await store.DashboardAsync(reader, "sample", now, _ => "healthy", default, true, "other")).Diagnosis!.Requests);
            Assert.Equal((3, 2), (view.Completed, view.MeasuredCompletions));
            Assert.Equal(105M, view.TokensPerCompletion);
            Assert.Equal(50M, view.UncachedInput);
            Assert.Equal(10M, view.Output);
        } finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(128)]
    public async Task FleetDashboardIncludesEveryConfiguredHostAndQualifiesMissingObservations(int count) {
        var root = LedgerTestPaths.NewDirectory("fleet");
        Directory.CreateDirectory(root);
        var now = DateTimeOffset.UtcNow;
        try {
            var machines = Enumerable.Range(1, count).Select(i =>
                new MachineCapacity($"builder-{i}", 1, 1, 4, 1024, ["build"])).ToArray();
            using var store = new CoordinationStore(Path.Combine(root, "store.db"), new(1, machines),
                [new("host", "host", "", ["other"], "builder-1")]) {
                ExpectedReporters = new Dictionary<string, string[]> { ["builder-1"] = ["first", "second", "unknown"] }
            };
            await store.InitializeAsync();
            var host = new CoordinationPrincipal("host", "host", "", [], "builder-1");
            var user = new CoordinationPrincipal("user", "client", "", ["sample"]);
            await store.ExecuteAsync((e, _) => {
                e.ObserveHost(new("builder-1", "boot", now, ["build"], CreatableProviders: ["codex"]), host);
                return true;
            }, now);
            store.RecordPulse("builder-1", now.AddSeconds(-15), "old");
            var source = new string('a', 40);
            store.RecordPulse("builder-1", now, "current", $"1.0+{source}/10.0.1/linux-arm64");
            store.RecordReporter("builder-1", "first", now, $"1.1+{source}/10.0/linux-arm64");
            store.RecordReporter("builder-1", "second", now, $"1.0+{source}/10.0/linux-arm64");
            store.RecordReporter("builder-1", "first", now.AddSeconds(-1), null);
            store.RecordReporter("builder-2", "unknown", now, $"1.2+{source}/10.0/linux-arm64");
            Assert.Null(ComponentBuild.Read("invalid/extra/components/here", now));
            var limited = await store.DashboardAsync(user, "sample", now, _ => throw new InvalidOperationException(), default);
            Assert.Empty(limited.Machines);
            var allowed = await store.DashboardAsync(user with { Projects = ["other"] }, "other", now, _ => "healthy", default);
            Assert.Equal("builder-1", Assert.Single(allowed.Machines).Id);
            var view = await store.DashboardAsync(user with { Role = "operator" }, "sample", now.AddSeconds(3), _ => "healthy", default);
            Assert.Equal(count, view.Machines.Length);
            var active = Assert.Single(view.Machines, m => m.Agent == "healthy");
            Assert.Equal((3, 15, "current"), (active.HeartbeatAgeSeconds, active.PeakGapSeconds, active.Version));
            Assert.Equal("codex", Assert.Single(active.Providers!));
            Assert.Equal(source, active.AgentBuild?.Commit);
            Assert.Null(active.ReporterBuild);
            Assert.Equal("1.1", active.ReporterBuilds["first"]?.Product);
            Assert.Equal("1.0", active.ReporterBuilds["second"]?.Product);
            Assert.Null(active.ReporterBuilds["unknown"]);
            Assert.All(view.Machines.Where(m => m != active), m => Assert.Null(m.HeartbeatAgeSeconds));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MissingCatalogCannotForkAnExistingFeedByShortName() {
        var root = LedgerTestPaths.NewDirectory("alias-feed");
        Directory.CreateDirectory(root);
        var aliases = new Dictionary<string, string> { ["org/widget"] = "widget" };
        var caller = new CoordinationPrincipal("client", "client", "", ["widget"]) { RepositoryAliases = aliases };
        var offline = caller with { RepositoryAliases = null, RepositoryCatalogAvailable = false };
        var now = DateTimeOffset.UtcNow;
        try {
            using var store = new CoordinationStore(Path.Combine(root, "store.db"), new(1, [new("node", 1, 1, 1, 512, ["test"])]));
            await store.InitializeAsync();
            var update = new ProjectUpdate("widget", "build", "task", "value", "guide", 0, now.AddHours(1));
            var first = await store.UpdateProjectAsync(caller, update, now, default);
            await Assert.ThrowsAsync<CoordinationConflictException>(() => store.UpdateProjectAsync(offline, update, now, default));
            await Assert.ThrowsAsync<CoordinationConflictException>(() =>
                store.ProjectFeedAsync(offline, "widget", null, null, 0, null, null, now, default));
            var pinned = offline with { RepositoryAliases = aliases, ExplicitRepositoryProjects = aliases };
            var page = await store.ProjectFeedAsync(pinned, "widget", null, null, 0, null, null, now, default);
            Assert.Equal(first, Assert.Single(page.Items));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task QuestionCanDelegateOnAMissByCapabilityAlone() {
        var secret = new string('a', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("node", 2, 1, 4, 4096, ["test"], AllowedCreateProviders: ["codex"])]),
            Principals = [new("client", "client", secret, ["sample"], "node")]
        }, async (endpoint, _, token) => {
            using var client = LedgerReadClient.ForCoordination(new(endpoint, secret), LedgerTestLimits.Unhurried);
            var tools = new ProjectTools(client);
            var work = await tools.Question("sample", "What changed?", new string('a', 40), true, "question-1", "main",
                capability: "test", provider: "codex", sessionId: "thread-a", sessionProvider: "codex", token: token);
            Assert.Equal("question-1", JsonSerializer.SerializeToElement(work).GetProperty("Id").GetString());
        });
    }

    [Fact]
    public async Task WatchTimeoutAllowsOneExplicitRenewalAtTheSameRevision() {
        var root = LedgerTestPaths.NewDirectory("watch-cycle");
        Directory.CreateDirectory(root);
        var policy = new CoordinationPolicy(1, [new("node", 1, 1, 1, 512, ["test"])]);
        var caller = new CoordinationPrincipal("client", "client", "client-secret", ["sample"], "node");
        var host = new CoordinationPrincipal("host", "host", "host-secret", ["sample"], "node");
        var now = DateTimeOffset.UtcNow;
        try {
            using var store = new CoordinationStore(Path.Combine(root, "store.db"), policy, [caller, host]);
            await store.InitializeAsync();
            var watch = new ProjectWatch("sample", 0, 1, "codex", "thread-a");
            var next = watch with { Cycle = 1 };
            await Assert.ThrowsAsync<CoordinationConflictException>(() =>
                store.WatchProjectAsync(caller, watch with { TimeoutMinutes = double.Epsilon }, now, default));
            Assert.Empty(await store.ReadAsync(s => s.Wakes.Values.ToArray()));
            var first = await store.WatchProjectAsync(caller, watch, now, default);
            now = now.AddMinutes(2);
            await store.ApplyTimersAsync(now, default);
            Assert.Equal("due", await store.ReadAsync(s => s.Wakes[first.Id].State));
            await Assert.ThrowsAsync<CoordinationConflictException>(() => store.WatchProjectAsync(caller, next, now, default));
            await store.ExecuteAsync((engine, _) => engine.CancelWake(first.Id, caller), now);
            Assert.Equal("cancelled", (await store.WatchProjectAsync(caller, watch, now, default)).State);
            var retained = await store.ExecuteAsync((e, _) =>
                e.WakeStatus(first.Id, host with { Id = "replacement", Projects = [] }), now);
            Assert.DoesNotContain("sample", retained.Prompt);
            // A previous writer reads this exact record without applying status redactions.
            Assert.Equal(retained.Prompt, await store.ReadAsync(s => s.Wakes[first.Id].Prompt));
            var second = await store.WatchProjectAsync(caller, next, now, default);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal("waiting", second.State);
            Assert.Equal(second.Id, (await store.WatchProjectAsync(caller, next, now, default)).Id);
            Assert.Single(await store.ReadAsync(s => s.Wakes.Values.Where(w => w.State == "waiting").ToArray()));
            await store.ExecuteAsync((e, _) => e.CancelWake(second.Id, caller), now);
            now = now.AddDays(policy.RetainFinishedDays + 1);
            await store.ApplyTimersAsync(now, default);
            await Assert.ThrowsAsync<CoordinationConflictException>(() => store.WatchProjectAsync(caller, next, now, default));
            await Assert.ThrowsAsync<CoordinationConflictException>(() =>
                store.WatchProjectAsync(caller, next with { Cycle = 3 }, now, default));
            var renewed = await store.WatchProjectAsync(caller, next with { Cycle = 2 }, now, default);
            Assert.Equal("waiting", renewed.State);
            await store.ExecuteAsync((e, _) => e.CancelWake(renewed.Id, caller), now);
            var other = caller with { Id = "other", Projects = [] };
            await store.ExecuteAsync((e, _) => e.Wake(new(first.Id, "ordinary", "codex", "thread-b", AfterMinutes: 1), other), now);
            await store.ApplyTimersAsync(now.AddMinutes(1), default);
            Assert.Equal("ordinary", Assert.Single(await store.ExecuteAsync((e, _) => e.WakesToDeliver(host, 0).Items, now.AddMinutes(1))).Prompt);
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OriginalClaimantCanConfirmAnOpaqueWatchAfterLosingProjectAccess() {
        var root = LedgerTestPaths.NewDirectory("watch-pickup");
        Directory.CreateDirectory(root);
        var policy = new CoordinationPolicy(1, [new("node", 1, 1, 1, 512, ["test"])]);
        var caller = new CoordinationPrincipal("client", "client", "client-secret", ["sample"], "node");
        var host = new CoordinationPrincipal("host", "host", "host-secret", ["sample"], "node");
        CoordinationPrincipal[] principals = [caller, host];
        var now = DateTimeOffset.UtcNow;
        try {
            using var store = new CoordinationStore(Path.Combine(root, "store.db"), policy, principals);
            await store.InitializeAsync();
            var watch = new ProjectWatch("sample", 45678, 1, "codex", "thread-a", "private-key");
            var id = (await store.WatchProjectAsync(caller, watch, now, default)).Id;
            await store.ExecuteAsync((e, _) => e.Wake(new("other", "ordinary", "codex", "thread-a", AfterMinutes: 2), caller), now);
            now = now.AddMinutes(1);
            await store.ApplyTimersAsync(now, default);
            var due = Assert.Single(await store.ExecuteAsync((e, _) => e.WakesToDeliver(host, 0).Items, now));
            await store.ExecuteAsync((e, _) => e.RecordWakeDelivery(id, new("claim", "sending"), host), now);
            await store.ExecuteAsync((e, _) => e.RecordWakeDelivery(id, new("claim", "queued", "codex-queued-for-holder"), host), now);
            var revoked = principals[1] = host with { Projects = [] };
            now = now.AddMinutes(1);
            await store.ApplyTimersAsync(now, default);
            Assert.Empty(await store.ExecuteAsync((e, _) => e.WakesToDeliver(revoked, 0).Items, now));
            Assert.Empty(await store.ReadAsync(s => CoordinationEngine.WakesAwaitingCodexPickup(s, revoked with { Id = "other" }, 0).Items));
            var pickup = Assert.Single(await store.ReadAsync(s => CoordinationEngine.WakesAwaitingCodexPickup(s, revoked, 0).Items));
            Assert.Equal((id, due.Prompt), (pickup.Id, pickup.Prompt));
            foreach (var filter in new[] { "sample", "45678", "private-key" }) Assert.DoesNotContain(filter, pickup.Prompt);
            await store.ExecuteAsync((e, _) => e.RecordWakeDelivery(id, new("claim", "observed", "codex-turn-pickup"), revoked), now);
            Assert.Equal("other", Assert.Single(await store.ExecuteAsync((e, _) => e.WakesToDeliver(revoked, 0).Items, now)).Id);
            Assert.Null(await store.ReadAsync(s => s.PendingProjectWatches));
        } finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task KeyWatchGroupsChangesAcrossRestartAndSuppressesDeliveryAfterRevocation(int revoked) {
        var root = LedgerTestPaths.NewDirectory("watch");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "store.db");
        var policy = new CoordinationPolicy(1, [new("node", 1, 1, 1, 512, ["test"])]);
        var caller = new CoordinationPrincipal("client", "client", "client-secret", ["sample"], "node");
        var host = new CoordinationPrincipal("host", "host", "host-secret", ["sample"], "node");
        CoordinationPrincipal[] principals = [caller, host, host with { Id = "next", Token = "new-host-secret" }];
        var now = DateTimeOffset.UtcNow;
        try {
            var watch = new ProjectWatch("sample", 0, 60, "codex", "thread-a", "build");
            string id;
            using (var store = new CoordinationStore(path, policy, principals)) {
                await store.InitializeAsync();
                id = (await store.WatchProjectAsync(caller, watch, now, default)).Id;
                Assert.Equal(id, (await store.WatchProjectAsync(caller, watch, now, default)).Id);
                await store.UpdateProjectAsync(caller, new("sample", "other", "task", "private", "source", 0,
                    now.AddDays(1)), now, default);
                await store.ApplyTimersAsync(now.AddSeconds(1), default);
                Assert.Equal("waiting", await store.ReadAsync(s => s.Wakes[id].State));
            }
            using var reopened = new CoordinationStore(path, policy, principals);
            await reopened.InitializeAsync();
            var update = new ProjectUpdate("sample", "build", "task", "untrusted", "source", 0, now.AddDays(1));
            var first = await reopened.UpdateProjectAsync(caller, update, now.AddSeconds(2), default);
            await reopened.UpdateProjectAsync(caller, update with { ExpectedRevision = first.Revision, Text = "private" },
                now.AddSeconds(3), default);
            await reopened.ApplyTimersAsync(now.AddSeconds(4), default);
            await reopened.ApplyTimersAsync(now.AddSeconds(5), default);
            var due = Assert.Single(await reopened.ReadAsync(s => s.Wakes.Values.ToArray()));
            Assert.Equal((id, "due"), (due.Id, due.State));
            Assert.DoesNotContain("private", due.Outcome + due.Prompt);
            Assert.DoesNotContain("untrusted", due.Outcome);
            principals[revoked] = principals[revoked] with { Projects = [] };
            Assert.Empty(await reopened.ExecuteAsync((engine, _) => engine.WakesToDeliver(principals[2], 0).Items, now.AddSeconds(6)));
            Assert.Equal("cancelled", await reopened.ReadAsync(s => s.Wakes[id].State));
            var renewal = watch with { Cycle = 1 };
            await Assert.ThrowsAsync<CoordinationConflictException>(() =>
                reopened.WatchProjectAsync(caller, renewal, now.AddSeconds(7), default));
            principals[revoked] = principals[revoked] with { Projects = ["sample"] };
            Assert.Equal("cancelled", (await reopened.WatchProjectAsync(caller, watch, now.AddSeconds(8), default)).State);
            Assert.Equal("waiting", (await reopened.WatchProjectAsync(caller, renewal, now.AddSeconds(8), default)).State);
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SharedFeedProtectsOwnershipAndReusesOnlyOneCurrentAnswerForExactRevision() {
        var aliceToken = new string('a', 32);
        var bobToken = new string('b', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("node", 2, 1, 4, 4096, ["test"])]),
            Principals = [new("alice", "client", aliceToken, ["org/widget", "private"]),
                new("bob", "client", bobToken, ["org/widget"]),
                new("agent", "host", new string('h', 32), ["org/widget"], "node")]
        }, async (endpoint, settings, token) => {
            using var alice = LedgerReadClient.ForCoordination(new(endpoint, aliceToken), LedgerTestLimits.Unhurried);
            using var bob = LedgerReadClient.ForCoordination(new(endpoint, bobToken), LedgerTestLimits.Unhurried);
            var tools = new ProjectTools(bob);
            var sha = new string('c', 40);
            var update = new ProjectUpdate("Org/Widget", "build", "answer", "Use the SDK", "guide.md", 0,
                DateTimeOffset.UtcNow.AddDays(1), sha, Question: "Jak zbudować?");
            var first = await alice.UpdateProjectAsync(update, token);
            Assert.True(first.Revision > 0);
            Assert.Equal(first, await alice.UpdateProjectAsync(update, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                alice.UpdateProjectAsync(update with { Text = "stale" }, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                bob.UpdateProjectAsync(update with { ExpectedRevision = first.Revision }, token));
            var conflict = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
                tools.Update(update with { ExpectedRevision = first.Revision }, true, token));
            Assert.Contains("project-author-conflict", conflict.Message);
            Assert.Contains("rejected", conflict.Message);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => bob.ProjectFeedAsync("private", token: token));
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => reader.ProjectFeedAsync("org/widget", token: token));
            var answer = JsonSerializer.SerializeToElement(await tools.Question("org/widget", update.Question!, sha, token: token));
            Assert.Equal("reference", answer.GetProperty("state").GetString());
            var miss = JsonSerializer.SerializeToElement(await tools.Question("org/widget", update.Question!, new string('d', 40), token: token));
            Assert.Equal("unanswered", miss.GetProperty("state").GetString());
            var dashboard = await tools.Dashboard("org/widget", token);
            Assert.NotNull((await tools.Doctor("org/widget", token: token)).Diagnosis);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => bob.DoctorAsync("private", token: token));
            Assert.Equal((1L, 1L), (dashboard.AnswerHits, dashboard.AnswerMisses));
            Assert.Null(dashboard.TokensPerCompletion);
            Assert.Equal("not-reported", Assert.Single(dashboard.Machines).Agent);
            Assert.Equal(0, (await alice.DashboardAsync("org/widget", token)).AnswerHits);
            Assert.Empty((await alice.DashboardAsync("private", token)).Machines);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => bob.DashboardAsync("private", token));
            var brief = JsonSerializer.SerializeToElement(await tools.Brief("org/widget", token: token));
            var since = brief.GetProperty("revision").GetString();
            var repeat = JsonSerializer.SerializeToElement(await tools.Brief("org/widget", since, token: token));
            Assert.True(repeat.GetProperty("unchanged").GetBoolean());
            Assert.DoesNotContain("Use the SDK", brief.GetRawText());
            var second = await alice.UpdateProjectAsync(update with { ExpectedRevision = first.Revision, Withdraw = true }, token);
            var delta = JsonSerializer.SerializeToElement(await tools.Brief("org/widget", since, token: token));
            Assert.True(delta.TryGetProperty("knowledge", out _));
            Assert.False(delta.TryGetProperty("machines", out _));
            Assert.Empty((await tools.Changes("org/widget", token: token)).Items);
            var feed = await tools.Changes("org/widget", "listener", token: token);
            Assert.Equal(second, Assert.Single(feed.Items));
            await tools.Ack("org/widget", "listener", feed.Next, true, token);
            Assert.Empty((await tools.Changes("org/widget", "listener", token: token)).Items);
            Assert.Equal(second, Assert.Single((await alice.ProjectFeedAsync("org/widget", "listener", token: token)).Items));
            for (int i = 1; i <= 9; i++)
                await alice.UpdateProjectAsync(update with { Key = "task-" + i }, token);
            var firstPage = JsonSerializer.SerializeToElement(await tools.Brief("org/widget", token: token));
            var revision = firstPage.GetProperty("revision").GetString();
            await alice.UpdateProjectAsync(update with { Key = "task-10" }, token);
            var change = JsonSerializer.SerializeToElement(await tools.Brief("org/widget", revision, token: token));
            Assert.Equal(10, change.GetProperty("knowledge").GetProperty("total").GetInt32());
        });
    }

    [Fact]
    public async Task AWithdrawalOutlivesTheOriginalAnswerAndRejectsLateCreateRetries() {
        var root = LedgerTestPaths.NewDirectory("withdrawal");
        Directory.CreateDirectory(root);
        var now = DateTimeOffset.UtcNow;
        try {
            using var store = new CoordinationStore(Path.Combine(root, "store.db"), new(1, [new("node", 1, 1, 1, 512, ["test"])]));
            await store.InitializeAsync();
            var caller = new CoordinationPrincipal("client", "client", "", ["sample"]);
            var original = new ProjectUpdate("sample", "answer", "answer", "value", "guide", 0, now.AddDays(90), Question: "q");
            var first = await store.UpdateProjectAsync(caller, original, now, default);
            await store.AcknowledgeProjectAsync(caller, new("sample", "consumer", first.Revision), default);
            var withdrawal = await store.UpdateProjectAsync(caller, original with {
                Withdraw = true, ExpectedRevision = first.Revision, ExpiresAtUtc = now.AddDays(2)
            }, now.AddDays(1), default);
            await store.UpdateProjectAsync(caller, original with { Key = "next" }, now.AddDays(10), default);
            var feed = await store.ProjectFeedAsync(caller, "sample", "consumer", null, 0, null, null, now.AddDays(11), default);
            Assert.Equal(withdrawal, feed.Items.First());
            await Assert.ThrowsAsync<CoordinationConflictException>(() => store.UpdateProjectAsync(caller, original, now.AddDays(11), default));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ConsumerResumesAfterRestartAndAnExpiredAnswerCannotBeReused() {
        var root = LedgerTestPaths.NewDirectory("feed");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "store.db");
        var policy = new CoordinationPolicy(1, [new("node", 1, 1, 1, 512, ["test"])]);
        var caller = new CoordinationPrincipal("client", "client", "", ["sample"]);
        var now = DateTimeOffset.UtcNow;
        try {
            long cursor;
            using (var store = new CoordinationStore(path, policy)) {
                await store.InitializeAsync();
                for (int i = 0; i < 9; i++)
                    await store.UpdateProjectAsync(caller, new("sample", $"key-{i}", "answer", "value", "guide", 0,
                        now.AddHours(1), Question: "what"), now, default);
                var page = await store.ProjectFeedAsync(caller, "sample", "mine", null, 0, null, null, now, default);
                Assert.True(page.More);
                Assert.Equal(8, page.Items.Length);
                cursor = page.Next;
                await store.AcknowledgeProjectAsync(caller, new("sample", "mine", cursor), default);
            }
            using var reopened = new CoordinationStore(path, policy);
            await reopened.InitializeAsync();
            var remaining = await reopened.ProjectFeedAsync(caller, "sample", "mine", null, 0, null, null, now, default);
            Assert.Equal(cursor, remaining.After);
            Assert.Equal("key-8", Assert.Single(remaining.Items).Update.Key);
            using (var sqlite = new DBAClientX.SQLite()) {
                await using var db = await sqlite.OpenSessionAsync(path);
                await db.ExecuteNonQueryAsync("UPDATE project_receipts SET updated=unixepoch('now','-91 days')");
            }
            var resync = await reopened.ProjectFeedAsync(caller, "sample", "mine", null, 0, null, null, now, default);
            Assert.Equal("key-0", resync.Items.First().Update.Key);
            Assert.Empty((await reopened.ProjectFeedAsync(caller, "sample", null, null, 0, "what", null,
                now.AddHours(2), default)).Items);
        } finally { Directory.Delete(root, true); }
    }
}
