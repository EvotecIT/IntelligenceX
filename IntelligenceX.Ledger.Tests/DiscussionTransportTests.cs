using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class DiscussionTransportTests {
    [Fact]
    public async Task SessionsOnTheSameMachineUseDifferentKeysAndResumeAPassiveProposal() {
        var policy = new CoordinationPolicy(1, [new("fixture", 1, 1, 4, 4096, ["reservation"])]);
        var host = new string('h', 32);
        var client = new string('c', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = policy, Principals = [new("host", "host", host, ["sample"], "fixture"),
                new("sessions", "client", client, ["sample"], "fixture")]
        }, async (endpoint, settings, token) => {
            var root = settings.DataDirectory;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var agent = new AgentSettings {
                MachineId = "fixture", ReporterConfig = Path.Combine(root, "reporter.json"),
                CoordinationConfig = Path.Combine(root, "host-client.json"), StateDirectory = Path.Combine(root, "agent"),
                WorkspaceRoot = Path.Combine(root, "work"), Capabilities = ["reservation"], LocalCoordinationPort = port
            };
            var config = Path.Combine(root, "sessions-client.json");
            File.WriteAllText(agent.CoordinationConfig, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, host)));
            File.WriteAllText(config, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, client)));
            LocalCoordination.Cache(agent, policy, ["sample"]);
            await using var local = await LocalCoordination.StartAsync(agent, token);
            Assert.NotNull(local);
            var codex = Guid.NewGuid().ToString();
            var claude = Guid.NewGuid().ToString();
            var start = await Invoke(config, codex, null, "discussion_start", new {
                id = "printing", operationId = "start", project = "sample", topic = "Printing",
                peerMachine = "fixture", peerProvider = "claude", peerSessionId = claude,
                terms = new { proposal = "Use options", initiatorTask = "Implement", peerTask = "Test" }, apply = true
            }, token);
            Assert.Equal("open", start.State);
            var pending = await Invoke(config, null, claude, "session_handoff", new { }, token);
            Assert.Equal(start.Revision, pending.Revision);
            var accepted = await Invoke(config, null, claude, "discussion_respond", new {
                id = "printing", operationId = "accept", action = "accept", revision = pending.Revision, apply = true
            }, token);
            var resumed = await Invoke(config, codex, null, "session_handoff", new { id = "printing" }, token);
            Assert.Equal("agreed", accepted.State);
            Assert.Equal(accepted, resumed);
            Assert.Null(resumed.Delivery);
        });
    }

    private static async Task<DiscussionView> Invoke(string config, string? codex, string? claude,
        string name, object arguments, CancellationToken token) =>
        Assert.Single(JsonSerializer.Deserialize(await InvokeTool(config, codex, claude, name, arguments, token),
            LedgerReadJson.Default.DiscussionResult)!.Items);

    internal static async Task<string> InvokeTool(string config, string? codex, string? claude,
        string name, object arguments, CancellationToken token, object? metadata = null) {
        var start = new ProcessStartInfo("dotnet") {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "IntelligenceX.Ledger.Mcp.dll"), "--coordination-config", config },
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Runs StartupHook below in the server before it starts.
        start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
        start.Environment.Remove("CODEX_THREAD_ID");
        start.Environment.Remove("CLAUDE_CODE_SESSION_ID");
        if (codex != null) start.Environment["CODEX_THREAD_ID"] = codex;
        if (claude != null) {
            start.Environment["CLAUDE_CODE_SESSION_ID"] = claude;
            var profile = Path.Combine(Path.GetDirectoryName(config)!, "claude");
            start.Environment["CLAUDE_CONFIG_DIR"] = profile;
            var sessions = Directory.CreateDirectory(Path.Combine(profile, "sessions"));
            File.WriteAllText(Path.Combine(sessions.FullName, $"{Environment.ProcessId}.json"),
                JsonSerializer.Serialize(new { pid = Environment.ProcessId, sessionId = claude }));
        }
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync(token);
        try {
            async Task<JsonElement> Call(int id, string method, object parameters) {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
                var line = await process.StandardOutput.ReadLineAsync(token);
                Assert.NotNull(line);
                using var result = JsonDocument.Parse(line);
                Assert.True(result.RootElement.TryGetProperty("result", out var value), line);
                Assert.False(value.TryGetProperty("isError", out var error) && error.GetBoolean(), line);
                return value.Clone();
            }
            await Call(1, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { },
                clientInfo = new { name = "fixture", version = "1" } });
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var reply = await Call(2, "tools/call", metadata is null ? new { name, arguments } : (object)new { name, arguments, _meta = metadata });
            var json = reply.GetProperty("content")[0].GetProperty("text").GetString()!;
            return json;
        } finally {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync(token); }
            finally {
                if (!process.HasExited) {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(LedgerTestLimits.Hang);
                }
            }
            Assert.True(process.ExitCode == 0, await errors);
        }
    }
}
