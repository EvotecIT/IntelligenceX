using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationInboxFeedTests {
    [Fact]
    public async Task ClaudeHookAcknowledgesTheLocalStoreWhenTheLedgerIsUnreachable() {
        const string machine = "synthetic-machine";
        const string id = "local-before-recovery";
        var path = LedgerTestPaths.NewDirectory("local-inbox");
        try {
            var policy = new CoordinationPolicy(1, [new(machine, 1, 1, 4, 4096, ["reservation"])]);
            var settings = new AgentSettings {
                MachineId = machine, StateDirectory = Path.Combine(path, "state"),
                CoordinationConfig = Path.Combine(path, "coordination", "control.json"),
                ReporterConfig = Path.Combine(path, "reporter.json"), WorkspaceRoot = Path.Combine(path, "work"),
                LocalCoordinationPort = FreePort(), Capabilities = ["reservation"]
            };
            Directory.CreateDirectory(Path.GetDirectoryName(settings.CoordinationConfig)!);
            File.WriteAllText(settings.CoordinationConfig, JsonSerializer.Serialize(
                new CoordinationClientSettings($"http://127.0.0.1:{FreePort()}/", new string('x', 32)), LedgerJson.Options));
            LocalCoordination.Cache(settings, policy, ["sample"]);
            var folder = LocalCoordination.Folder(settings);
            var result = new CoordinationArtifactStore(Path.Combine(folder, "coordination-results"))
                .Put(id, 1, "grant", "Local helper result");
            using (var store = new CoordinationStore(Path.Combine(folder, "coordination.sqlite"), policy)) {
                await store.InitializeAsync();
                var now = DateTimeOffset.UtcNow;
                await store.ExecuteAsync((_, state) => {
                    var source = new WorkCheckpoint("sample", "main", new string('a', 40), null, "checkpoint", "validate");
                    var recipient = new CoordinationReturnBinding("claude-desired", machine, "claude", "desired", source);
                    var request = new CoordinationRequest(id, "goal", "help", "reservation", machine, null, new(AgentSlots: 1),
                        source, [], 1, "authorization", ReturnTo: recipient);
                    state.Goals["goal"] = new("goal", machine + "-sessions", 1, false, false, "authorization", ["result"], ControlRevision: 1);
                    state.Work[id] = new CoordinationWork(request, machine + "-sessions", 1, "succeeded", now, Generation: 1,
                        Machine: machine, GrantId: "grant", ResultRef: result.ResultRef) { Origin = "ask" };
                    state.ResultOutbox[id] = new(id, 1, result.ResultRef, source, recipient);
                    state.Questions[id + "#1"] = new(id, 1, 1, "notice", "Local result notice", now, Order: 2);
                    state.Sequence = 2;
                    return true;
                }, now);
            }
            File.WriteAllText(Path.Combine(settings.StateDirectory, "boot.json"), """{"BootId":"shared-boot"}""");
            var config = Path.Combine(path, "agent.json");
            File.WriteAllText(config, JsonSerializer.Serialize(settings, LedgerJson.Options));
            await using var local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
            Assert.NotNull(local);
            using var host = LedgerReadClient.ForCoordination(new(local.Endpoint, local.HostToken));
            await host.HostAsync(new(machine, "shared-boot", DateTimeOffset.UtcNow, ["reservation"]));

            const string payload = """{"session_id":"desired","hook_event_name":"UserPromptSubmit"}""";
            using var output = new StringWriter();
            await LedgerInbox.RunAsync(config, new StringReader(payload), output);
            Assert.Contains("Local helper result", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Local result notice", output.ToString(), StringComparison.Ordinal);
            Assert.Empty((await host.QuestionsAsync(0, "claude", "desired")).Items);
            var recorded = await host.RequestAsync(id);
            Assert.Equal("submitted", recorded.Result?.State);
            using var repeated = new StringWriter();
            await LedgerInbox.RunAsync(config, new StringReader(payload), repeated);
            Assert.Empty(repeated.ToString());
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(path); }
    }

    private static int FreePort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task RecipientFiltersReachAnItemBeyondTheUnfilteredBacklog() {
        const string machine = "synthetic-machine";
        var hostToken = new string('h', 32);
        var now = DateTimeOffset.UtcNow;
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new(machine, 1, 1, 4, 4096, ["reservation"])]),
            Principals = [new(machine + "-host", "host", hostToken, ["sample"], machine)]
        }, async (endpoint, settings, token) => {
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken));
            Assert.DoesNotContain((await host.ResultsAsync(token)).Items, item => item.RequestId == "notice-130");
            Assert.DoesNotContain((await host.QuestionsAsync(token)).Items, item => item.Question.RequestId == "notice-130");
            var result = Assert.Single((await host.ResultsAsync(0, "claude", "desired", token)).Items);
            var question = Assert.Single((await host.QuestionsAsync(0, "claude", "desired", token)).Items);
            Assert.Equal("notice-130", result.RequestId);
            Assert.Equal("notice-130", question.Question.RequestId);

            // A corrupt local credential must not discard claims made against the healthy central store.
            var hook = Path.Combine(settings.DataDirectory, "hook");
            var credentials = Path.Combine(hook, "local-coordination");
            Directory.CreateDirectory(credentials);
            var centralConfig = Path.Combine(hook, "host.json");
            await File.WriteAllTextAsync(centralConfig, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, hostToken), LedgerJson.Options), token);
            await File.WriteAllTextAsync(Path.Combine(hook, "boot.json"), """{"BootId":"shared-boot"}""", token);
            await File.WriteAllTextAsync(Path.Combine(credentials, "principals.json"), """{"host":[]}""", token);
            await File.WriteAllTextAsync(Path.Combine(hook, "local-client.json"), JsonSerializer.Serialize(
                new CoordinationClientSettings("http://127.0.0.1:1/", new string('s', 32)) { MachineId = machine }, LedgerJson.Options), token);
            var agent = Path.Combine(hook, "agent.json");
            await File.WriteAllTextAsync(agent, JsonSerializer.Serialize(new { machineId = machine,
                coordinationConfig = centralConfig, stateDirectory = hook }), token);
            using var output = new StringWriter();
            await LedgerInbox.RunAsync(agent, new StringReader("""{"session_id":"central-only","hook_event_name":"UserPromptSubmit"}"""), output);
            Assert.Contains("Test notice", output.ToString(), StringComparison.Ordinal);
            Assert.Empty((await host.QuestionsAsync(0, "claude", "central-only", token)).Items);
        }, initialize: (_, state) => {
            var source = new WorkCheckpoint("sample", "main", new string('a', 40), null, "checkpoint", "validate");
            for (var number = 1; number <= 133; number++) {
                var id = "notice-" + number;
                var session = number == 133 ? "central-only" : number < 130 ? "backlog" : "desired";
                var recipient = new CoordinationReturnBinding("claude-" + session, number == 132 ? "another-machine" : machine,
                    number == 131 ? "codex" : "claude", session, source);
                var request = new CoordinationRequest(id, "goal", "help", "reservation", machine, null, new(AgentSlots: 1),
                    source, [], 1, "authorization", ReturnTo: recipient);
                state.Work[id] = new(request, "sessions", number, "succeeded", now, Generation: 1, Machine: machine);
                if (number < 133) state.ResultOutbox[id] = new(id, 1, "result", source, recipient);
                state.Questions[id + "#1"] = new(id, 1, 1, "notice", "Test notice", now, Order: number);
            }
            state.Sequence = 133;
        });
    }
}
