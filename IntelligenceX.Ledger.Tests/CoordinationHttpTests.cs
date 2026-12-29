using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Mcp;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationHttpTests {
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ModelUsageIsHostScopedAndReplacesSnapshots() {
        var tokenValue = new string('p', 32);
        var clientValue = new string('q', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new("machine", 1, 1, 4, 4096, ["test"])]),
            Principals = [new("host", "host", tokenValue, ["sample"], "machine"), new("guest", "client", clientValue, ["sample"])]
        }, async (endpoint, settings, token) => {
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            using var host = Client(endpoint, tokenValue);
            using var guest = Client(endpoint, clientValue);
            Assert.Null(Assert.Single((await reader.ModelUsageAsync(7, token)).Machines).Usage);
            var row = new ModelUsageRow(7, "codex", "gpt-test", "high", 1, 1, 10, 4, null, 2, null, 0, 12, 12);
            var report = new ModelUsageSnapshot(DateTimeOffset.UtcNow, 1, 0, 0, false, [row]);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => guest.PublishModelUsageAsync(report, token));
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => host.PublishModelUsageAsync(report with { Rows = [row with { Model = "private text" }] }, token));
            var excessive = report with { Rows = Enumerable.Range(1, 41).Select(i => row with { Model = "gpt-" + i }).ToArray() };
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => host.PublishModelUsageAsync(excessive, token));
            await host.PublishModelUsageAsync(report, token);
            await host.PublishModelUsageAsync(report, token);
            var machine = Assert.Single((await reader.ModelUsageAsync(7, token)).Machines);
            Assert.Equal("machine", machine.Machine);
            Assert.Equal(row, Assert.Single(machine.Usage!.Rows));
            Assert.Empty(Assert.Single((await reader.ModelUsageAsync(1, token)).Machines).Usage!.Rows);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => reader.ModelUsageAsync(2, token));
        });
    }

    [Fact]
    public async Task BlockedAskCanChangeProviderOnceWithoutDuplicatingTheRelease() {
        const string machine = "synthetic-machine";
        var hostToken = new string('h', 32);
        var clientToken = new string('c', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new(machine, 1, 1, 4, 4096, ["test"], AllowedCreateProviders: ["codex", "claude"])]),
            Principals = [new("host", "host", hostToken, ["sample"], machine),
                new("sessions", "client", clientToken, ["sample"], "source")]
        }, async (endpoint, settings, token) => {
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            using var host = Client(endpoint, hostToken);
            using var sender = Client(endpoint, clientToken);
            await host.HostAsync(new(machine, "boot", DateTimeOffset.UtcNow, ["test"], CreatableProviders: ["codex"]) {
                ProviderBlocks = new() { ["claude"] = "signed-out" }
            }, token);
            var ask = new CoordinationAsk("release", "Build the release.", "sample", "main", new('a', 40),
                "claude", "source-thread", machine, "claude", Model: "opus", Effort: "medium");
            var preview = await sender.PreviewAskAsync(ask, token);
            Assert.Equal("provider-signed-out", preview.Blocker?.Code);
            Assert.Null(Assert.Single((await reader.AuthStateAsync(token: token)).Machines).Blocked);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => sender.RecoverAskAsync(ask, token));
            var queued = await sender.AskAsync(ask, token);
            Assert.Equal(queued.Order, (await sender.RecoverAskAsync(ask, token)).Order);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                sender.RecoverAskAsync(ask with { Task = "Different work" }, token));
            Assert.Equal("worker-unavailable", queued.Reason);
            Assert.Contains("claude auth login", queued.Blocker!.Recovery);
            Assert.Equal("codex", Assert.Single(queued.Blocker.AvailableProviders));
            Assert.Equal(1, Assert.Single(Assert.Single((await reader.AuthStateAsync(token: token)).Machines).Blocked!).Count);
            var view = await sender.RequestAsync(ask.Id, token);
            Assert.Contains("claude auth login", Assert.Single(view.Questions!).Text);
            var change = new ProviderReroute("claude", "source-thread", "claude", 0, "codex", "gpt-test", "high");
            await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                sender.RerouteAsync(ask.Id, change with { SessionId = "other" }, token));
            var routed = await sender.RerouteAsync(ask.Id, change, token);
            Assert.Equal(("admitted", "codex", 1L), (routed.State, routed.Provider, routed.Generation));
            Assert.Equal("gpt-test", routed.Request.Helper?.Model);
            Assert.Equal(queued.Request.ReturnTo, routed.Request.ReturnTo);
            Assert.Equal(queued.Request.TaskBrief, routed.Request.TaskBrief);
            Assert.Null(routed.Blocker);
            Assert.Null(Assert.Single((await reader.AuthStateAsync(token: token)).Machines).Blocked);
            Assert.Equal(routed.GrantId, (await sender.RerouteAsync(ask.Id, change, token)).GrantId);
            Assert.Equal(routed.GrantId, (await sender.AskAsync(ask, token)).GrantId);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                sender.RerouteAsync(ask.Id, change with { Model = "other" }, token));
        });
    }

    [Fact]
    public async Task TrayReceivesOnlyFreshScratchTotals() {
        const string machine = "synthetic-machine";
        var hostToken = new string('h', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new(machine, 1, 1, 4, 4096, ["test"])]),
            Principals = [new("host", "host", hostToken, ["sample"], machine)]
        }, async (endpoint, settings, token) => {
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            using var host = Client(endpoint, hostToken);
            var now = DateTimeOffset.UtcNow;
            var summary = new ScratchSummary(now, 2, 1, 1, 0, 1, 4096, 0);
            await host.HostAsync(new(machine, "boot", now.AddSeconds(-1), ["test"]) {
                Scratch = summary with { ObservedAtUtc = now.AddHours(-1) }
            }, token);
            Assert.Null(Assert.Single((await reader.AuthStateAsync(token: token)).Machines).Scratch);
            var ack = await host.HostAsync(new(machine, "boot", now, ["test"]) { Scratch = summary, ClaudeApp = "waiting" }, token);
            Assert.True(ack.AcceptsObservations);
            Assert.True(ack.AcceptsProviderBlocks);
            Assert.Equal("waiting", Assert.Single((await reader.AuthStateAsync(token: token)).Machines).ClaudeApp);
            Assert.True(ack.AcceptsScratch);
            Assert.Equal(summary, Assert.Single((await reader.AuthStateAsync(token: token)).Machines).Scratch);
        });
    }

    [Fact]
    public async Task MachineStatusReportsAgentHeartbeatIndependentlyOfReporter() {
        var machine = new string('m', 128);
        var hostToken = new string('h', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new(machine, 1, 1, 4, 4096, ["test"])]),
            Principals = [new("host", "host", hostToken, ["sample"], machine)]
        }, async (endpoint, settings, token) => {
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            using var host = Client(endpoint, hostToken);
            var prior = await reader.MachineStatusAsync(machine, token);
            Assert.Equal("not-configured", prior.Reporter);
            Assert.Equal("agent-silent", prior.Agent!.State);
            Assert.Null(prior.Agent.CreatableProviders);

            var observed = DateTimeOffset.UtcNow;
            string[] providers = ["codex", "claude", .. Enumerable.Range(0, 62).Select(i => new string('p', 110) + i)];
            var scratch = new ScratchSummary(observed, 3, 0, 0, 0, 1, 123, 0);
            await host.HostAsync(new(machine, "current-boot", observed, ["test"], CreatableProviders: providers) { Scratch = scratch }, token);

            var current = await reader.MachineStatusAsync(machine, token);
            Assert.Equal("not-configured", current.Reporter);
            Assert.Equal("healthy", current.Agent!.State);
            Assert.Equal(observed, current.Agent.ObservedAtUtc);
            Assert.Equal(scratch, current.Agent.Scratch);
            Assert.Contains("codex", current.Agent.CreatableProviders!);
            Assert.True(current.Agent.CreatableProviders!.Length < providers.Length);
            Assert.Equal(providers.Length, current.Agent.CreatableProviderCount);
            using var http = new HttpClient { BaseAddress = new Uri(endpoint) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ReadToken);
            var compact = await http.GetByteArrayAsync("api/ledger/v1/machine-status/" + machine, token);
            Assert.True(compact.Length <= 1024);
            using var unknown = await http.GetAsync("api/ledger/v1/machine-status/no-such-machine", token);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }, (_, state) => {
            state.Hosts[machine] = new(machine, "old-boot", DateTimeOffset.UtcNow.AddMinutes(-10), [], CreatableProviders: ["claude"]);
        });
    }

    [Fact]
    public async Task LongBriefsReachTheTargetHostInBoundedAssignmentPages() {
        var clientToken = new string('c', 32);
        var hostToken = new string('h', 32);
        // 64 KiB of UTF-8. Default JSON escaping expands these instructions to about 192 KiB per assignment.
        var brief = new string('é', 32_768);
        await WithService(new() {
            InitialPolicy = new(1, [new("source", 1, 1, 4, 4096, ["source"]),
                new("target", 16, 16, 32, 32768, ["test"], AllowedCreateProviders: ["codex"])]),
            Principals = [new("source", "client", clientToken, ["sample"], "source"),
                new("target", "host", hostToken, ["sample"], "target")]
        }, async (endpoint, _, token) => {
            using var sender = Client(endpoint, clientToken);
            using var receiver = Client(endpoint, hostToken);
            var tools = new AskTools(sender);
            var accepted = await tools.Ask(brief, id: "long-12", project: "sample", branch: "main", commit: new('a', 40),
                machine: "target", provider: "codex", capability: "test", sessionId: "source-chat", sessionProvider: "codex", token: token);
            Assert.Equal(brief, accepted.Request.TaskBrief);

            var received = new List<string>();
            long after = 0;
            for (var pageNumber = 0; pageNumber < 4; pageNumber++) {
                var page = await receiver.AssignedAsync(token, after);
                Assert.NotEmpty(page.Items);
                foreach (var item in page.Items) {
                    Assert.Equal(brief, item.Request.TaskBrief);
                    received.Add(item.Request.Id);
                }
                if (pageNumber == 0) Assert.NotNull(page.NextOrder);
                if (page.NextOrder is not { } cursor) break;
                Assert.True(cursor > after);
                after = cursor;
            }
            Assert.Equal(Enumerable.Range(0, 13).Select(index => $"long-{index:D2}"), received);
        }, (_, state) => {
            var now = DateTimeOffset.UtcNow;
            var engine = new CoordinationEngine(state, now);
            engine.ObserveHost(new("target", "target-boot", now, ["test"], CreatableProviders: ["codex"]),
                new("target", "host", "unused", ["sample"], "target"));
            var sender = new CoordinationPrincipal("source", "client", "unused", ["sample"], "source");
            for (var index = 0; index < 12; index++) {
                engine.Ask(new($"long-{index:D2}", brief, "sample", "main", new('a', 40), "codex", "source-chat",
                    "target", "codex", Capability: "test"), sender);
            }
        });
    }

    [Fact]
    public async Task OfflineLongBriefArchiveImportsWithItsAnsweredQuestionsAndRetries() {
        const string id = "offline-long";
        var hostToken = new string('h', 32);
        var clientToken = new string('c', 32);
        var now = DateTimeOffset.UtcNow;
        var brief = new string('&', 65_536);
        var exchange = new string('&', 8192);
        var request = new CoordinationRequest(id, "ask-" + id, "help", "test", "target", null, new(AgentSlots: 1),
            new("sample", "main", new('a', 40), null, "ask", "ask"), [], 1, "ask", "codex", TaskBrief: brief);
        var work = new CoordinationWork(request, "sender", 1, "cancelled", now, Machine: "target") { Origin = "ask" };
        var questions = Enumerable.Range(1, 8).Select(number => new CoordinationQuestion(id, work.Generation, number,
            "question", exchange, now, "resumed", exchange, now)).ToArray();
        var entry = new CoordinationArchiveEntry(id, now, work, null, null, null, null, questions, [], null);
        var import = new CoordinationImport(JsonSerializer.SerializeToElement(entry, LedgerJson.Options), null);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(import, LedgerReadJson.Default.CoordinationImport).Length > 1024 * 1024);
        await WithService(new() {
            InitialPolicy = new(1, [new("target", 1, 1, 4, 4096, ["test"])]),
            Principals = [new("target", "host", hostToken, ["sample"], "target"), new("sender", "client", clientToken, ["sample"])]
        }, async (endpoint, _, token) => {
            using var host = Client(endpoint, hostToken);
            using var sender = Client(endpoint, clientToken);
            await host.ImportAsync(import, token);
            await host.ImportAsync(import, token);
            var retained = await sender.RequestAsync(id, token);
            Assert.Equal(brief, retained.Work.Request.TaskBrief);
            Assert.Equal(questions, retained.Questions);
        });
    }

    [Fact]
    public async Task RequestDetailReadsAFullEscapedQuestionHistoryOverTheOrdinaryResponseLimit() {
        const string id = "long-detail";
        var clientToken = new string('c', 32);
        var now = DateTimeOffset.UtcNow;
        var brief = new string('&', 65_536);
        var exchange = new string('&', 8192);
        var questions = Enumerable.Range(1, 64).Select(number => new CoordinationQuestion(id, 1, number,
            "question", exchange, now, "resumed", exchange, now)).ToArray();
        await WithService(new() {
            InitialPolicy = new(1, [new("target", 1, 1, 4, 4096, ["test"], AllowedCreateProviders: ["codex"])]) {
                Ask = new AskPolicy { MaximumQuestions = 64 }
            },
            Principals = [new("sender", "client", clientToken, ["sample"], "target")]
        }, async (endpoint, _, token) => {
            using var sender = Client(endpoint, clientToken);
            var detail = await sender.RequestAsync(id, token);
            Assert.Equal(brief, detail.Work.Request.TaskBrief);
            Assert.Equal(questions, detail.Questions);
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(detail, LedgerJson.Options).Length > LedgerJson.MaximumResponseBytes);
        }, (engine, state) => {
            var sender = new CoordinationPrincipal("sender", "client", "unused", ["sample"], "target");
            engine.Ask(new(id, brief, "sample", "main", new('a', 40), "codex", "requester", "target", "codex"), sender);
            foreach (var question in questions) state.Questions.Add($"{id}#{question.Number}", question);
        });
    }

    [Theory]
    [InlineData(180_000)]
    [InlineData(400_000)]
    public async Task APreviouslyAcceptedLargeAssignmentGetsItsOwnPageWithAContinuation(int addressLength) {
        var tokenValue = new string('h', 32);
        var address = new string('&', addressLength);
        var now = DateTimeOffset.UtcNow;
        var candidate = new WorkCheckpoint("sample", "main", new('a', 40), null, "checkpoint", "build");
        var recipient = new CoordinationReturnBinding("sender", "target", "claude", "chat", candidate);
        await WithService(new() {
            InitialPolicy = new(1, [new("target", 2, 1, 4, 4096, ["test"])]),
            Principals = [new("target", "host", tokenValue, ["sample"], "target")]
        }, async (endpoint, _, token) => {
            using var host = Client(endpoint, tokenValue);
            var first = await host.AssignedAsync(token);
            Assert.Equal(address, Assert.Single(first.Items).Request.ReturnTo!.Address);
            Assert.Equal(1, first.NextOrder);
            var last = await host.AssignedAsync(token, first.NextOrder!.Value);
            Assert.Equal("second", Assert.Single(last.Items).Request.Id);
            Assert.Null(last.NextOrder);
        }, (_, state) => {
            var first = new CoordinationRequest("first", "goal", "help", "test", "target", "worker", new(AgentSlots: 1),
                candidate, [], 1, "authorization", ReturnTo: recipient with { Address = address });
            var second = first with { Id = "second", ReturnTo = recipient };
            state.Work.Add("first", new(first, "client", 1, "admitted", now, Machine: "target"));
            state.Work.Add("second", new(second, "client", 2, "admitted", now, Machine: "target"));
        });
    }

    [Fact]
    public async Task RepositoryAliasResolvesToTheConfiguredProjectWithoutExtendingClientScope() {
        var allowedToken = new string('a', 32);
        var deniedToken = new string('b', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["test"])]),
            Principals = [new("allowed", "client", allowedToken, ["OfficeIMO"]),
                new("unrelated", "client", deniedToken, ["officeimo-excel"])]
        }, async (endpoint, _, token) => {
            using var allow = Client(endpoint, allowedToken);
            using var deny = Client(endpoint, deniedToken);
            await allow.CoordinationStatusAsync("evotecit/officeimo", token);
            var otherOrg = await Assert.ThrowsAsync<HttpRequestException>(() => allow.CoordinationStatusAsync("AnotherOrg/OfficeIMO", token));
            var otherProject = await Assert.ThrowsAsync<HttpRequestException>(() => deny.CoordinationStatusAsync("EvotecIT/OfficeIMO", token));
            Assert.Equal(HttpStatusCode.Conflict, otherOrg.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, otherProject.StatusCode);
        }, prepare: settings => {
            var configured = settings with { CoordinationRepositoryProjects = new() { ["EvotecIT/OfficeIMO"] = "OfficeIMO" } };
            File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"), JsonSerializer.Serialize(configured, Json));
        });
    }

    [Fact]
    public async Task CancellationRoundTripsThroughRealHttpAndTypedClientWithExplicitGeneration() {
        var clientToken = new string('c', 32);
        var hostToken = new string('h', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["reservation"])]),
            Principals = [new("requester", "client", clientToken, ["sample"]),
                new("host", "host", hostToken, [], "synthetic-machine")]
        }, async (endpoint, settings, token) => {
            using var client = Client(endpoint, clientToken);
            var goal = await client.SetGoalAsync(new(new("synthetic-goal", "", 0, false, false, "authorization", ["accepted"]), 0), token);
            var request = new CoordinationRequest("obsolete", goal.Id, "build", "reservation", "synthetic-machine", null,
                new(BuildSlots: 1), new("sample", "feature/sample", new('a', 40), null, "checkpoint", "validate"),
                [], goal.ControlRevision, "authorization");
            Assert.Equal("queued", (await client.SubmitAsync(request, true, token)).State);
            using var http = new HttpClient { BaseAddress = new(endpoint) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.WriteToken);
            using (var denied = await http.PostAsJsonAsync("api/coordination/v1/requests/obsolete/cancel",
                new CoordinationCancellation(0, "obsolete-source"), Json, token))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientToken);
            foreach (var body in new[] { "{\"reasonRef\":\"obsolete-source\"}",
                "{\"expectedGeneration\":0}", "{\"expectedGeneration\":0,\"reasonRef\":\"obsolete-source\",\"extra\":true}" }) {
                using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                using var malformed = await http.PostAsync("api/coordination/v1/requests/obsolete/cancel", content, token);
                Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            }
            var command = new CoordinationCancellation(0, "obsolete-source");
            var cancelled = await client.CancelAsync("obsolete", command, token);
            Assert.Equal("cancelled", cancelled.State);
            Assert.Equal(command.ReasonRef, cancelled.Reason);
            Assert.Equal(JsonSerializer.Serialize(request, Json), JsonSerializer.Serialize(cancelled.Request, Json));
            using (var replay = await http.PostAsJsonAsync("api/coordination/v1/requests/obsolete/cancel", command, Json, token)) {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                var json = await replay.Content.ReadFromJsonAsync<JsonElement>(Json, token);
                Assert.Equal(0, json.GetProperty("generation").GetInt64());
                Assert.Equal("obsolete-source", json.GetProperty("reason").GetString());
                Assert.True(json.GetProperty("stages").TryGetProperty("cancellation-accepted", out _));
                Assert.Equal(JsonValueKind.Null, json.GetProperty("resultRef").ValueKind);
            }
            var view = await client.RequestAsync("obsolete", token);
            Assert.Null(view.Attempt);
            Assert.Null(view.Result);
            Assert.Null(view.Retirement);
            Assert.Equal("cancelled", view.Work.State);
            var result = JsonSerializer.SerializeToElement(await new CoordinationTools(client).Result("obsolete", token), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            Assert.Equal("cancelled", result.GetProperty("state").GetString());
            Assert.Equal("obsolete-source", result.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("result").ValueKind);
            using var conflict = await http.PostAsJsonAsync("api/coordination/v1/requests/obsolete/cancel",
                command with { ReasonRef = "changed-reason" }, Json, token);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var error = await conflict.Content.ReadFromJsonAsync<JsonElement>(Json, token);
            Assert.Equal("cancellation-receipt-conflict", error.GetProperty("error").GetString());

            // A build can fail with an external result reference and no readable helper artifact.
            using var host = Client(endpoint, hostToken);
            await host.HostAsync(new("synthetic-machine", "host-boot", DateTimeOffset.UtcNow, ["reservation"]), token);
            var build = await client.SubmitAsync(request with { Id = "failed-build" }, true, token);
            await host.ReceiptAsync(build.Request.Id, "terminal",
                new(build.GrantId!, build.Generation, "host-boot", "failed-execution",
                    ResultRef: "external-build-log", Succeeded: false, ExclusionVerified: true), token);
            result = JsonSerializer.SerializeToElement(await new CoordinationTools(client).Result(build.Request.Id, token), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            Assert.Equal("failed", result.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("result").ValueKind);
        });
    }

    [Fact]
    public async Task McpLookupsNameMissingFieldsAndDoNotMaskAuthenticationFailures() {
        var clientToken = new string('c', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["reservation"])]),
            Principals = [new("requester", "client", clientToken, ["sample"])]
        }, async (endpoint, settings, token) => {
            using var client = Client(endpoint, clientToken);
            using var reader = new LedgerReadClient(new() { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            var coordination = new CoordinationTools(client);
            var ask = new AskTools(client);
            var ledger = new LedgerTools(reader);
            const string shared = "example/sample";
            var brief = JsonSerializer.SerializeToElement(await ledger.Brief(shared, token: token), Json);
            Assert.Equal("ambiguous", brief.GetProperty("knowledge").GetProperty("state").GetString());
            var absent = JsonSerializer.SerializeToElement(await ledger.Brief("example/absent", token: token), Json);
            Assert.Equal("not-enrolled", absent.GetProperty("knowledge").GetProperty("state").GetString());
            foreach (var lookup in new[] { await ledger.ProjectContext(shared, cancellationToken: token),
                         await ledger.KnowledgeSearch(shared, "term", token) }) {
                var response = JsonSerializer.SerializeToElement(lookup, Json);
                Assert.Equal("ambiguous", response.GetProperty("state").GetString());
                Assert.Contains("project_context", response.GetProperty("next").GetString());
            }
            Assert.Equal("sample", (await reader.ProjectAsync("sample", token: token)).Id);
            const string missing = "missing-id";

            var result = JsonSerializer.SerializeToElement(await coordination.Result(missing, token), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            Assert.Equal("not-found", result.GetProperty("state").GetString());
            Assert.Equal("requestId", result.GetProperty("field").GetString());
            Assert.Equal(missing, result.GetProperty("requestId").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("result").ValueKind);

            (string Field, object Response)[] lookups = [
                ("requestId", await coordination.RequestStatus(missing, token)),
                ("goalId", await coordination.GoalStatus(missing, token)),
                ("requestId", await ask.Usage(requestId: missing, token: token)),
                ("id", await ask.WakeStatus(missing, token)),
                ("id", await ask.PullRequestWatchStatus(missing, token)),
                ("id", await new ThreadMessageTools(client).Status(missing, token)),
                ("id", await ledger.MachineStatus(missing, token)),
                ("itemId", await ledger.WorkItem(missing, token)),
                ("project", await ledger.ProjectContext(missing, cancellationToken: token)),
                ("project", await ledger.KnowledgeSearch(missing, "term", token))
            ];
            foreach (var (field, response) in lookups) {
                var json = JsonSerializer.SerializeToElement(response, Json);
                Assert.Equal(field, json.GetProperty("field").GetString());
                Assert.Equal("not-found", json.GetProperty("state").GetString());
                Assert.Equal(missing, json.GetProperty("id").GetString());
            }

            using var refused = Client(endpoint, new string('x', 32));
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => new CoordinationTools(refused).Result(missing, token));
            Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        }, prepare: settings => {
            var catalog = Path.Combine(settings.DataDirectory, "catalog.json");
            File.WriteAllText(catalog, JsonSerializer.Serialize(new Context.ProjectCatalog {
                ObservedAtUtc = DateTimeOffset.UtcNow,
                Projects = [new() { Id = "sample", Name = "Sample", Repository = "example/sample" },
                    new() { Id = "component", Name = "Component", Repository = "Example/Sample.git" }]
            }, Json));
            File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"),
                JsonSerializer.Serialize(settings with { ProjectCatalogPath = catalog }, Json));
        });
    }

    [Fact]
    public async Task RealApiSeparatesCredentialsAndPreviewsWithoutAdmittingReservations() {
        var clientToken = new string('c', 32); var hostToken = new string('h', 32);
        await WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 2, 1, 4, 4096, ["reservation"])]),
            Principals = [new("requester", "client", clientToken, ["sample"]), new("observer", "host", hostToken, [], "synthetic-machine")]
        }, async (endpoint, settings, token) => {
            using var http = new HttpClient { BaseAddress = new(endpoint) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.WriteToken);
            using (var denied = await http.GetAsync("api/coordination/v1/requests", token))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using var client = Client(endpoint, clientToken);
            var goal = await client.SetGoalAsync(new(new("synthetic-goal", "", 0, false, false, "authorization", ["accepted-result"]), 0), token);
            Assert.Equal(1, goal.Revision);
            using var observer = Client(endpoint, hostToken);
            await observer.HostAsync(new("synthetic-machine", "synthetic-boot", DateTimeOffset.UtcNow, ["reservation"]), token);
            var request = new CoordinationRequest("synthetic-request", goal.Id, "build", "reservation", null, null,
                new(BuildSlots: 1, CpuUnits: 4), new("sample", "feature/sample", new string('a', 40), null, "checkpoint", "existing-tools"),
                [], goal.Revision, "authorization");
            Assert.Equal("admitted", (await client.SubmitAsync(request, false, token)).State);
            Assert.Empty((await client.CoordinationStatusAsync("sample", token)).Counts);
            var admitted = await client.SubmitAsync(request, true, token);
            Assert.Equal("admitted", admitted.State);
            Assert.Equal(admitted.GrantId, (await client.SubmitAsync(request, true, token)).GrantId);
            Assert.Equal(1, (await client.CoordinationStatusAsync("sample", token)).Counts["admitted"]);
            Assert.Null(admitted.ExecutionId);
            Assert.False(admitted.Stages!.ContainsKey("started"));
            using (var denied = await http.PostAsJsonAsync("api/coordination/v1/requests", request, Json, token))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientToken);
            using (var denied = await http.GetAsync("api/coordination/v1/summary?project=other-project", token))
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            using (var denied = await http.PostAsJsonAsync("api/coordination/v1/policy", new CoordinationPolicyCommand(
                new(2, [new("synthetic-machine", 100, 100, 100, 4096, ["reservation"])]), 1), Json, token))
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        });
    }

    [Fact]
    public async Task CrossHostHelpReturnsToItsRequesterAndRetiresIndependentlyWithoutAckTurn() {
        var requesterToken = new string('c', 32); var sourceToken = new string('s', 32);
        var targetToken = new string('t', 32); var otherToken = new string('o', 32);
        await WithService(new() {
            InitialPolicy = new(1, [
                new("source-host", 2, 1, 4, 4096, ["review"]),
                new("target-host", 2, 1, 4, 4096, ["platform-help"], AllowedCreateProviders: ["provider-a"]) ]),
            Principals = [
                new("requester", "client", requesterToken, ["sample"], "source-host", "requester-worker"),
                new("source", "host", sourceToken, [], "source-host"),
                new("target", "host", targetToken, [], "target-host"),
                new("operator", "operator", new('p', 32), ["sample"]),
                new("other-requester", "client", otherToken, ["sample"], "source-host", "other-worker") ]
        }, async (endpoint, _, token) => {
            using var requester = Client(endpoint, requesterToken);
            using var source = Client(endpoint, sourceToken);
            using var target = Client(endpoint, targetToken);
            using var other = Client(endpoint, otherToken);
            using var control = Client(endpoint, new('p', 32));
            var candidate = new WorkCheckpoint("sample", "feature/sample", new('a', 40), null, "checkpoint", "validate");
            var goal = await requester.SetGoalAsync(new(new("task", "", 0, false, false, "authorization", ["result", "retirement"]), 0), token);
            var now = DateTimeOffset.UtcNow;
            await source.HostAsync(new("source-host", "source-boot", now, ["review"]), token);
            await target.HostAsync(new("target-host", "target-boot", now, ["platform-help"]), token);
            await source.WorkerAsync(new("requester-worker", "source-host", "provider-a", true, null, now,
                "requester-session", "requester-workspace", candidate, "source-boot"), token);
            await target.WorkerAsync(new("helper-worker", "target-host", "provider-a", true, null, now,
                "helper-session", "helper-workspace", candidate, "target-boot", TemporaryWorker: true), token);
            var request = new CoordinationRequest("help", goal.Id, "help", "platform-help", null, null,
                new(AgentSlots: 1, CpuUnits: 2), candidate, [], goal.Revision, "authorization", "provider-a", false,
                new("requester-worker", "source-host", "provider-a", "requester-session", candidate));
            var work = await requester.SubmitAsync(request, true, token);
            Assert.Equal("target-host", work.Machine);
            Assert.Equal("helper-worker", work.Assignee);
            var binding = new CoordinationSessionBinding(work.Request.Id, work.Generation, work.GrantId!, work.Assignee!,
                work.Machine!, "provider-a", "helper-session", "helper-workspace", candidate);
            Assert.Equal(binding, await target.BindSessionAsync(binding, token));
            var execution = new ExecutionReceipt(work.GrantId!, work.Generation, "target-boot", "helper-execution");
            await target.ReceiptAsync("help", "submitted", execution, token);
            await target.ReceiptAsync("help", "started", execution, token);
            var requestTools = new CoordinationTools(requester);
            var activeResult = JsonSerializer.SerializeToElement(await requestTools.Result("help", token), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            Assert.Equal("help", activeResult.GetProperty("requestId").GetString());
            Assert.Equal("started", activeResult.GetProperty("state").GetString());
            Assert.Equal(work.Generation, activeResult.GetProperty("generation").GetInt64());
            Assert.Equal(JsonValueKind.Null, activeResult.GetProperty("result").ValueKind);
            Assert.Contains("No polling is needed", activeResult.GetProperty("next").GetString());
            const string answer = "The platform check passed. The sample command preserves its expected output.";
            var upload = new CoordinationArtifactCommand(work.Generation, work.GrantId!, "target-boot", answer);
            var artifact = await target.PublishResultAsync("help", upload, token);
            Assert.Equal(answer, artifact.Content);
            Assert.Equal(artifact, await target.PublishResultAsync("help", upload, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => source.PublishResultAsync("help", upload, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => target.PublishResultAsync("help", upload with { Generation = work.Generation + 1 }, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => target.PublishResultAsync("help", upload with { Content = "Changed answer" }, token));
            await target.ReceiptAsync("help", "terminal", execution with {
                ResultRef = artifact.ResultRef, Succeeded = true, ExclusionVerified = true }, token);

            Assert.Equal(artifact.ResultRef, Assert.Single((await source.ResultsAsync(token)).Items).ResultRef);
            Assert.Equal(artifact, await requester.ResultContentAsync("help", token));
            Assert.Equal(artifact, await source.ResultContentAsync("help", token));
            Assert.Equal(artifact with { WorkState = "succeeded" }, await source.DeliveryResultContentAsync("help", token));
            await Assert.ThrowsAsync<HttpRequestException>(() => other.ResultContentAsync("help", token));
            var invisible = JsonSerializer.SerializeToElement(await new CoordinationTools(other).Result("help", token), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            Assert.Equal("not-found", invisible.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, invisible.GetProperty("result").ValueKind);
            Assert.Empty((await source.AssignedAsync(token)).Items);
            Assert.Empty((await other.ResultsAsync(token)).Items);
            var returned = await requester.RequestAsync("help", token);
            Assert.Equal("succeeded", returned.Work.State);
            Assert.Equal("intent", returned.Result!.State);
            Assert.NotNull(returned.Retirement);
            var paused = await control.SetGoalAsync(new(goal with { Paused = true }, goal.Revision), token);
            var resumed = await control.SetGoalAsync(new(paused with { Paused = false }, paused.Revision), token);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => source.BeginResultAsync("help", new(work.Generation, "stale-control-attempt"), token));
            var authorization = new CoordinationReauthorization("help", work.Generation, goal.ControlRevision, resumed.ControlRevision, "explicit-resume");
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => requester.ReauthorizeAsync(authorization, token));
            await control.ReauthorizeAsync(authorization, token);
            goal = resumed;
            await source.BeginResultAsync("help", new(work.Generation, "return-attempt"), token);
            await source.ResultReceiptAsync("help", new(work.Generation,
                new("return-attempt", "submitted", "native-return-receipt")), token);
            Assert.Equal("submitted", (await requester.RequestAsync("help", token)).Result!.State);
            Assert.Null((await requester.RequestAsync("help", token)).Result!.ConsumedAtUtc);

            foreach (var stage in new[] { "source-preserved", "descendants-resolved", "processes-released" })
                await target.RetireAsync(new(binding, stage, "proof-" + stage, Dirty: false, Unpublished: false), token);
            await target.RetireAsync(new(binding, "waiting", "protected-checkout-proof", WaitingOn: "protected-primary"), token);
            Assert.Equal("protected-primary", (await requester.RequestAsync("help", token)).Retirement!.WaitingOn);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => other.RemoveWorkspaceAsync("help", token));
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => new CoordinationTools(requester).DeleteWorkspace("help", token: token));
            var removal = await new CoordinationTools(requester).DeleteWorkspace("help", apply: true, token);
            Assert.NotNull(removal.ApprovedAtUtc);
            Assert.Equal(removal.ApprovedAtUtc, (await requester.RequestAsync("help", token)).Retirement!.ApprovedAtUtc);
            Assert.True((await target.RetirementsAsync(token)).Items.Single().Evidence.ContainsKey(CoordinationRetirement.RemovalRequested));
            Assert.Equal(0, (await requester.CoordinationStatusAsync("sample", token)).Machines.Single(m => m.Id == "target-host").Used.AgentSlots);
            await target.RetireAsync(new(binding, "resume", "workspace-release-event", WaitingOn: "protected-primary"), token);
            foreach (var stage in new[] { "archived", "workspace-released", "verified" })
                await target.RetireAsync(new(binding, stage, "proof-" + stage, Dirty: false, Unpublished: false), token);
            Assert.Empty((await target.RetirementsAsync(token)).Items);
            Assert.NotNull((await requester.RequestAsync("help", token)).Retirement!.CompletedAtUtc);
            Assert.Null((await requester.RequestAsync("help", token)).Result!.ConsumedAtUtc);

            var consumed = await requester.ConsumeResultAsync("help", new(work.Generation, artifact.ResultRef, candidate), token);
            Assert.NotNull(consumed.ConsumedAtUtc);
            Assert.Empty((await source.ResultsAsync(token)).Items);
            Assert.True((await requester.SetGoalAsync(new(goal with { ResultRef = artifact.ResultRef, Accepted = true }, goal.Revision), token)).Accepted);

            // A new creation grant survives a reboot as occupied until this exact
            // authenticated exclusion proves no native helper was created.
            await target.HostAsync(new("target-host", "target-boot", DateTimeOffset.UtcNow, ["platform-help"], CreatableProviders: ["provider-a"]), token);
            var recoveryGoal = await requester.SetGoalAsync(new(new("recovery-task", "", 0, false, false, "authorization", ["reconcile"]), 0), token);
            var pending = await requester.SubmitAsync(request with { Id = "creation-recovery", GoalId = recoveryGoal.Id, ReadOnly = true }, true, token);
            Assert.Equal("worker-creation-required", pending.Reason);
            Assert.Null(pending.Assignee);
            await target.HostAsync(new("target-host", "new-boot", DateTimeOffset.UtcNow, ["platform-help"], CreatableProviders: ["provider-a"]), token);
            Assert.Equal("reconcile", (await requester.RequestAsync(pending.Request.Id, token)).Work.State);
            var failureAnswer = await target.PublishResultAsync(pending.Request.Id,
                new(pending.Generation, pending.GrantId!, "new-boot", "No native helper was created; the old reservation was reconciled after reboot."), token);
            var proof = new CoordinationReconciliation(pending.Request.Id, pending.Generation, pending.GrantId!,
                "target-boot", "new-boot", DateTimeOffset.UtcNow, "never-created", "qualified-negative-observation", failureAnswer.ResultRef, true);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => source.ReconcileAsync(proof, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => target.ReconcileAsync(proof with { Generation = pending.Generation + 1 }, token));
            Assert.Equal("cancelled", (await target.ReconcileAsync(proof, token)).State);
            Assert.Equal(failureAnswer, await requester.ResultContentAsync(pending.Request.Id, token));
            Assert.Equal(0, (await requester.CoordinationStatusAsync("sample", token)).Machines.Single(m => m.Id == "target-host").Used.AgentSlots);

            await source.WorkerAsync(new("other-worker", "source-host", "provider-a", true, null, DateTimeOffset.UtcNow,
                "other-session", "other-workspace", candidate, "source-boot"), token);
            var isolatedGoal = await other.SetGoalAsync(new(new("isolated-task", "", 0, false, false, "authorization", ["own-answer"]), 0), token);
            await target.WorkerAsync(new("isolated-worker", "target-host", "provider-a", true, null, DateTimeOffset.UtcNow,
                "isolated-session", "isolated-workspace", candidate, "new-boot", TemporaryWorker: true), token);
            var isolated = await other.SubmitAsync(request with { Id = "isolated-help", GoalId = isolatedGoal.Id, ReadOnly = true,
                ReturnTo = new("other-worker", "source-host", "provider-a", "other-session", candidate) }, true, token);
            var isolatedBinding = new CoordinationSessionBinding(isolated.Request.Id, isolated.Generation, isolated.GrantId!, isolated.Assignee!,
                "target-host", "provider-a", "isolated-session", "isolated-workspace", candidate);
            await target.BindSessionAsync(isolatedBinding, token);
            var isolatedExecution = new ExecutionReceipt(isolated.GrantId!, isolated.Generation, "new-boot", "isolated-execution");
            await target.ReceiptAsync(isolated.Request.Id, "submitted", isolatedExecution, token);
            await target.ReceiptAsync(isolated.Request.Id, "started", isolatedExecution, token);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => target.ReceiptAsync(isolated.Request.Id, "terminal",
                isolatedExecution with { ResultRef = artifact.ResultRef, Succeeded = true, ExclusionVerified = true }, token));
            Assert.Equal("started", (await other.RequestAsync(isolated.Request.Id, token)).Work.State);
            await Assert.ThrowsAsync<HttpRequestException>(() => other.ResultContentAsync(isolated.Request.Id, token));
            await Assert.ThrowsAsync<HttpRequestException>(() => other.ResultContentAsync("help", token));
            var ownAnswer = await target.PublishResultAsync(isolated.Request.Id,
                new(isolated.Generation, isolated.GrantId!, "new-boot", "This answer belongs to the isolated request."), token);
            await target.ReceiptAsync(isolated.Request.Id, "terminal", isolatedExecution with {
                ResultRef = ownAnswer.ResultRef, Succeeded = true, ExclusionVerified = true }, token);
            Assert.Equal(ownAnswer, await other.ResultContentAsync(isolated.Request.Id, token));
        });
    }

    [Theory]
    [InlineData("admitted", true)]
    [InlineData("admitted", false)]
    [InlineData("reconcile", true)]
    [InlineData("submitted", true)]
    public async Task VerifiedTerminalResultPreservesIndependentSubmissionStagesThroughHttp(string priorState, bool succeeded) {
        var requesterToken = new string('c', 32);
        var sourceToken = new string('s', 32);
        var helperToken = new string('h', 32);
        await WithService(new() {
            InitialPolicy = CoordinationLifecycleTests.Policy,
            Principals = [CoordinationLifecycleTests.Requester with { Token = requesterToken },
                CoordinationLifecycleTests.SourceHost with { Token = sourceToken },
                CoordinationLifecycleTests.HelperHost with { Token = helperToken }]
        }, async (endpoint, _, token) => {
            using var requester = Client(endpoint, requesterToken);
            using var source = Client(endpoint, sourceToken);
            using var helper = Client(endpoint, helperToken);
            async Task Rejected(Func<Task> command, string expected) =>
                Assert.Equal(expected, (await Assert.ThrowsAsync<CoordinationCommandRejectedException>(command)).ErrorCode);

            var observed = DateTimeOffset.UtcNow;
            var candidate = CoordinationLifecycleTests.Candidate;
            await source.HostAsync(new("source-host", "boot", observed, ["review"]), token);
            await helper.HostAsync(new("helper-host", "boot", observed, ["platform-help", "review"]), token);
            await source.WorkerAsync(CoordinationLifecycleTests.RequesterWorker with { ObservedAtUtc = observed }, token);
            await helper.WorkerAsync(new("helper-worker", "helper-host", "provider-a", true, null, observed,
                "helper-session", "helper-workspace", candidate, "boot", TemporaryWorker: true), token);
            var goal = await requester.SetGoalAsync(new(new("task", "", 0, false, false, "authorization", ["answer"]), 0), token);
            var work = await requester.SubmitAsync(CoordinationLifecycleTests.Help() with {
                Kind = "review", Capability = "review", ReadOnly = true,
                MachineId = "helper-host", WorkerId = "helper-worker"
            }, true, token);
            Assert.Equal("admitted", work.State);
            Assert.Null(work.ExecutionId);
            var upload = new CoordinationArtifactCommand(work.Generation, work.GrantId!, "boot",
                "The exact candidate was reviewed. The answer survived an unknown submission receipt.");
            var terminal = new ExecutionReceipt(work.GrantId!, work.Generation, "boot", "verified-execution",
                "result-" + new string('0', 64), succeeded, ExclusionVerified: true);
            await Rejected(() => helper.PublishResultAsync("help", upload, token), "result-content-owner-conflict");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal, token), "native-binding-required");
            var binding = new CoordinationSessionBinding("help", work.Generation, work.GrantId!, work.Assignee!,
                "helper-host", "provider-a", "helper-session", "helper-workspace", candidate);
            await helper.BindSessionAsync(binding, token);
            if (priorState == "submitted")
                await helper.ReceiptAsync("help", "submitted", terminal with { ResultRef = null, Succeeded = null, ExclusionVerified = false }, token);
            if (priorState == "reconcile")
                await requester.SetGoalAsync(new(goal with { Paused = true }, goal.Revision), token);

            await Rejected(() => source.PublishResultAsync("help", upload, token), "result-content-owner-conflict");
            await Rejected(() => helper.PublishResultAsync("help", upload with { Generation = work.Generation + 1 }, token), "result-content-owner-conflict");
            await Rejected(() => helper.PublishResultAsync("help", upload with { GrantId = "other-grant" }, token), "result-content-owner-conflict");
            await Rejected(() => helper.PublishResultAsync("help", upload with { BootId = "other-boot" }, token), "result-content-owner-conflict");
            await Rejected(() => source.ReceiptAsync("help", "terminal", terminal, token), "stale-or-foreign-grant");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { Generation = work.Generation + 1 }, token), "stale-or-foreign-grant");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { GrantId = "other-grant" }, token), "stale-or-foreign-grant");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { BootId = "other-boot" }, token), "stale-or-foreign-grant");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { ExclusionVerified = false }, token), "terminal-exclusion-required");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { Succeeded = null }, token), "terminal-exclusion-required");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { ResultRef = null }, token), "terminal-exclusion-required");
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal, token), "result-content-required");
            var pending = await requester.RequestAsync("help", token);
            Assert.Equal(priorState, pending.Work.State);
            Assert.Equal(priorState == "submitted" ? terminal.ExecutionId : null, pending.Work.ExecutionId);
            Assert.Null(pending.Result);
            Assert.Null(pending.Retirement);

            var artifact = await helper.PublishResultAsync("help", upload, token);
            Assert.Equal(upload.Content, artifact.Content);
            Assert.Equal(artifact, await helper.PublishResultAsync("help", upload, token));
            terminal = terminal with { ResultRef = artifact.ResultRef };
            if (priorState == "submitted")
                await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { ExecutionId = "other-execution" }, token), "execution-identity-conflict");
            var completed = await helper.ReceiptAsync("help", "terminal", terminal, token);
            Assert.Equal(succeeded ? "succeeded" : "failed", completed.State);
            Assert.Equal(terminal.ExecutionId, completed.ExecutionId);
            Assert.Equal(work.Generation, completed.Generation);
            Assert.Equal(work.GrantId, completed.GrantId);
            Assert.Equal(priorState == "submitted", completed.Stages!.ContainsKey("submitted"));
            Assert.False(completed.Stages.ContainsKey("started"));
            Assert.True(completed.Stages.ContainsKey("terminal"));
            Assert.Null(completed.RenewByUtc);
            Assert.Equal(artifact, await requester.ResultContentAsync("help", token));
            var mcpResult = Assert.IsType<CoordinationArtifact>(await new CoordinationTools(requester).Result("help", token));
            Assert.Equal(succeeded ? artifact : artifact with { WorkState = "failed" }, mcpResult);
            var returned = await requester.RequestAsync("help", token);
            Assert.Equal(terminal.ExecutionId, returned.Work.ExecutionId);
            Assert.Equal(binding, returned.Attempt);
            Assert.Equal(artifact.ResultRef, returned.Result!.ResultRef);
            Assert.Equal("intent", returned.Result.State);
            Assert.Null(returned.Result.AttemptId);
            Assert.Null(returned.Result.ConsumedAtUtc);
            Assert.Equal(binding, returned.Retirement!.Binding);
            Assert.Empty(returned.Retirement.Evidence);
            await helper.ReceiptAsync("help", "terminal", terminal, token);
            await Rejected(() => helper.ReceiptAsync("help", "terminal", terminal with { ExecutionId = "other-execution" }, token), "execution-identity-conflict");
            var retained = await requester.RequestAsync("help", token);
            Assert.Equal(priorState == "submitted", retained.Work.Stages!.ContainsKey("submitted"));
            Assert.False(retained.Work.Stages.ContainsKey("started"));
            Assert.Empty((await helper.AssignedAsync(token)).Items);
        });
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("boot")]
    [InlineData("stop")]
    public async Task UnboundNamedAssignmentStagesContentAndRecoversExactBindingThroughHttp(string interruption) {
        var requesterToken = new string('c', 32);
        var sourceToken = new string('s', 32);
        var helperToken = new string('h', 32);
        await WithService(new() {
            InitialPolicy = CoordinationLifecycleTests.Policy with { GrantSeconds = interruption == "expiry" ? 15 : 120 },
            Principals = [CoordinationLifecycleTests.Requester with { Token = requesterToken },
                CoordinationLifecycleTests.SourceHost with { Token = sourceToken },
                CoordinationLifecycleTests.HelperHost with { Token = helperToken }]
        }, async (endpoint, _, token) => {
            using var requester = Client(endpoint, requesterToken);
            using var source = Client(endpoint, sourceToken);
            using var helper = Client(endpoint, helperToken);
            using var http = new HttpClient { BaseAddress = new(endpoint) };
            async Task Conflict(string bearer, string route, object command, string expected) {
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                using var response = await http.PostAsJsonAsync("api/coordination/v1/" + route, command, Json, token);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(Json, token);
                Assert.Equal(expected, error.GetProperty("error").GetString());
            }

            var observed = DateTimeOffset.UtcNow;
            await source.HostAsync(new("source-host", "boot", observed, ["review"]), token);
            await helper.HostAsync(new("helper-host", "boot", observed, ["platform-help", "review"]), token);
            await source.WorkerAsync(CoordinationLifecycleTests.RequesterWorker with { ObservedAtUtc = observed }, token);
            await helper.WorkerAsync(new("helper-worker", "helper-host", "provider-a", true, null, observed,
                "helper-session", "helper-workspace", CoordinationLifecycleTests.Candidate, "boot", TemporaryWorker: true), token);
            var goal = await requester.SetGoalAsync(new(new("task", "", 0, false, false, "authorization", ["answer"]), 0), token);
            var work = await requester.SubmitAsync(CoordinationLifecycleTests.Help() with {
                MachineId = "helper-host", WorkerId = "helper-worker"
            }, true, token);
            Assert.Equal("admitted", work.State);
            Assert.Equal("helper-worker", work.Assignee);
            var binding = new CoordinationSessionBinding("help", work.Generation, work.GrantId!, work.Assignee!,
                "helper-host", "provider-a", "helper-session", "helper-workspace", CoordinationLifecycleTests.Candidate);
            var upload = new CoordinationArtifactCommand(work.Generation, work.GrantId!, "boot", "The assigned session was excluded before binding committed.");
            await Conflict(helperToken, "requests/help/result/content", upload, "result-content-owner-conflict");

            var currentBoot = "boot";
            if (interruption == "expiry") {
                await Task.Delay(work.RenewByUtc!.Value - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100), token);
                await helper.HostAsync(new("helper-host", currentBoot, DateTimeOffset.UtcNow, ["platform-help", "review"]), token);
            } else if (interruption == "boot") {
                currentBoot = "next-boot";
                await helper.HostAsync(new("helper-host", currentBoot, DateTimeOffset.UtcNow, ["platform-help", "review"]), token);
            } else {
                await requester.SetGoalAsync(new(goal with { Stopped = true }, goal.Revision), token);
            }
            var pending = await requester.RequestAsync("help", token);
            Assert.Equal("reconcile", pending.Work.State);
            Assert.Equal(interruption switch { "expiry" => "grant-overdue", "boot" => "boot-changed", _ => "goal-held" }, pending.Work.Reason);
            Assert.Null(pending.Attempt);
            Assert.Null(pending.Work.ExecutionId);
            await Conflict(helperToken, "requests/help/binding", binding, "binding-not-admissible");
            Assert.Equal(1, (await requester.CoordinationStatusAsync("sample", token)).Machines.Single(m => m.Id == "helper-host").Used.AgentSlots);

            var proof = new CoordinationReconciliation("help", work.Generation, work.GrantId!, "boot", currentBoot,
                DateTimeOffset.UtcNow, "execution-excluded", "synthetic-session-exclusion", "result-" + new string('0', 64), true, binding);
            await Conflict(helperToken, "requests/help/reconcile", proof, "result-content-required");
            Assert.Null((await requester.RequestAsync("help", token)).Attempt);
            upload = upload with { BootId = currentBoot };
            await Conflict(sourceToken, "requests/help/result/content", upload, "result-content-owner-conflict");
            await Conflict(helperToken, "requests/help/result/content", upload with { Generation = work.Generation + 1 }, "result-content-owner-conflict");
            await Conflict(helperToken, "requests/help/result/content", upload with { GrantId = "foreign-grant" }, "result-content-owner-conflict");
            await Conflict(helperToken, "requests/help/result/content", upload with { BootId = "stale-boot" }, "result-content-owner-conflict");
            var artifact = await helper.PublishResultAsync("help", upload, token);
            Assert.Equal(upload.Content, artifact.Content);
            Assert.Equal(artifact, await helper.PublishResultAsync("help", upload, token));
            await Conflict(helperToken, "requests/help/result/content", upload with { Content = new string('x', 8193) }, "invalid-result-content");
            proof = proof with { ResultRef = artifact.ResultRef };
            // Reconciling needs a host and a proof from the last few seconds, and all these checks together can take longer.
            async Task<CoordinationReconciliation> Current() {
                await helper.HostAsync(new("helper-host", currentBoot, DateTimeOffset.UtcNow, ["platform-help", "review"]), token);
                return proof with { ObservedAtUtc = DateTimeOffset.UtcNow };
            }
            await Conflict(sourceToken, "requests/help/reconcile", await Current(), "reconciliation-grant-conflict");
            await Conflict(helperToken, "requests/help/reconcile", await Current() with { Generation = work.Generation + 1 }, "reconciliation-grant-conflict");
            await Conflict(helperToken, "requests/help/reconcile", await Current() with { CurrentBootId = "stale-boot" }, "reconciliation-host-conflict");
            await Conflict(helperToken, "requests/help/reconcile", await Current() with { Binding = binding with { SessionId = "foreign-session" } }, "reconciliation-worker-conflict");
            await Conflict(helperToken, "requests/help/reconcile", await Current() with { Binding = binding with { WorkspaceId = "foreign-workspace" } }, "reconciliation-worker-conflict");
            await Conflict(helperToken, "requests/help/reconcile", await Current() with {
                Binding = binding with { Candidate = binding.Candidate with { Commit = new string('b', 40) } }
            }, "reconciliation-binding-conflict");
            var rejected = await requester.RequestAsync("help", token);
            Assert.Equal("reconcile", rejected.Work.State);
            Assert.Null(rejected.Attempt);
            Assert.Null(rejected.Result);
            Assert.Null(rejected.Retirement);

            Assert.Equal("failed", (await helper.ReconcileAsync(await Current(), token)).State);
            var recovered = await requester.RequestAsync("help", token);
            Assert.Equal(binding, recovered.Attempt);
            Assert.Equal(binding, recovered.Retirement!.Binding);
            Assert.Empty(recovered.Retirement.Evidence);
            Assert.Equal(artifact.ResultRef, recovered.Result!.ResultRef);
            Assert.Equal(artifact, await requester.ResultContentAsync("help", token));
            Assert.Equal(0, (await requester.CoordinationStatusAsync("sample", token)).Machines.Single(m => m.Id == "helper-host").Used.AgentSlots);
        });
    }

    [Fact]
    public async Task DiscoveryContinuesBeyondSixteenHeldResultsRetirementsAndAssignments() {
        await WithService(new() {
            InitialPolicy = new(1, [new("source", 1, 1, 4, 4096, ["source"]), new("target", 32, 32, 4, 4096, ["help"])]),
            Principals = [new("client", "client", new('c', 32), ["sample"], "source", "root-worker"),
                new("source-host", "host", new('s', 32), [], "source"), new("target-host", "host", new('t', 32), [], "target")]
        }, async (endpoint, _, token) => {
            using var source = Client(endpoint, new('s', 32));
            using var target = Client(endpoint, new('t', 32));
            var results = await source.ResultsAsync(token);
            Assert.Equal(16, results.Items.Length); Assert.NotNull(results.NextOrder);
            Assert.All(results.Items, item => Assert.Equal("held", item.State));
            var resultEnd = await source.ResultsAsync(token, results.NextOrder!.Value);
            Assert.Equal("help-16", Assert.Single(resultEnd.Items).RequestId); Assert.Null(resultEnd.NextOrder);
            var retirement = await target.RetirementsAsync(token);
            Assert.Equal(16, retirement.Items.Length); Assert.NotNull(retirement.NextOrder);
            Assert.All(retirement.Items, item => Assert.Equal("protected-primary", item.WaitingOn));
            var retirementEnd = await target.RetirementsAsync(token, retirement.NextOrder!.Value);
            Assert.Equal("help-16", Assert.Single(retirementEnd.Items).Binding.RequestId); Assert.Null(retirementEnd.NextOrder);
            var assigned = await target.AssignedAsync(token);
            Assert.Equal(16, assigned.Items.Length); Assert.NotNull(assigned.NextOrder);
            var assignedEnd = await target.AssignedAsync(token, assigned.NextOrder!.Value);
            Assert.Equal("reservation-16", Assert.Single(assignedEnd.Items).Request.Id); Assert.Null(assignedEnd.NextOrder);
        }, (_, state) => {
            var now = DateTimeOffset.UtcNow;
            var engine = new CoordinationEngine(state, now);
            var client = new CoordinationPrincipal("client", "client", "unused", ["sample"], "source", "root-worker");
            var source = new CoordinationPrincipal("source-host", "host", "unused", [], "source");
            var target = new CoordinationPrincipal("target-host", "host", "unused", [], "target");
            var candidate = new WorkCheckpoint("sample", "feature/sample", new('a', 40), null, "checkpoint", "validate");
            engine.ObserveHost(new("source", "source-boot", now, ["source"]), source);
            engine.ObserveHost(new("target", "target-boot", now, ["help"]), target);
            engine.ObserveWorker(new("root-worker", "source", "provider", true, null, now,
                "root-session", "root-workspace", candidate, "source-boot"), source);
            var goal = engine.SetGoal(new("page-task", "", 0, false, false, "authorization", ["answers"]), client, 0);
            var back = new CoordinationReturnBinding("root-worker", "source", "provider", "root-session", candidate);
            for (var index = 0; index < 17; index++) {
                var id = "help-" + index;
                engine.ObserveWorker(new("worker-" + index, "target", "provider", true, null, now,
                    "session-" + index, "workspace-" + index, candidate, "target-boot", TemporaryWorker: true), target);
                var work = engine.Submit(new(id, goal.Id, "help", "help", null, null, new(AgentSlots: 1),
                    candidate, [], goal.ControlRevision, "authorization", "provider", true, back), client);
                var binding = new CoordinationSessionBinding(id, work.Generation, work.GrantId!, work.Assignee!, "target", "provider",
                    "session-" + index, "workspace-" + index, candidate);
                engine.BindSession(binding, target);
                var execution = new ExecutionReceipt(work.GrantId!, work.Generation, "target-boot", "execution-" + index);
                engine.Receipt(id, "submitted", execution, target);
                engine.Receipt(id, "started", execution, target);
                engine.Receipt(id, "terminal", execution with { ResultRef = "answer-" + index, Succeeded = true, ExclusionVerified = true }, target);
                if (index < 16) {
                    engine.RecordResultDelivery(id, work.Generation, new("pre-send-" + index, "held", "recipient-held"), source);
                    engine.Retire(new(binding, "waiting", "protected-workspace", WaitingOn: "protected-primary"), target);
                }
            }
            for (var index = 0; index < 17; index++)
                engine.Submit(new("reservation-" + index, goal.Id, "build", "help", "target", null,
                    new(BuildSlots: 1), candidate, [], goal.ControlRevision, "authorization", ReadOnly: true), client);
        });
    }

    private static LedgerReadClient Client(string endpoint, string token) => LedgerReadClient.ForCoordination(new(endpoint, token), LedgerTestLimits.Unhurried);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetirementPagesHoldUnsafeJobsAndContinueSafeCleanup(bool missingWorker) {
        CoordinationSessionBinding? retainedBinding = null;
        long boundaryOrder = 0;
        await WithService(new() {
            InitialPolicy = CoordinationLifecycleTests.Policy,
            Principals = [CoordinationLifecycleTests.HelperHost with { Token = new('h', 32) }]
        }, async (endpoint, settings, token) => {
            using var http = new HttpClient { BaseAddress = new(endpoint) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new('h', 32));
            using var responsePage = await http.GetAsync("api/coordination/v1/retirements", token);
            Assert.Equal(HttpStatusCode.OK, responsePage.StatusCode);
            var pageJson = await responsePage.Content.ReadFromJsonAsync<JsonElement>(Json, token);
            Assert.Equal(boundaryOrder, pageJson.GetProperty("nextOrder").GetInt64());
            var holds = pageJson.GetProperty("holds").EnumerateArray().ToArray();
            Assert.Equal(new[] { "help", "safe-14" }, holds.Select(hold => hold.GetProperty("requestId").GetString()));
            Assert.All(holds, hold => {
                Assert.Equal("binding-worker-not-temporary", hold.GetProperty("reason").GetString());
                Assert.Equal(2, hold.EnumerateObject().Count());
            });
            using var client = Client(endpoint, new('h', 32));
            var page = await client.RetirementsAsync(token);
            Assert.Equal(Enumerable.Range(0, 14).Select(index => "safe-" + index), page.Items.Select(item => item.Binding.RequestId));
            Assert.Equal(new[] { new CoordinationRetirementHold("help", "binding-worker-not-temporary"),
                new CoordinationRetirementHold("safe-14", "binding-worker-not-temporary") }, page.Holds);
            Assert.Equal(boundaryOrder, page.NextOrder);
            var end = await client.RetirementsAsync(token, page.NextOrder!.Value);
            var safe = Assert.Single(end.Items);
            Assert.Equal("safe-15", safe.Binding.RequestId);
            Assert.Empty(end.Holds);
            Assert.Null(end.NextOrder);
            await client.RetireAsync(new(safe.Binding, "source-preserved", "safe-source-proof", Dirty: false, Unpublished: false), token);
            foreach (var route in new[] { "requests/help/retirement", "requests/help", "requests/safe-14/retirement", "requests/safe-14" }) {
                using var response = await http.GetAsync("api/coordination/v1/" + route, token);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(Json, token);
                Assert.Equal("binding-worker-not-temporary", error.GetProperty("error").GetString());
                Assert.False(error.TryGetProperty("binding", out _));
                Assert.False(error.TryGetProperty("items", out _));
            }
            using (var denied = await http.PostAsJsonAsync("api/coordination/v1/requests/help/retirement",
                new CoordinationRetirementReceipt(retainedBinding!, "archived", "unsafe-archive"), Json, token))
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            // The service retains its writer lease. Inspect its committed projection through the
            // existing read-only database boundary, without opening another coordination writer.
            using var database = new DBAClientX.SQLite();
            await using var session = await database.OpenSessionAsync(Path.Combine(settings.DataDirectory, "coordination.sqlite"), token);
            var value = (string)(await session.ExecuteScalarAsync("SELECT json FROM coordination_state WHERE id=1", cancellationToken: token))!;
            var state = JsonSerializer.Deserialize<CoordinationState>(value, Json)!;
            Assert.Equal(retainedBinding, state.Bindings["help"]);
            Assert.Equal(retainedBinding, state.Retirements["help"].Binding);
            Assert.Empty(state.Retirements["help"].Evidence);
            Assert.Null(state.Retirements["help"].CompletedAtUtc);
            Assert.Empty(state.Retirements["safe-14"].Evidence);
            Assert.Null(state.Retirements["safe-14"].CompletedAtUtc);
            Assert.Equal("safe-source-proof", state.Retirements["safe-15"].Evidence["source-preserved"]);
        }, (engine, state) => {
            CoordinationLifecycleTests.Initialize(engine, state);
            retainedBinding = CoordinationLifecycleTests.Finish(engine, state);
            for (var index = 0; index < 16; index++) {
                var worker = state.Workers[retainedBinding.WorkerId] with {
                    Id = "safe-worker-" + index, SessionId = "safe-session-" + index, WorkspaceId = "safe-workspace-" + index
                };
                engine.ObserveWorker(worker, CoordinationLifecycleTests.HelperHost);
                var work = engine.Submit(CoordinationLifecycleTests.Help("safe-" + index) with {
                    WorkerId = worker.Id, Resources = new(AgentSlots: 1), ReadOnly = true
                }, CoordinationLifecycleTests.Requester);
                CoordinationLifecycleTests.Start(engine, state, work);
                engine.Receipt(work.Request.Id, "terminal", CoordinationLifecycleTests.Execution(work, "result-" + index),
                    CoordinationLifecycleTests.HelperHost);
            }
            boundaryOrder = state.Work["safe-14"].Order;
            // Retain historical jobs whose enrollment is personal or absent after reload.
            foreach (var workerId in new[] { retainedBinding.WorkerId, state.Bindings["safe-14"].WorkerId }) {
                if (missingWorker) state.Workers.Remove(workerId);
                else state.Workers[workerId] = state.Workers[workerId] with { TemporaryWorker = false };
            }
        });
    }

    internal static async Task WithService(CoordinationConfiguration enrollment,
        Func<string, LedgerSettings, CancellationToken, Task> run,
        Action<CoordinationEngine, CoordinationState>? initialize = null,
        Action<LedgerSettings>? prepare = null) {
        var directory = LedgerTestPaths.NewDirectory("coordination-http");
        Directory.CreateDirectory(directory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var endpoint = $"http://127.0.0.1:{port}/";
        var enrollmentPath = Path.Combine(directory, "enrollment.json");
        await File.WriteAllTextAsync(enrollmentPath, JsonSerializer.Serialize(enrollment, Json));
        var settings = new LedgerSettings { DataDirectory = directory, Port = port, GitHub = false,
            ReadToken = new('r', 32), WriteToken = new('w', 32), CoordinationConfigPath = enrollmentPath,
            ExpectedReporters = new() { ["synthetic-machine"] = ["synthetic-reporter"] } };
        var config = Path.Combine(directory, "settings.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(settings, Json));
        if (initialize is not null) {
            using var store = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), enrollment.InitialPolicy);
            await store.InitializeAsync();
            await store.ExecuteAsync((engine, state) => { initialize(engine, state); return true; }, CoordinationLifecycleTests.Now);
        }
        prepare?.Invoke(settings);
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(Program).Assembly.Location, "serve", "--config", config }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        try {
            using var deadline = new CancellationTokenSource(LedgerTestLimits.Hang);
            using var readiness = new HttpClient { BaseAddress = new(endpoint) };
            readiness.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ReadToken);
            while (true) {
                if (process.HasExited) throw new InvalidOperationException(await stderr);
                try {
                    using var response = await readiness.GetAsync("api/ledger/v1/machines", deadline.Token);
                    response.EnsureSuccessStatusCode();
                    break;
                } catch (HttpRequestException) { await Task.Delay(50, deadline.Token); }
            }
            await run(endpoint, settings, deadline.Token);
        } finally {
            // Windows refuses to end a child that is already exiting; the wait below still needs the service itself to end.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (AggregateException) when (OperatingSystem.IsWindows()) { }
            await process.WaitForExitAsync().WaitAsync(LedgerTestLimits.Hang); await Task.WhenAll(stdout, stderr);
            await LedgerTestPaths.DeleteServedDirectoryAsync(directory);
        }
    }
}
