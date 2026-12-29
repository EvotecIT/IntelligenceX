using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

// Each transport call starts a separate MCP host. Keep that load away from short connection-deadline tests.
[CollectionDefinition("Scratch transport", DisableParallelization = true)]
public sealed class ScratchTransportCollection { }

[Collection("Scratch transport")]
public sealed class ScratchTransportTests {
    [Fact]
    public async Task BothClientsUseTheLocalAgentAndSeeOnlyTheirTickets() {
        var root = LedgerTestPaths.NewDirectory("scratch-mcp");
        Directory.CreateDirectory(root);
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        try {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var settings = new AgentSettings {
                MachineId = "fixture", ReporterConfig = Path.Combine(root, "reporter.json"),
                CoordinationConfig = Path.Combine(root, "host-client.json"), StateDirectory = Path.Combine(root, "agent"),
                WorkspaceRoot = Path.Combine(root, "work"), Capabilities = ["reservation"], LocalCoordinationPort = port
            };
            var config = Path.Combine(root, "sessions-client.json");
            File.WriteAllText(config, JsonSerializer.Serialize(new CoordinationClientSettings("http://127.0.0.1:1/", new string('c', 32))));
            LocalCoordination.Cache(settings, new(1, [new("fixture", 1, 1, 4, 4096, ["reservation"])]), ["sample"]);
            await using var local = await LocalCoordination.StartAsync(settings, limit.Token);
            Assert.NotNull(local);
            var codex = Guid.NewGuid().ToString();
            var claude = Guid.NewGuid().ToString();
            async Task<ScratchResult> Call(string name, object args, bool fromClaude = false) =>
                JsonSerializer.Deserialize(await DiscussionTransportTests.InvokeTool(config, fromClaude ? null : codex,
                    fromClaude ? claude : null, "scratch_" + name, args, limit.Token), LedgerReadJson.Default.ScratchResult)!;
            var operationId = Guid.NewGuid();
            var ticket = Assert.Single((await Call("allocate", new { operationId })).Items);
            Assert.Equal("allocated", ticket.State);
            var id = ticket.Id;
            var retry = await DiscussionTransportTests.InvokeTool(config, null, null, "scratch_allocate",
                new { operationId }, limit.Token, new { threadId = codex, sessionId = Guid.NewGuid() });
            Assert.Equal(id, Assert.Single(JsonSerializer.Deserialize(retry, LedgerReadJson.Default.ScratchResult)!.Items).Id);
            var meta = new System.Text.Json.Nodes.JsonObject { ["threadId"] = codex };
            Assert.Throws<ModelContextProtocol.McpException>(() => Mcp.ScratchTools.ResolveOwner(meta, claude, null));
            Assert.Throws<ModelContextProtocol.McpException>(() => Mcp.ScratchTools.ResolveOwner(meta, null, claude));
            Assert.Throws<ModelContextProtocol.McpException>(() => Mcp.ScratchTools.ResolveOwner(null, null, null));
            Assert.Empty((await Call("list", new { }, true)).Items);
            Assert.Equal(id, Assert.Single((await Call("list", new { })).Items).Id);
            Assert.Equal("queued", Assert.Single((await Call("delete", new { id, apply = true })).Items).State);
            Assert.Equal("cancelled", Assert.Single((await Call("cancel", new { id })).Items).State);
            Assert.Equal("cancelled", Assert.Single((await Call("status", new { id })).Items).State);
            var other = Assert.Single((await Call("allocate", new { operationId }, true)).Items);
            Assert.NotEqual(id, other.Id);
            Assert.Equal("claude", other.Owner!.Provider);
            await Call("delete", new { id = other.Id, apply = true }, true);
            new ScratchCleanupStore(settings).Sweep(default);
            Assert.False(Directory.Exists(other.Path));
            Assert.True(Directory.Exists(ticket.Path));
        } finally {
            Directory.Delete(root, true);
        }
    }
}
