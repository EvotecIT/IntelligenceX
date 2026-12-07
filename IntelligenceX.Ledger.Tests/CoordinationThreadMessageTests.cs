using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Mcp;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationThreadMessageTests {
    private const string Sender = "52978311-3d2e-4fcb-8a12-a4ba5ed31551";
    private const string Recipient = "224949cf-f9b9-4bad-abc5-bbab1e3ad725";
    private static readonly CoordinationThreadMessageRequest Send =
        new("message-42", "sample", "mac", "codex", Recipient, "Reply with the fixture result.", "now", "codex", Sender);

    [Fact]
    public async Task AddressedMessagesRetainTheRequestedModeAndReplyToTheOriginalSenderAcrossMachines() {
        var pcToken = new string('p', 32);
        var pcHostToken = new string('h', 32);
        var macToken = new string('m', 32);
        var macHostToken = new string('s', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("pc", 1, 1, 4, 4096, ["reservation"]), new("mac", 1, 1, 4, 4096, ["reservation"])]),
            Principals = [
                new("pc-host", "host", pcHostToken, ["sample"], "pc"),
                new("pc-sessions", "client", pcToken, ["sample"], "pc"),
                new("mac-host", "host", macHostToken, ["sample"], "mac"),
                new("mac-sessions", "client", macToken, ["sample"], "mac")]
        }, async (endpoint, _, token) => {
            using var pc = LedgerReadClient.ForCoordination(new(endpoint, pcToken));
            using var mac = LedgerReadClient.ForCoordination(new(endpoint, macToken));
            using var pcHost = LedgerReadClient.ForCoordination(new(endpoint, pcHostToken));
            using var macHost = LedgerReadClient.ForCoordination(new(endpoint, macHostToken));

            var offline = await pc.SendThreadMessageAsync(Send with { Id = "offline-now" }, token);
            Assert.Equal(("refused", "target-machine-offline"), (offline.State, offline.Reason));
            var unsupported = await pc.SendThreadMessageAsync(Send with { Id = "unsupported", Provider = "claude", Mode = "queue" }, token);
            Assert.Equal(("refused", "native-delivery-unavailable"), (unsupported.State, unsupported.Reason));
            await macHost.HostAsync(new("mac", "mac-boot", DateTimeOffset.UtcNow, ["reservation"]), token);
            // The configured alias and its explicit project ID describe one delivery.
            var accepted = await new ThreadMessageTools(pc).Send(Send.Id, "ExampleOrg/" + Send.Project, Send.Machine, Send.Provider,
                Send.SessionId, Send.Text, Send.Mode, apply: true, senderSessionId: Sender, senderProvider: "codex", token: token);
            Assert.Equal(("accepted", "now"), (accepted.State, accepted.Mode));
            Assert.Equal(accepted, await pc.SendThreadMessageAsync(Send, token));
            Assert.Equal("message-id-conflict", (await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                pc.SendThreadMessageAsync(Send with { Mode = "queue" }, token))).ErrorCode);
            Assert.Empty((await pcHost.ThreadMessagesAsync(0, token)).Items);
            Assert.Empty((await macHost.WakesAsync(token, sessionId: Recipient)).Items);
            Assert.Empty((await macHost.WakesAsync(token)).Items);
            Assert.Equal(Recipient, Assert.Single((await macHost.ThreadMessagesAsync(0, token)).Items).SessionId);
            Assert.True((await macHost.CodexArchiveGuardAsync(Guid.Parse(Recipient), token)).Pending);
            Assert.False((await pcHost.CodexArchiveGuardAsync(Guid.Parse(Recipient), token)).Pending);
            await macHost.ThreadMessageDeliveryAsync(Send.Id, new("attempt-1", "sending"), token);
            await macHost.ThreadMessageDeliveryAsync(Send.Id, new("attempt-1", "refused", "codex-thread-busy"), token);
            Assert.Equal(("refused", "codex-thread-busy"), await State(pc, Send.Id, token));
            Assert.Empty((await macHost.ThreadMessagesAsync(0, token)).Items);

            var queued = Send with { Id = "message-queued", Mode = "queue" };
            await pc.SendThreadMessageAsync(queued, token);
            await macHost.ThreadMessageDeliveryAsync(queued.Id, new("attempt-2", "sending"), token);
            await macHost.ThreadMessageDeliveryAsync(queued.Id, new("attempt-2", "not-submitted", "codex-thread-busy"), token);
            Assert.Equal(("queued", "codex-thread-busy"), await State(pc, queued.Id, token));
            Assert.Equal(queued.Id, Assert.Single((await macHost.ThreadMessagesAsync(0, token)).Items).Id);
            var reply = new CoordinationThreadMessageReply("reply-1", "Fixture result", "queue", "codex", Recipient);
            Assert.Equal("message-reply-recipient-conflict", (await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                mac.ReplyToThreadMessageAsync(queued.Id, reply, token))).ErrorCode);
            await macHost.ThreadMessageDeliveryAsync(queued.Id, new("attempt-after-idle", "sending"), token);
            await macHost.ThreadMessageDeliveryAsync(queued.Id, new("attempt-after-idle", "submitted", "codex-turn-456"), token);
            Assert.Equal(("delivered", "codex-turn-456"), await State(pc, queued.Id, token));
            Assert.False((await macHost.CodexArchiveGuardAsync(Guid.Parse(Recipient), token)).Pending);
            Assert.Equal("message-reply-recipient-conflict", (await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                pc.ReplyToThreadMessageAsync(queued.Id, reply, token))).ErrorCode);
            var returned = await new ThreadMessageTools(mac).Reply(reply.Id, queued.Id, reply.Text, reply.Mode,
                apply: true, senderSessionId: Recipient, senderProvider: "codex", token: token);
            Assert.Equal(("pc", Sender, "accepted"), (returned.Machine, returned.SessionId, returned.State));
            Assert.Equal(returned, await mac.ReplyToThreadMessageAsync(queued.Id, reply, token));
            Assert.Equal(reply.Id, Assert.Single((await pcHost.ThreadMessagesAsync(0, token)).Items).Id);
            await pcHost.ThreadMessageDeliveryAsync(reply.Id, new("attempt-3", "sending"), token);
            await pcHost.ThreadMessageDeliveryAsync(reply.Id, new("attempt-3", "submitted", "codex-turn-123"), token);
            Assert.Equal(("delivered", "codex-turn-123"), await State(mac, reply.Id, token));
        }, prepare: settings => {
            var configured = settings with { CoordinationRepositoryProjects = new() { ["ExampleOrg/sample"] = "sample" } };
            File.WriteAllText(Path.Combine(settings.DataDirectory, "settings.json"), JsonSerializer.Serialize(configured, LedgerJson.Options));
        });
    }

    // Protects callers from guessing: a refused message names the field to change and says what it takes.
    [Fact]
    public async Task ARefusedMessageNamesTheFieldToChange() {
        var token = new string('p', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("pc", 1, 1, 4, 4096, ["reservation"])]),
            Principals = [new("pc-sessions", "client", token, ["sample"], "pc")]
        }, async (endpoint, settings, cancel) => {
            using var pc = LedgerReadClient.ForCoordination(new(endpoint, token));
            var tools = new ThreadMessageTools(pc);
            async Task<string> Refusal(CoordinationThreadMessageRequest r) {
                var error = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.Send(r.Id, r.Project, r.Machine,
                    r.Provider, r.SessionId, r.Text, r.Mode, apply: true, senderSessionId: r.SenderSessionId,
                    senderProvider: r.SenderProvider, token: cancel));
                using var json = System.Text.Json.JsonDocument.Parse(error.Message);
                Assert.True(json.RootElement.TryGetProperty("hint", out _));
                return json.RootElement.GetProperty("reason").GetString()!;
            }
            Assert.Equal("invalid-message-project", await Refusal(Send with { Project = "not a repository" }));
            Assert.Equal("invalid-message-session", await Refusal(Send with { SessionId = "224949cf" }));
            Assert.Equal("invalid-message-mode", await Refusal(Send with { Mode = "later" }));
            Assert.Equal("invalid-message-provider", await Refusal(Send with { Provider = "gemini" }));
            Assert.Equal("invalid-message-sender", await Refusal(Send with { SenderProvider = "gemini" }));
        });
    }

    // Protects configured project keys: only a value the service would refuse is read as owner/name or a clone URL.
    [Fact]
    public void AProjectKeyIsKeptAndOnlyARepositoryReferenceIsShortened() {
        Assert.Equal("build:tools", ThreadMessageTools.Project("build:tools"));
        Assert.Equal("tools.git", ThreadMessageTools.Project("tools.git"));
        Assert.Equal("ExampleOrg/Widget", ThreadMessageTools.Project("ExampleOrg/Widget"));
        Assert.Equal("SecondOrg/Widget", ThreadMessageTools.Project("https://github.com/SecondOrg/Widget.git"));
    }

    private static async Task<(string State, string? Reason)> State(LedgerReadClient client, string id, CancellationToken token) {
        var status = await client.ThreadMessageStatusAsync(id, token);
        return (status.State, status.Reason);
    }
}
