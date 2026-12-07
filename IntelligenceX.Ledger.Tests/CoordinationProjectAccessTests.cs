using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationProjectAccessTests {
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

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
            using var sessions = LedgerReadClient.ForCoordination(new(endpoint, sessionsToken));
            using var operatorClient = LedgerReadClient.ForCoordination(new(endpoint, operatorToken));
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
    public async Task OrganizationAccessAcceptsNewEvotecRepositoryAliasesAndKeepsForeignOwnersOut() {
        var clientToken = new string('s', 32);
        var operatorToken = new string('o', 32);
        var foreignToken = new string('f', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["macos-shell"], AllowedCreateProviders: ["codex"])]),
            Principals = [
                new("sessions", "client", clientToken, ["sample"], "synthetic-machine"),
                new("operator", "operator", operatorToken, ["sample"]),
                new("mapped-client", "client", foreignToken, ["MappedForeign"], "synthetic-machine")
            ]
        }, async (endpoint, _, token) => {
            using var sessions = LedgerReadClient.ForCoordination(new(endpoint, clientToken));
            using var op = LedgerReadClient.ForCoordination(new(endpoint, operatorToken));
            CoordinationAsk Ask(string project) => new("same-intent", "Check the build.", project, "main", Commit, "codex",
                "requester-thread", "synthetic-machine");

            var policy = await op.PolicyAsync(token);
            policy = await op.SetPolicyValueAsync(new("allowEvotecRepositories", JsonSerializer.SerializeToElement(true),
                policy.Revision), token);
            Assert.True(policy.AllowEvotecRepositories);
            Assert.Empty(policy.Projects);
            var first = await sessions.AskAsync(Ask("EvotecIT/TierBridge"), token);
            Assert.Equal("tierbridge", first.Request.Checkpoint.Project);
            var retry = await sessions.AskAsync(Ask("TIERBRIDGE"), token);
            Assert.Equal(first.Request.Id, retry.Request.Id);
            Assert.Equal(first.Order, retry.Order);
            Assert.Equal(first.Request.Id, Assert.Single((await sessions.CoordinationStatusAsync("EvotecIT/TierBridge", token)).Items).Request.Id);

            foreach (var project in new[] { "other-owner/TierBridge", "EvotecIT-extra/TierBridge", "EvotecIT/../TierBridge" }) {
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
            using var mappedClient = LedgerReadClient.ForCoordination(new(endpoint, foreignToken));
            Assert.Equal("MappedForeign", (await mappedClient.AskAsync(Ask(mappedRepo) with { Id = "foreign-explicit" }, token))
                .Request.Checkpoint.Project);
            Assert.Null((await mappedClient.PullRequestReviewStatusAsync("MappedForeign", mappedRepo, 1, Commit, new('a', 40), token)).Review);
        }, prepare: settings => {
            var configured = settings with { CoordinationRepositoryProjects = new() { ["AnotherOrg/ForeignProject"] = "MappedForeign" } };
            File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"), JsonSerializer.Serialize(configured, LedgerJson.Options));
        });
    }

    [Fact]
    public void MixedCaseOrganizationAliasesShareExistingBranchExclusion() {
        var now = CoordinationLifecycleTests.Now;
        var state = new CoordinationState {
            Policy = new(1, [new("machine", 2, 2, 4, 4096, ["build"])]) { AllowEvotecRepositories = true }
        };
        var caller = new CoordinationPrincipal("client", "client", "unused", [], "machine").WithProjectPolicy(state.Policy);
        var host = new CoordinationPrincipal("host", "host", "unused", [], "machine");
        var engine = new CoordinationEngine(state, now);
        engine.ObserveHost(new("machine", "boot", now, ["build"]), host);
        var goal = engine.SetGoal(new("task", "", 0, false, false, "authorized", ["built"]), caller, 0);
        CoordinationRequest Build(string id, string project) => new(id, goal.Id, "build", "build", "machine", null,
            new(BuildSlots: 1), new(project, "main", Commit, null, "checkpoint", "build"), [], goal.ControlRevision, "authorized");
        Assert.Equal("admitted", engine.Submit(Build("first", "TierBridge"), caller).State);
        var second = engine.Submit(Build("second", "tierbridge"), caller);
        Assert.Equal("queued", second.State);
        Assert.Equal("branch-occupied", second.Reason);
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
