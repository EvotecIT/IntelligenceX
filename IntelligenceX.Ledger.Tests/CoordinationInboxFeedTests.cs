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
            using (var store = new CoordinationStore(Path.Combine(folder, "coordination.sqlite"), policy)) {
                await store.InitializeAsync();
                var now = DateTimeOffset.UtcNow;
                await store.ExecuteAsync((_, state) => {
                    var source = new WorkCheckpoint("sample", "main", new string('a', 40), null, "checkpoint", "validate");
                    var recipient = new CoordinationReturnBinding("claude-desired", machine, "claude", "desired", source);
                    var request = new CoordinationRequest(id, "goal", "help", "reservation", machine, null, new(AgentSlots: 1),
                        source, [], 1, "authorization", ReturnTo: recipient);
                    state.Work[id] = new(request, machine + "-sessions", 1, "succeeded", now, Generation: 1, Machine: machine);
                    state.Questions[id + "#1"] = new(id, 1, 1, "notice", "Local result notice", now, Order: 2);
                    state.Sequence = 2;
                    return true;
                }, now);
            }
            var stateFolder = Path.Combine(folder, "agent");
            Directory.CreateDirectory(stateFolder);
            File.WriteAllText(Path.Combine(stateFolder, "boot.json"), """{"BootId":"local-boot"}""");
            File.WriteAllText(Path.Combine(settings.StateDirectory, "boot.json"), """{"BootId":"central-boot"}""");
            var config = Path.Combine(path, "agent.json");
            File.WriteAllText(config, JsonSerializer.Serialize(settings, LedgerJson.Options));
            await using var local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
            Assert.NotNull(local);

            const string payload = """{"session_id":"desired","hook_event_name":"UserPromptSubmit"}""";
            using var output = new StringWriter();
            await LedgerInbox.RunAsync(config, new StringReader(payload), output);
            Assert.Contains("Local result notice", output.ToString(), StringComparison.Ordinal);
            using var host = LedgerReadClient.ForCoordination(new(local.Endpoint, local.HostToken));
            Assert.Empty((await host.QuestionsAsync(0, "claude", "desired")).Items);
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
        }, async (endpoint, _, token) => {
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken));
            Assert.DoesNotContain((await host.ResultsAsync(token)).Items, item => item.RequestId == "notice-130");
            Assert.DoesNotContain((await host.QuestionsAsync(token)).Items, item => item.Question.RequestId == "notice-130");
            var result = Assert.Single((await host.ResultsAsync(0, "claude", "desired", token)).Items);
            var question = Assert.Single((await host.QuestionsAsync(0, "claude", "desired", token)).Items);
            Assert.Equal("notice-130", result.RequestId);
            Assert.Equal("notice-130", question.Question.RequestId);
        }, initialize: (_, state) => {
            var source = new WorkCheckpoint("sample", "main", new string('a', 40), null, "checkpoint", "validate");
            for (var number = 1; number <= 132; number++) {
                var id = "notice-" + number;
                var session = number < 130 ? "backlog" : "desired";
                var recipient = new CoordinationReturnBinding("claude-" + session, number == 132 ? "another-machine" : machine,
                    number == 131 ? "codex" : "claude", session, source);
                var request = new CoordinationRequest(id, "goal", "help", "reservation", machine, null, new(AgentSlots: 1),
                    source, [], 1, "authorization", ReturnTo: recipient);
                state.Work[id] = new(request, "sessions", number, "succeeded", now, Generation: 1, Machine: machine);
                state.ResultOutbox[id] = new(id, 1, "result", source, recipient);
                state.Questions[id + "#1"] = new(id, 1, 1, "notice", "Test notice", now, Order: number);
            }
            state.Sequence = 132;
        });
    }
}
