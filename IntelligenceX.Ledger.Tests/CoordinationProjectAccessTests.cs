using System.Text.Json;
using DBAClientX;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationProjectAccessTests {
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public async Task OwnerGrantsSurviveRestartWithoutChangingTheLegacyPolicyProjection() {
        var directory = LedgerTestPaths.NewDirectory("owner-policy");
        var path = Path.Combine(directory, "coordination.sqlite");
        var initial = new CoordinationPolicy(1, [new("machine", 1, 1, 2, 4096, ["build"])]) {
            AllowedRepositoryOwners = ["ExampleOrg"]
        };
        var changed = initial with { Revision = 2, AllowedRepositoryOwners = ["SecondOrg"] };
        var op = new CoordinationPrincipal("operator", "operator", "unused", []);
        var clock = CoordinationLifecycleTests.Now;
        Directory.CreateDirectory(directory);
        try {
            using (var store = new CoordinationStore(path, initial)) {
                await store.InitializeAsync();
                Assert.Equal(initial.AllowedRepositoryOwners, await store.ReadAsync(state => state.Policy.AllowedRepositoryOwners));
                await store.ExecuteAsync((engine, _) => {
                    engine.ReplacePolicy(changed, op, initial.Revision);
                    return true;
                }, clock);
            }
            using (var store = new CoordinationStore(path, initial)) {
                await store.InitializeAsync();
                Assert.Equal(changed.AllowedRepositoryOwners, await store.ReadAsync(state => state.Policy.AllowedRepositoryOwners));
            }
            using (var database = new SQLite()) {
                await using var db = await database.OpenSessionAsync(path);
                var legacyProjection = Assert.IsType<string>(await db.ExecuteScalarAsync("SELECT json FROM coordination_state WHERE id=1"));
                using var legacy = JsonDocument.Parse(legacyProjection);
                Assert.False(legacy.RootElement.GetProperty("policy").TryGetProperty("allowedRepositoryOwners", out _));
                // A former writer can advance the policy. Its new revision cannot inherit the old owner grants.
                await db.ExecuteNonQueryAsync("UPDATE coordination_state SET json=json_set(json,'$.policy.revision',3) WHERE id=1");
            }
            using (var reopened = new CoordinationStore(path, initial)) {
                await reopened.InitializeAsync();
                Assert.Empty(await reopened.ReadAsync(state => state.Policy.AllowedRepositoryOwners));
            }
            using (var database = new SQLite()) {
                await using var db = await database.OpenSessionAsync(path);
                await db.ExecuteNonQueryAsync("""
                    UPDATE coordination_state SET json=json_set(json,'$.policy.allowedRepositoryOwners',json('["ThirdOrg"]')) WHERE id=1
                    """);
            }
            using var migrated = new CoordinationStore(path, initial);
            await migrated.InitializeAsync();
            Assert.Equal(new[] { "ThirdOrg" }, await migrated.ReadAsync(state => state.Policy.AllowedRepositoryOwners));
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public async Task AProjectTheOperatorAddsIsUsableAtOnceWithoutARestart() {
        var sessionsToken = new string('s', 32);
        var operatorToken = new string('o', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["macos-shell"], AllowedCreateProviders: ["codex"])]),
            Principals = [
                new("sessions", "client", sessionsToken, ["sample"], "synthetic-machine"),
                new("operator", "operator", operatorToken, ["sample"])
            ]
        }, async (endpoint, _, token) => {
            using var sessions = LedgerReadClient.ForCoordination(new(endpoint, sessionsToken), LedgerTestLimits.Unhurried);
            using var operatorClient = LedgerReadClient.ForCoordination(new(endpoint, operatorToken), LedgerTestLimits.Unhurried);
            CoordinationAsk Ask(string id) => new(id, "Check the build.", "NewRepository", "main", Commit, "codex", "requester-thread",
                "synthetic-machine");

            var refused = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => sessions.AskAsync(Ask("before"), token));
            Assert.Equal("project-not-authorized", refused.ErrorCode);

            var policy = await operatorClient.PolicyAsync(token);
            policy = await operatorClient.SetPolicyValueAsync(new("projects", JsonSerializer.SerializeToElement(new[] { "NewRepository" }),
                policy.Revision), token);
            Assert.Equal(["NewRepository"], policy.Projects);
            // The same running service and the same credential: the next ask in that repository is accepted.
            Assert.Equal("NewRepository", (await sessions.AskAsync(Ask("after"), token)).Request.Checkpoint.Project);

            var invalid = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => operatorClient.SetPolicyValueAsync(
                new("projects", JsonSerializer.SerializeToElement(new[] { "not a name" }), policy.Revision), token));
            Assert.Equal("invalid-project-policy", invalid.ErrorCode);
        });
    }

    [Fact]
    public void AShortProjectNameStandsForItsRepositoryUnlessItNamesAnother() {
        var caller = new CoordinationPrincipal("sessions", "client", "unused", ["sample"], "synthetic-machine");
        Assert.True(caller.IsShortNameOf("Widget", "ExampleOrg/widget"));
        Assert.False(caller.IsShortNameOf("Gadget", "ExampleOrg/Widget"));
        var mapped = caller with { ExplicitRepositoryProjects = new Dictionary<string, string> { ["otherorg/other"] = "Widget" } };
        Assert.False(mapped.IsShortNameOf("Widget", "ExampleOrg/Widget"));
    }

    [Fact]
    public async Task ConfiguredOwnersGrantOnlyQualifiedRepositoriesAndKeepOtherOwnersOut() {
        var clientToken = new string('s', 32);
        var operatorToken = new string('o', 32);
        var foreignToken = new string('f', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["macos-shell"], AllowedCreateProviders: ["codex"])]),
            Principals = [
                new("sessions", "client", clientToken, ["sample"], "synthetic-machine"),
                new("operator", "operator", operatorToken, ["sample"]),
                new("mapped-client", "client", foreignToken, ["MappedForeign", "LegacyWidget", "Shared"], "synthetic-machine")
            ]
        }, async (endpoint, _, token) => {
            using var sessions = LedgerReadClient.ForCoordination(new(endpoint, clientToken), LedgerTestLimits.Unhurried);
            using var op = LedgerReadClient.ForCoordination(new(endpoint, operatorToken), LedgerTestLimits.Unhurried);
            using var mappedClient = LedgerReadClient.ForCoordination(new(endpoint, foreignToken), LedgerTestLimits.Unhurried);
            CoordinationAsk Ask(string project) => new("same-intent", "Check the build.", project, "main", Commit, "codex",
                "requester-thread", "synthetic-machine");

            var policy = await op.PolicyAsync(token);
            Assert.Empty(policy.AllowedRepositoryOwners);
            var before = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(
                () => sessions.AskAsync(Ask("ExampleOrg/Widget"), token));
            Assert.Equal("project-not-authorized", before.ErrorCode);
            var existing = await mappedClient.AskAsync(Ask("LegacyWidget") with { Id = "legacy-before-owner" }, token);
            var invalid = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => op.SetPolicyValueAsync(
                new("allowedRepositoryOwners", JsonSerializer.SerializeToElement(new[] { "*" }), policy.Revision), token));
            Assert.Equal("invalid-repository-owner-policy", invalid.ErrorCode);

            policy = await op.SetPolicyValueAsync(new("allowedRepositoryOwners", JsonSerializer.SerializeToElement(new[] { "ExampleOrg", "SecondOrg" }),
                policy.Revision), token);
            Assert.Equal(["ExampleOrg", "SecondOrg"], policy.AllowedRepositoryOwners);
            Assert.Empty(policy.Projects);
            Assert.True(await sessions.IsCheckoutProjectAsync("LegacyWidget", "exampleorg/widget", token));
            Assert.False(await sessions.IsCheckoutProjectAsync("LegacyWidget", "SecondOrg/Widget", token));
            Assert.False(await sessions.IsCheckoutProjectAsync("MappedForeign", "AnotherOrg/ForeignProject", token));
            var first = await sessions.AskAsync(Ask("ExampleOrg/Widget"), token);
            Assert.Equal("LegacyWidget", first.Request.Checkpoint.Project);
            var retry = await sessions.AskAsync(Ask("exampleORG/WIDGET"), token);
            Assert.Equal(first.Request.Id, retry.Request.Id);
            Assert.Equal(first.Order, retry.Order);
            var sameExisting = await mappedClient.AskAsync(Ask("exampleORG/WIDGET") with { Id = existing.Request.Id }, token);
            Assert.Equal(existing.Order, sameExisting.Order);
            Assert.Equal(existing.Request.Checkpoint.Project, sameExisting.Request.Checkpoint.Project);
            Assert.Equal(existing.Request.Id,
                Assert.Single((await mappedClient.CoordinationStatusAsync("ExampleOrg/Widget", token)).Items).Request.Id);
            var other = await sessions.AskAsync(Ask("SecondOrg/Widget") with { Id = "other-allowed" }, token);
            Assert.Equal("secondorg/widget", other.Request.Checkpoint.Project);
            Assert.Equal(first.Request.Id, Assert.Single((await sessions.CoordinationStatusAsync("ExampleOrg/Widget", token)).Items).Request.Id);
            var watch = new CoordinationPrWatchRequest("approved-owner-watch", "ExampleOrg/Widget", "exampleorg/WIDGET", 1,
                "codex", "requester-thread");
            Assert.Equal("exampleorg/widget", (await sessions.WatchPullRequestAsync(watch, token)).Repo);
            Assert.Equal("exampleorg/widget", (await sessions.WatchPullRequestAsync(
                watch with { Id = "short-name-watch", Project = "Widget" }, token)).Repo);
            Assert.Null((await sessions.PullRequestReviewStatusAsync("Widget", "ExampleOrg/Widget", 1, Commit, new('a', 40), token)).Review);
            var mismatched = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                sessions.WatchPullRequestAsync(watch with { Id = "different-owner-watch", Project = "SecondOrg/Widget" }, token));
            Assert.Equal("pr-watch-repository-not-enrolled", mismatched.ErrorCode);

            foreach (var project in new[] { "OtherOwner/Widget", "ExampleOrg-extra/Widget", "ExampleOrg/../Widget", "Widget", "MappedForeign" }) {
                var rejected = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(
                    () => sessions.AskAsync(Ask(project) with { Id = "foreign" }, token));
                Assert.Equal("project-not-authorized", rejected.ErrorCode);
            }
            const string mappedRepo = "AnotherOrg/ForeignProject";
            var mappedDenied = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(
                () => sessions.AskAsync(Ask(mappedRepo) with { Id = "foreign-catalog-denied" }, token));
            Assert.Equal("project-not-authorized", mappedDenied.ErrorCode);
            await Assert.ThrowsAsync<HttpRequestException>(() => sessions.CoordinationStatusAsync(mappedRepo, token));
            await Assert.ThrowsAsync<HttpRequestException>(() => sessions.PullRequestReviewStatusAsync(
                "MappedForeign", mappedRepo, 1, Commit, new('a', 40), token));
            var watchDenied = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => sessions.WatchPullRequestAsync(
                new("foreign-watch", "MappedForeign", mappedRepo, 1, "codex", "requester-thread"), token));
            Assert.Equal("project-not-authorized", watchDenied.ErrorCode);
            Assert.Equal("LegacyWidget", (await mappedClient.AskAsync(Ask("ExampleOrg/Widget") with { Id = "mapped-allowed-owner" }, token))
                .Request.Checkpoint.Project);
            Assert.Equal("LegacyWidget", (await mappedClient.AskAsync(Ask("LegacyWidget") with { Id = "known-project-alias" }, token))
                .Request.Checkpoint.Project);
            Assert.Equal("exampleorg/widget", (await mappedClient.WatchPullRequestAsync(
                watch with { Id = "legacy-project-watch", Project = "LegacyWidget" }, token)).Repo);
            Assert.Equal("MappedForeign", (await mappedClient.AskAsync(Ask(mappedRepo) with { Id = "foreign-explicit" }, token))
                .Request.Checkpoint.Project);
            Assert.Null((await mappedClient.PullRequestReviewStatusAsync("MappedForeign", mappedRepo, 1, Commit, new('a', 40), token)).Review);

            // Two configured forward mappings keep the explicit grant without conflating the repositories.
            Assert.Equal("exampleorg/shared", (await mappedClient.AskAsync(Ask("ExampleOrg/Shared") with { Id = "shared-first" }, token))
                .Request.Checkpoint.Project);
            Assert.Equal("anotherorg/shared", (await mappedClient.AskAsync(Ask("AnotherOrg/Shared") with { Id = "shared-second" }, token))
                .Request.Checkpoint.Project);
            Assert.True(await mappedClient.IsCheckoutProjectAsync("Shared", "AnotherOrg/Shared", token));
            Assert.False(await sessions.IsCheckoutProjectAsync("Shared", "ExampleOrg/Shared", token));
            Assert.Equal("project-not-authorized", (await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                sessions.AskAsync(Ask("AnotherOrg/Shared") with { Id = "shared-other-owner" }, token))).ErrorCode);
            Assert.Equal("anotherorg/shared", (await mappedClient.WatchPullRequestAsync(watch with {
                Id = "shared-review", Project = "Shared", Repo = "AnotherOrg/Shared"
            }, token)).Repo);

            await op.SetPolicyValueAsync(new("allowedRepositoryOwners", JsonSerializer.SerializeToElement(new[] { "SecondOrg" }),
                policy.Revision), token);
            var revoked = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(
                () => sessions.AskAsync(Ask("ExampleOrg/NewRepo") with { Id = "revoked-owner" }, token));
            Assert.Equal("project-not-authorized", revoked.ErrorCode);
        }, prepare: settings => {
            var configured = settings with { CoordinationRepositoryProjects = new() {
                ["AnotherOrg/ForeignProject"] = "MappedForeign", ["ExampleOrg/Widget"] = "LegacyWidget",
                ["exampleorg/WIDGET.git"] = "LegacyWidget",
                ["ExampleOrg/Shared"] = "Shared", ["AnotherOrg/Shared"] = "Shared"
            } };
            File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"), JsonSerializer.Serialize(configured, LedgerJson.Options));
        });
    }

    [Fact]
    public void MixedCaseOrganizationAliasesShareExistingBranchExclusion() {
        var now = CoordinationLifecycleTests.Now;
        var state = new CoordinationState {
            Policy = new(1, [new("machine", 2, 2, 4, 4096, ["build"])]) { AllowedRepositoryOwners = ["ExampleOrg", "SecondOrg"] }
        };
        var caller = new CoordinationPrincipal("client", "client", "unused", [], "machine").WithProjectPolicy(state.Policy);
        var host = new CoordinationPrincipal("host", "host", "unused", [], "machine");
        var engine = new CoordinationEngine(state, now);
        engine.ObserveHost(new("machine", "boot", now, ["build"]), host);
        var goal = engine.SetGoal(new("task", "", 0, false, false, "authorized", ["built"]), caller, 0);
        CoordinationRequest Build(string id, string project) => new(id, goal.Id, "build", "build", "machine", null,
            new(BuildSlots: 1), new(project, "main", Commit, null, "checkpoint", "build"), [], goal.ControlRevision, "authorized");
        Assert.Equal("admitted", engine.Submit(Build("first", "ExampleOrg/Widget"), caller).State);
        var second = engine.Submit(Build("second", "exampleorg/widget"), caller);
        Assert.Equal("queued", second.State);
        Assert.Equal("branch-occupied", second.Reason);

        var aliases = new Dictionary<string, string>(StringComparer.Ordinal) { ["exampleorg/widget"] = "LegacyWidget" };
        var mappedEngine = new CoordinationEngine(state, now) { RepositoryAliases = aliases };
        var mappedCaller = caller with { RepositoryAliases = aliases };
        Assert.Equal("exampleorg/widget", mappedEngine.Submit(Build("first", "ExampleOrg/Widget"), mappedCaller).Request.Checkpoint.Project);
        var aliased = mappedEngine.Submit(Build("legacy", "LegacyWidget"), mappedCaller);
        Assert.Equal("queued", aliased.State);
        Assert.Equal("branch-occupied", aliased.Reason);
        var offlineEngine = new CoordinationEngine(state, now) { RepositoryCatalogAvailable = false };
        var offline = offlineEngine.Submit(Build("legacy-offline", "LegacyWidget"), caller.WithAddedProjects(["LegacyWidget"]));
        Assert.Equal("branch-occupied", offline.Reason);
        Assert.Equal("admitted", mappedEngine.Submit(Build("different-owner", "SecondOrg/Widget"), mappedCaller).State);
    }

    [Fact]
    public async Task RemovingAnAliasAcrossRestartRetainsTheOccupiedBranchesRepositoryIdentity() {
        var directory = LedgerTestPaths.NewDirectory("branch-repository");
        var path = Path.Combine(directory, "coordination.sqlite");
        var now = CoordinationLifecycleTests.Now;
        var policy = new CoordinationPolicy(1, [new("machine", 2, 2, 4, 4096, ["build"])]) {
            AllowedRepositoryOwners = ["ExampleOrg", "SecondOrg"]
        };
        var caller = new CoordinationPrincipal("client", "client", "unused", ["LegacyWidget"], "machine").WithProjectPolicy(policy);
        var host = new CoordinationPrincipal("host", "host", "unused", [], "machine");
        CoordinationRequest Build(string id, string project) => new(id, "task", "build", "build", "machine", null,
            new(BuildSlots: 1), new(project, "main", Commit, null, "checkpoint", "build"), [], 1, "authorized");
        try {
            using (var store = new CoordinationStore(path, policy) {
                ProjectContext = new ProjectContextService(null, null, new Dictionary<string, string> { ["ExampleOrg/Widget"] = "LegacyWidget" })
            }) {
                await store.InitializeAsync();
                var work = await store.ExecuteAsync((engine, _) => {
                    engine.ObserveHost(new("machine", "boot", now, ["build"]), host);
                    engine.SetGoal(new("task", "", 0, false, false, "authorized", ["built"]), caller, 0);
                    return engine.Submit(Build("legacy-build", "LegacyWidget"), caller);
                }, now);
                Assert.Equal("admitted", work.State);
            }

            using var restarted = new CoordinationStore(path, policy);
            await restarted.InitializeAsync();
            var competing = await restarted.ExecuteAsync((engine, _) =>
                engine.Submit(Build("qualified-build", "ExampleOrg/Widget"), caller), now.AddSeconds(1));
            Assert.Equal("branch-occupied", competing.Reason);
            var independent = await restarted.ExecuteAsync((engine, _) =>
                engine.Submit(Build("other-owner", "SecondOrg/Widget"), caller), now.AddSeconds(2));
            Assert.Equal("admitted", independent.State);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(directory); }
    }

    [Fact]
    public void AddedProjectsJoinAConfiguredListWithoutRepeatsOrChangingIt() {
        var principal = new CoordinationPrincipal("sessions", "client", "unused", ["sample"], "pc");
        Assert.Same(principal, principal.WithAddedProjects([]));
        Assert.Same(principal, principal.WithAddedProjects(["sample"]));
        Assert.Equal(["sample", "NewRepository"], principal.WithAddedProjects(["NewRepository", "sample"]).Projects);
        Assert.Equal(["sample"], principal.Projects);
    }
}
