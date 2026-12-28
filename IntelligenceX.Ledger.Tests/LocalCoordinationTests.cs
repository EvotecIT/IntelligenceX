using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Mcp;
using ModelContextProtocol;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class LocalCoordinationTests {
    private static readonly CoordinationPolicy Policy = new(1, [
        new("synthetic-machine", 1, 1, 4, 4096, ["reservation"], AllowedCreateProviders: ["codex", "claude"]),
        new("other-machine", 1, 1, 4, 4096, ["reservation"], AllowedCreateProviders: ["codex", "claude"])]);

    // Protects the outage path end to end: while the Ledger is unreachable, a new ask for this machine is taken by the
    // agent's local store (even when the session's tools started before it) and the request tools find it there; asks for
    // another machine, or retries of an id the Ledger may hold, are never sent there. Once the Ledger answers, the finished
    // request is imported under its own id, once. A follow-up goes to the store holding the ask it continues. A stopped
    // store that still holds a request keeps its file, and a retry it can't answer for never goes to the Ledger.
    [Fact]
    public async Task AsksForThisMachineUseTheLocalStoreWhileTheLedgerIsDownAndAreImportedOnce() {
        var hostToken = new string('h', 32);
        var sessionsToken = new string('s', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = Policy,
            Principals = [
                new("synthetic-machine-host", "host", hostToken, ["sample"], "synthetic-machine"),
                new("synthetic-machine-sessions", "client", sessionsToken, ["sample"], "synthetic-machine")]
        }, async (endpoint, _, token) => {
            var root = LedgerTestPaths.NewDirectory("local-coordination");
            try {
                var settings = new AgentSettings {
                    MachineId = "synthetic-machine", ReporterConfig = Path.Combine(root, "reporter.json"),
                    CoordinationConfig = Path.Combine(root, "coordination", "host-client.json"), StateDirectory = Path.Combine(root, "state"),
                    WorkspaceRoot = Path.Combine(root, "work"), Capabilities = ["reservation"], LocalCoordinationPort = FreePort(),
                    LocalFinishedRetention = TimeSpan.FromSeconds(1)
                };
                Directory.CreateDirectory(Path.GetDirectoryName(settings.CoordinationConfig)!);
                LocalCoordination.Cache(settings, Policy, ["sample"]);
                var route = LocalRoute.Load(settings.CoordinationConfig, null, limits: LedgerTestLimits.Unhurried);
                Assert.Null(route.Current());
                await using var local = await LocalCoordination.StartAsync(settings, token);
                Assert.NotNull(local);
                using var down = LedgerReadClient.ForCoordination(new("http://127.0.0.1:1", new string('t', 32)), LedgerTestLimits.Unhurried);
                var asks = new AskTools(down, route);
                var requests = new CoordinationTools(down, route);

                var image = Path.Combine(root, "screen.png");
                File.WriteAllBytes(image, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3]);
                var work = await AskAsync(asks, id: null, machine: null, images: [image]);
                Assert.Equal("local", work.Route);
                Assert.Null(work.Request.MachineId);
                Assert.Equal("unreachable", Outcome(await Assert.ThrowsAsync<McpException>(() => AskAsync(asks, null, "other-machine"))));
                Assert.Equal("unreachable", Outcome(await Assert.ThrowsAsync<McpException>(() => AskAsync(asks, "ask-maybe-in-the-ledger", null))));
                Assert.Equal(work.Request.Id, (await AskAsync(asks, work.Request.Id, null, images: [image])).Request.Id);

                Assert.Equal("cancelled", (await requests.Cancel(work.Request.Id, new(0, "no-longer-needed"), apply: true)).State);
                // With the Ledger answering (here: refusing this token), a follow-up of the local ask still goes to the local
                // store, which judges it; the Ledger would leave the outcome uncertain.
                using var refusing = LedgerReadClient.ForCoordination(new(endpoint, new string('x', 32)), LedgerTestLimits.Unhurried);
                var followUp = await Assert.ThrowsAsync<McpException>(() => AskAsync(new AskTools(refusing, route), null, null, continues: work.Request.Id));
                Assert.Equal("rejected", Outcome(followUp));
                await Task.Delay(TimeSpan.FromSeconds(1.5), token);
                var pending = await AskAsync(asks, null, null); // a later command moves the finished request to the local archive

                using var ledger = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
                // What the agent caches for its local store: this machine only.
                Assert.Equal(["synthetic-machine"], (await ledger.HostPolicyAsync(token)).Machines.Select(m => m.Id));
                Assert.Equal(1, await local!.ExportAsync(ledger, token));
                Assert.Equal(0, await local.ExportAsync(ledger, token));
                using var sessions = LedgerReadClient.ForCoordination(new(endpoint, sessionsToken), LedgerTestLimits.Unhurried);
                var imported = await sessions.RequestAsync(work.Request.Id, token);
                Assert.Equal("cancelled", imported.Work.State);
                // Its title and image came with it: a retry naming them matches the Ledger's copy, and the image reads there.
                Assert.Equal(work.Request.Id, (await AskAsync(new AskTools(sessions), work.Request.Id, null, images: [image])).Request.Id);
                var imageId = Assert.Single(imported.Work.Request.Helper!.Images!);
                Assert.True(File.Exists(await sessions.DownloadImageAsync(imageId, Path.Combine(root, "downloaded"), token)));
                const string legacyId = "legacy-local-selector";
                var legacy = new CoordinationArchiveEntry(legacyId, DateTimeOffset.UtcNow, imported.Work with {
                    Stages = imported.Work.Stages!.Where(stage => stage.Key != CoordinationEngine.LocalSelectorPreserved)
                        .ToDictionary(stage => stage.Key, stage => stage.Value),
                    Request = imported.Work.Request with { Id = legacyId, GoalId = "ask-" + legacyId, MachineId = "synthetic-machine" }
                }, null, null, null, null, [], [], null);
                await ledger.ImportAsync(new(JsonSerializer.SerializeToElement(legacy, LedgerJson.Options), null) { Title = "Local probe" }, token);
                Assert.Equal(legacyId, (await AskAsync(new AskTools(sessions), legacyId, null, images: [image])).Request.Id);
                Assert.Empty((await sessions.CoordinationStatusAsync("sample", token)).Items);
                var combined = await new CoordinationTools(sessions, route) { LocalStatusLimit = LedgerTestLimits.Hang }.Status("sample", token);
                Assert.Equal("ledger+local", combined.Route);
                var remaining = Assert.Single(combined.Items);
                Assert.Equal(pending.Request.Id, remaining.Request.Id);
                Assert.Equal("local", remaining.Route);
                Assert.Single(combined.Machines, machine => machine.Id == "synthetic-machine");

                using var stalled = new TcpListener(IPAddress.Loopback, 0);
                stalled.Start();
                using var silentLocal = LedgerReadClient.ForCoordination(new(
                    $"http://127.0.0.1:{((IPEndPoint)stalled.LocalEndpoint).Port}/", new string('t', 32)));
                var centralOnly = await new CoordinationTools(sessions, LocalRoute.For(silentLocal, settings.MachineId)).Status("sample", token);
                Assert.Equal("request-timeout", centralOnly.LocalStatus);
                Assert.Null(centralOnly.Route);
                Assert.Equal(2, centralOnly.Machines.Length);

                // New projects mean new principal scopes, and a policy without this machine closes the store: either way
                // the agent restarts it.
                Assert.False(local.Stale(settings));
                LocalCoordination.Cache(settings, Policy, ["sample", "another"]);
                Assert.True(local.Stale(settings));
                LocalCoordination.Cache(settings, Policy with { Machines = Policy.Machines.Where(m => m.Id != "synthetic-machine").ToArray() }, ["sample"]);
                Assert.True(local.Stale(settings));

                // The store stops while it still holds a request: its file stays, the retry is reported unreachable and
                // the Ledger never sees it.
                await local.DisposeAsync();
                Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(settings.CoordinationConfig)!, LocalCoordination.ClientFileName)));
                var stopped = new AskTools(sessions, LocalRoute.Load(settings.CoordinationConfig, null, limits: LedgerTestLimits.Unhurried));
                Assert.Equal("unreachable", Outcome(await Assert.ThrowsAsync<McpException>(() => AskAsync(stopped, pending.Request.Id, null))));
                Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<HttpRequestException>(() =>
                    sessions.RequestAsync(pending.Request.Id, token))).StatusCode);
            } finally {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }

    [Fact]
    public async Task CachedHostPolicyPreservesOnlyAuthorizedRepositoryAliasesDuringAnOutage() {
        var hostToken = new string('h', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = Policy,
            Principals = [new("host", "host", hostToken, ["LegacyWidget"], "synthetic-machine")]
        }, async (endpoint, service, token) => {
            var settings = new AgentSettings {
                MachineId = "synthetic-machine", ReporterConfig = Path.Combine(service.DataDirectory, "reporter.json"),
                CoordinationConfig = Path.Combine(service.DataDirectory, "host-client.json"),
                StateDirectory = Path.Combine(service.DataDirectory, "agent"), WorkspaceRoot = Path.Combine(service.DataDirectory, "work"),
                Capabilities = ["reservation"], LocalCoordinationPort = FreePort()
            };
            using var ledger = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
            var ack = await ledger.HostAsync(new("synthetic-machine", "boot", DateTimeOffset.UtcNow, ["reservation"]), token);
            var alias = Assert.Single(ack.RepositoryAliases!);
            Assert.Equal(new("exampleorg/widget", "LegacyWidget"), alias);
            await LocalCoordination.CachePolicyAsync(settings, ledger, ack, token);
            Assert.Equal(alias, Assert.Single(LocalCoordination.Cached(settings)!.RepositoryAliases!));

            await using var local = await LocalCoordination.StartAsync(settings, token);
            Assert.NotNull(local);
            using var down = LedgerReadClient.ForCoordination(new("http://127.0.0.1:1", new string('t', 32)), LedgerTestLimits.Unhurried);
            var asks = new AskTools(down, LocalRoute.Load(settings.CoordinationConfig, null, limits: LedgerTestLimits.Unhurried));
            var work = await Ask(asks, "ExampleOrg/Widget", "codex");
            Assert.Equal("local", work.Route);
            Assert.Equal("LegacyWidget", work.Request.Checkpoint.Project);
            Assert.Equal("project-not-authorized", Refusal(await Assert.ThrowsAsync<McpException>(() => Ask(asks, "SecondOrg/Widget", "codex"))));
            Assert.False(local.Stale(settings));
            await LocalCoordination.CachePolicyAsync(settings, ledger, ack with { RepositoryAliases = null }, token);
            Assert.Equal(alias, Assert.Single(LocalCoordination.Cached(settings)!.RepositoryAliases!));
            Assert.False(local.Stale(settings));
            await LocalCoordination.CachePolicyAsync(settings, ledger, ack with { RepositoryAliases = [] }, token);
            Assert.True(local.Stale(settings));
        }, prepare: settings => {
            var configured = settings with { CoordinationRepositoryProjects = new() {
                ["ExampleOrg/Widget"] = "LegacyWidget", ["SecondOrg/Widget"] = "OtherWidget"
            } };
            File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"), JsonSerializer.Serialize(configured, LedgerJson.Options));
        });
    }

    // Protects the first outage on a machine whose agent has never had an answer from the Ledger: the built-in bootstrap
    // policy lets this machine's sessions ask Codex and Claude here, only in the repositories checked out under its
    // repository roots, and never another machine. The store restarts when a cached policy replaces the checkout proof or
    // narrows the projects. A policy without this machine, or a cache that can't be read, closes the store.
    [Fact]
    public async Task TheBootstrapPolicyCoversOnlyThisMachinesCheckoutsUntilTheLedgersPolicyReplacesIt() {
        var root = LedgerTestPaths.NewDirectory("local-bootstrap");
        try {
            var repositories = Path.Combine(root, "repositories");
            void Checkout(string folder, string? origin) {
                Directory.CreateDirectory(Path.Combine(repositories, folder, ".git"));
                File.WriteAllText(Path.Combine(repositories, folder, ".git", "config"), "[core]\n\tbare = false\n" +
                    (origin is null ? "" : "[remote \"origin\"]\n\turl = " + origin + "\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n"));
            }
            Checkout("sample", "https://github.com/synthetic/sample.git");
            Checkout("second-folder", "\"git@github.com:synthetic/second.git\"");
            Checkout("shared-a", "https://github.com/synthetic/shared.git");
            Checkout("shared-b", "https://github.com/other/shared.git");
            Checkout("unpublished", null);
            Directory.CreateDirectory(Path.Combine(repositories, "not-a-checkout"));
            var settings = new AgentSettings {
                MachineId = "synthetic-machine", ReporterConfig = Path.Combine(root, "reporter.json"),
                CoordinationConfig = Path.Combine(root, "coordination", "host-client.json"), StateDirectory = Path.Combine(root, "state"),
                WorkspaceRoot = Path.Combine(root, "work"), Capabilities = ["reservation"], LocalCoordinationPort = FreePort(),
                RepositoryRoots = [repositories]
            };
            Directory.CreateDirectory(Path.GetDirectoryName(settings.CoordinationConfig)!);
            string[] discovered = ["other/shared", "sample", "second", "synthetic/sample", "synthetic/second", "synthetic/shared"];
            Assert.Equal(discovered, LocalCoordination.Bootstrap(settings)!.Projects);
            Assert.Null(await LocalCoordination.StartAsync(settings with { RepositoryRoots = [Path.Combine(root, "missing")] }, CancellationToken.None));
            // Without its own roots the agent reads the reporter's.
            File.WriteAllText(settings.ReporterConfig, JsonSerializer.Serialize(new { repositoryRoots = new[] { repositories } }));
            Assert.Equal(discovered, LocalCoordination.Bootstrap(settings with { RepositoryRoots = null })!.Projects);
            // A Ledger that answered and refused this host ends the bootstrap policy, with nothing cached.
            var refused = settings with { StateDirectory = Path.Combine(root, "refused-state") };
            LocalCoordination.CloseBootstrap(refused);
            Assert.Null(await LocalCoordination.StartAsync(refused, CancellationToken.None));

            var route = LocalRoute.Load(settings.CoordinationConfig, null, limits: LedgerTestLimits.Unhurried);
            using var down = LedgerReadClient.ForCoordination(new("http://127.0.0.1:1", new string('t', 32)), LedgerTestLimits.Unhurried);
            var asks = new AskTools(down, route);
            var local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
            try {
                Assert.NotNull(local);
                Assert.Equal("local", (await Ask(asks, "sample", "claude")).Route);
                var scoped = await Ask(asks, "synthetic/second", "codex");
                Assert.Equal("local", scoped.Route);
                // Preserve the GitHub identity when exporting bootstrap work after the writer comes back.
                Assert.Equal("synthetic/second", scoped.Request.Checkpoint.Project);
                var clients = route.Current();
                Assert.NotNull(clients);
                Assert.True(await clients.Client.IsCheckoutProjectAsync("sample", "SYNTHETIC/SAMPLE"));
                Assert.False(await clients.Client.IsCheckoutProjectAsync("sample", "other/sample"));
                Assert.False(await clients.Client.IsCheckoutProjectAsync("shared", "synthetic/shared"));
                Assert.False(await clients.Client.IsCheckoutProjectAsync("shared", "other/shared"));
                Assert.Equal("project-not-authorized", Refusal(await Assert.ThrowsAsync<McpException>(() => Ask(asks, "unpublished", "codex"))));
                Assert.Equal("unreachable", Outcome(await Assert.ThrowsAsync<McpException>(() => Ask(asks, "sample", "codex", "other-machine"))));
                Assert.False(local!.Stale(settings));

                // The first policy keeps the projects but replaces the bootstrap checkout proof.
                LocalCoordination.Cache(settings, Policy with { Machines = [Policy.Machines[0] with { AllowedCreateProviders = ["codex"] }] },
                    discovered);
                Assert.True(local.Stale(settings));
                await local.DisposeAsync();
                local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
                Assert.NotNull(local);
                Assert.False(await route.Current()!.Client.IsCheckoutProjectAsync("sample", "synthetic/sample"));
                Assert.Equal("ask-provider-unavailable", Refusal(await Assert.ThrowsAsync<McpException>(() => Ask(asks, "sample", "claude"))));
                Assert.Equal("local", (await Ask(asks, "second", "codex")).Route);

                // A later policy with fewer projects restarts the store with the narrower principals, and isn't applied
                // in place meanwhile.
                LocalCoordination.Cache(settings, Policy, ["sample"]);
                await local.RefreshPolicyAsync(settings, CancellationToken.None);
                Assert.Equal("ask-provider-unavailable", Refusal(await Assert.ThrowsAsync<McpException>(() => Ask(asks, "sample", "claude"))));
                Assert.True(local.Stale(settings));
                await local.DisposeAsync();
                local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
                Assert.NotNull(local);
                Assert.Equal("project-not-authorized", Refusal(await Assert.ThrowsAsync<McpException>(() => Ask(asks, "second", "codex"))));
                Assert.Equal("local", (await Ask(asks, "sample", "claude")).Route);

                // Without this machine, or unreadable, the cache closes the store; the bootstrap policy never comes back.
                LocalCoordination.Cache(settings, Policy with { Machines = [Policy.Machines[1]] }, ["sample"]);
                Assert.True(local!.Stale(settings));
                await local.DisposeAsync();
                local = null;
                Assert.Null(await LocalCoordination.StartAsync(settings, CancellationToken.None));
                // A running store whose cache becomes unreadable closes too.
                LocalCoordination.Cache(settings, Policy, ["sample"]);
                local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
                Assert.False(local!.Stale(settings));
                File.WriteAllText(Path.Combine(LocalCoordination.Folder(settings), "policy.json"), "{");
                Assert.True(local.Stale(settings));
                Assert.Null(await LocalCoordination.StartAsync(settings, CancellationToken.None));
            } finally {
                if (local is not null) await local.DisposeAsync();
            }
        } finally {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Protects the Ledger from local work replacing or rerunning its own: an identical import is answered again, while
    // an id the Ledger holds live or archived with different content, or one from another machine or for a project the
    // host may not use, is refused.
    [Fact]
    public void AnImportIsRecordedOnceAndNeverReplacesLedgerWork() {
        var host = new CoordinationPrincipal("synthetic-machine-host", "host", "unused", ["sample"], "synthetic-machine");
        var entry = Finished("ask-local-1", "synthetic-machine");
        var request = entry.Work.Request;
        var notice = new CoordinationQuestion(entry.RequestId, 0, 1, "notice", "queued", entry.FinishedAtUtc,
            Delivery: new("attempt", "submitted", host.Id, "codex-turn-observed")) {
            Pickup = new("turn-observed", entry.FinishedAtUtc, "observed")
        };
        entry = entry with { Work = entry.Work with { Request = request with {
            ReturnTo = new("worker", "synthetic-machine", "codex", "thread", request.Checkpoint)
        } }, Questions = [notice] };
        var state = new CoordinationState { Policy = Policy };
        var engine = new CoordinationEngine(state, CoordinationLifecycleTests.Now);

        Assert.True(engine.Import(entry, host, null).Acknowledged);
        Assert.Single(engine.Archived);
        Assert.True(new CoordinationEngine(state, CoordinationLifecycleTests.Now).Import(entry, host, entry).Acknowledged);
        Assert.Equal("import-conflict", Code(() => new CoordinationEngine(state, CoordinationLifecycleTests.Now)
            .Import(entry with { Work = entry.Work with { Reason = "changed" } }, host, entry)));
        Assert.Equal("import-machine-conflict", Code(() => new CoordinationEngine(state, CoordinationLifecycleTests.Now)
            .Import(Finished("ask-local-2", "other-machine"), host, null)));
        // Each machine field is checked: one naming this host can't hide another naming a different machine.
        var mixed = Finished("ask-local-4", "other-machine");
        Assert.Equal("import-machine-conflict", Code(() => new CoordinationEngine(state, CoordinationLifecycleTests.Now)
            .Import(mixed with { Work = mixed.Work with { Machine = "synthetic-machine" } }, host, null)));
        var foreign = Finished("ask-local-3", "synthetic-machine");
        Assert.Equal("project-not-authorized", Code(() => new CoordinationEngine(state, CoordinationLifecycleTests.Now)
            .Import(foreign with { Work = foreign.Work with { Request = foreign.Work.Request with {
                Checkpoint = foreign.Work.Request.Checkpoint with { Project = "other" } } } }, host, null)));
        state.Work["ask-live"] = Finished("ask-live", "synthetic-machine").Work;
        Assert.Equal("import-conflict", Code(() => new CoordinationEngine(state, CoordinationLifecycleTests.Now)
            .Import(Finished("ask-live", "synthetic-machine"), host, null)));
    }

    private static CoordinationArchiveEntry Finished(string id, string machine) {
        var request = new CoordinationRequest(id, "ask-" + id, "help", "reservation", machine, null, new(AgentSlots: 1),
            new("sample", "main", new('a', 40), null, "checkpoint", "validate"), [], 1, "authorization");
        var work = new CoordinationWork(request, "synthetic-machine-sessions", 1, "cancelled", CoordinationLifecycleTests.Now,
            Machine: machine, Stages: new() { ["accepted"] = CoordinationLifecycleTests.Now });
        return new(id, CoordinationLifecycleTests.Now, work, null, null, null, null, [], [], null);
    }

    [Fact]
    public async Task LedgerAdmitsARequestWithAnAcceptedImportedDependencyAfterPreview() {
        var hostToken = new string('h', 32);
        var sessionsToken = new string('s', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = Policy,
            Principals = [
                new("synthetic-machine-host", "host", hostToken, ["sample"], "synthetic-machine"),
                new("synthetic-machine-sessions", "client", sessionsToken, ["sample"], "synthetic-machine")]
        }, async (endpoint, _, token) => {
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
            using var client = LedgerReadClient.ForCoordination(new(endpoint, sessionsToken), LedgerTestLimits.Unhurried);
            var local = Finished("finished-during-outage", "synthetic-machine");
            var accepted = local with { Work = local.Work with { State = "succeeded" } };
            await host.ImportAsync(new(JsonSerializer.SerializeToElement(accepted, LedgerJson.Options), null), token);

            var goal = await client.SetGoalAsync(new(new("after-outage", "", 0, false, false, "authorization", ["accepted"]), 0), token);
            var request = new CoordinationRequest("after-outage-build", goal.Id, "build", "reservation", "synthetic-machine", null,
                new(BuildSlots: 1), new("sample", "main", new('a', 40), null, "checkpoint", "validate"),
                [accepted.RequestId], goal.ControlRevision, "authorization");
            Assert.Equal("queued", (await client.SubmitAsync(request, false, token)).State);
            Assert.Equal("queued", (await client.SubmitAsync(request, true, token)).State);
            await host.HostAsync(new("synthetic-machine", "boot", DateTimeOffset.UtcNow, ["reservation"]), token);
            Assert.Equal("admitted", (await client.RequestAsync(request.Id, token)).Work.State);
        });
    }

    private static string Code(Action action) => Assert.Throws<CoordinationConflictException>(action).Message;

    private static Task<CoordinationWork> AskAsync(AskTools tools, string? id, string? machine, string? continues = null,
        string[]? images = null) =>
        tools.Ask("probe", machine: machine, provider: "codex", id: id, project: "sample", branch: "main",
            commit: new string('c', 40), sessionId: "session-1", sessionProvider: "claude", continues: continues,
            displayTitle: images is null ? null : "Local probe", images: images);

    private static Task<CoordinationWork> Ask(AskTools tools, string project, string provider, string? machine = null) =>
        tools.Ask("probe", machine: machine, provider: provider, project: project, branch: "main", commit: new string('c', 40),
            sessionId: "session-1", sessionProvider: "claude");

    /// <summary>Why the local store refused an ask the Ledger couldn't take.</summary>
    private static string? Refusal(McpException error) {
        using var json = JsonDocument.Parse(error.Message);
        return json.RootElement.TryGetProperty("local", out var code) ? code.GetString() : error.Message;
    }

    private static string? Outcome(McpException error) {
        using var json = JsonDocument.Parse(error.Message);
        return json.RootElement.GetProperty("outcome").GetString();
    }

    [Fact]
    public async Task LoopbackAttestsOnlyFreshSignedCommandsFromAnExistingLocalSessionKey() {
        var root = LedgerTestPaths.NewDirectory("local-attestation");
        Directory.CreateDirectory(root);
        try {
            var settings = new AgentSettings {
                MachineId = "synthetic-machine", ReporterConfig = Path.Combine(root, "reporter.json"),
                CoordinationConfig = Path.Combine(root, "host-client.json"), StateDirectory = Path.Combine(root, "state"),
                WorkspaceRoot = Path.Combine(root, "work"), Capabilities = ["reservation"], LocalCoordinationPort = FreePort()
            };
            var host = new CoordinationClientSettings("http://127.0.0.1:1/", new string('h', 32));
            File.WriteAllText(settings.CoordinationConfig, JsonSerializer.Serialize(host));
            LocalCoordination.Cache(settings, Policy, ["sample"]);
            await using var local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
            Assert.NotNull(local);
            using var client = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(Path.Combine(root, LocalCoordination.ClientFileName)), LedgerTestLimits.Unhurried);
            using var hostRole = LedgerReadClient.ForCoordination(new(local.Endpoint, local.HostToken), LedgerTestLimits.Unhurried);
            var directory = DiscussionKeyStore.DirectoryFor(settings.CoordinationConfig);
            var id = Guid.NewGuid();
            var command = new DiscussionCommand("inbox", "", "codex", id.ToString("D"), DateTimeOffset.UtcNow);
            using var foreign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var unregistered = command with { Proof = DiscussionProof.Create(command, foreign) };
            await Forbidden(client, unregistered);
            Assert.False(Directory.Exists(directory));
            using var key = DiscussionKeyStore.Open(directory, "codex", id);
            var signed = command with { Proof = DiscussionProof.Create(command, key) };
            await Forbidden(client, unregistered);
            await Forbidden(hostRole, signed);
            await Forbidden(client, signed with { Notify = true });
            var stale = command with { SentAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) };
            await Forbidden(client, stale with { Proof = DiscussionProof.Create(stale, key) });
            var proof = await client.AttestDiscussionAsync(signed);
            Assert.True(proof.Verify(signed));
            Assert.True(proof.AttestedBy(host.Token, signed with { Proof = proof }));
            Assert.False(proof.AttestedBy(local.HostToken, signed));
            Assert.False(proof.AttestedBy(host.Token, signed with { SenderProvider = "claude" }));
            Assert.False(proof.AttestedBy(host.Token, signed with { SenderSessionId = Guid.NewGuid().ToString() }));
            Assert.False((proof with { Signature = unregistered.Proof!.Signature }).AttestedBy(host.Token, signed));
            Assert.False((proof with { PublicKey = unregistered.Proof!.PublicKey }).AttestedBy(host.Token, signed));
            await Forbidden(client, signed with { Proof = proof });
            File.WriteAllText(settings.CoordinationConfig, JsonSerializer.Serialize(host with { MachineId = "other-machine" }));
            await Forbidden(client, signed);
        } finally {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static async Task Forbidden(LedgerReadClient client, DiscussionCommand command) {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.AttestDiscussionAsync(command));
            Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        }
    }

    private static int FreePort() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
