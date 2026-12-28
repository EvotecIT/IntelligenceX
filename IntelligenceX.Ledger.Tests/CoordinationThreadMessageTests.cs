using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Mcp;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationThreadMessageTests {
    private const string Sender = "52978311-3d2e-4fcb-8a12-a4ba5ed31551";
    private const string Recipient = "224949cf-f9b9-4bad-abc5-bbab1e3ad725";
    private static readonly CoordinationThreadMessageRequest Send =
        new("message-42", "sample", "mac", "codex", Recipient, "Reply with the fixture result.", "now", "codex", Sender);

    [Fact]
    public void NativeClaudeJobCannotOverrideItsHostInboxForFollowUps() {
        var root = LedgerTestPaths.NewDirectory("claude-host-overrides");
        try {
            var cfg = Directory.CreateDirectory(Path.Combine(root, "coordination")).FullName;
            var state = Path.Combine(root, "custom-state");
            var agent = Path.Combine(root, "agent-custom.json");
            File.WriteAllText(Path.Combine(cfg, "inbox-agent-path"), agent);
            var route = LocalRoute.Load(Path.Combine(cfg, "sessions-client.json"), Sender);
            using var client = LedgerReadClient.ForCoordination(new("http://127.0.0.1:1", new string('t', 32)), LedgerTestLimits.Unhurried);
            var tools = new AskTools(client, route);
            var messages = new ThreadMessageTools(client, route);
            Assert.Throws<ModelContextProtocol.McpException>(() => route.RequireDistinctInbox(("claude", Sender)));
            File.WriteAllText(agent, "{}");
            Assert.Throws<ModelContextProtocol.McpException>(() => route.RequireDistinctInbox(("claude", Sender)));
            // The superseded relative directory has no live marker. Only the effective location matters.
            File.WriteAllText(agent, $$"""{"stateDirectory":"old","StateDirectory":{{JsonSerializer.Serialize(state)}}}""");
            route.RequireDistinctInbox(("claude", Sender));
            var job = Directory.CreateDirectory(Path.Combine(ClaudeAppJobs.Root(state), "job", "turn")).FullName;
            File.WriteAllText(Path.Combine(job, ClaudeAppJobs.JobFile), "{}");
            Assert.True(ClaudeAppJobs.TryClaim(job, Sender));
            void Refused(Action action) => Assert.Contains("shared-claude-job-inbox",
                Assert.Throws<ModelContextProtocol.McpException>(action).Message);
            Refused(() => tools.Wake("wake", afterMinutes: 1, sessionId: Sender, sessionProvider: "claude"));
            Refused(() => tools.Wake("wake", ci: "example/sample#1", sessionId: Recipient, sessionProvider: "codex"));
            Refused(() => messages.Send("self", "sample", "machine", "claude", Sender, "test", "queue", true, Recipient, "claude"));
            Refused(() => messages.Reply("reply", "original", "test", "queue", true, Recipient, "codex"));
            Refused(() => tools.WatchPullRequest("watch", "sample", "example/sample", 1, sessionId: Recipient, sessionProvider: "codex"));
            LocalRoute.Load(Path.Combine(cfg, "sessions-client.json"), Recipient).RequireDistinctInbox(("claude", Recipient));
            var anonymous = LocalRoute.Load(Path.Combine(cfg, "sessions-client.json"), null, claudeCode: true);
            Refused(() => anonymous.RequireDistinctInbox(("claude", Recipient)));
            Refused(() => anonymous.RequireDistinctInbox(("codex", Recipient)));
            LocalRoute.Load(Path.Combine(cfg, "sessions-client.json"), null).RequireDistinctInbox(("codex", Recipient));
            File.WriteAllText(Path.Combine(job, ClaudeAppJobs.AnswerFile), ClaudeAppJobs.Stopped);
            anonymous.RequireDistinctInbox(("codex", Recipient));
            route.RequireDistinctInbox(("claude", Sender));
        } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RelativeInboxStateRequiresTheAgentMarkerForTheSameConfiguration() {
        var root = LedgerTestPaths.NewDirectory("claude-relative");
        try {
            var config = Path.Combine(root, "agent.json");
            var state = Directory.CreateDirectory(Path.Combine(root, "custom")).FullName;
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, state);
            if (Path.IsPathFullyQualified(relative)) return; // Windows test temp on another drive.
            File.WriteAllText(config, JsonSerializer.Serialize(new { stateDirectory = relative }));
            var route = LocalRoute.Load(Path.Combine(root, "coordination", "sessions-client.json"), Sender);
            var marker = Path.Combine(state, "agent-process.json");
            File.WriteAllText(marker, JsonSerializer.Serialize(new { config = "different.json" }));
            Assert.Throws<ModelContextProtocol.McpException>(() => route.RequireDistinctInbox(("claude", Sender)));
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var pid = self.Id;
            var startedAtUtc = self.StartTime.ToUniversalTime();
            File.WriteAllText(marker, JsonSerializer.Serialize(new { config, pid, startedAtUtc = startedAtUtc.AddMinutes(-1) }));
            Assert.Throws<ModelContextProtocol.McpException>(() => route.RequireDistinctInbox(("claude", Sender)));
            File.WriteAllText(marker, JsonSerializer.Serialize(new { config, pid, startedAtUtc = startedAtUtc.AddMilliseconds(500) }));
            route.RequireDistinctInbox(("claude", Sender));
            var job = Directory.CreateDirectory(Path.Combine(ClaudeAppJobs.Root(state), "job", "turn")).FullName;
            Assert.True(ClaudeAppJobs.TryClaim(job, Sender));
            Assert.True(route.SharedInbox(("codex", Recipient)));
        } finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SharedClaudeInboxHoldsFollowUpsUntilAllClaimedJobsReturn() {
        var root = LedgerTestPaths.NewDirectory("shared-inbox");
        var session = Guid.NewGuid().ToString("D");
        var route = LocalRoute.Load(Path.Combine(root, "coordination", "sessions-client.json"), nativeClaudeSession: null);
        try {
            var jobs = Enumerable.Range(1, 2).Select(i => Directory.CreateDirectory(
                Path.Combine(ClaudeAppJobs.Root(Path.Combine(root, "agent")), "worker-" + i, "turn")).FullName).ToArray();
            foreach (var job in jobs) {
                File.WriteAllText(Path.Combine(job, ClaudeAppJobs.JobFile), "{}");
                Assert.True(ClaudeAppJobs.TryClaim(job, session));
            }
            route.RequireDistinctInbox(("claude", Guid.NewGuid().ToString("D")));
            foreach (var job in jobs) {
                Assert.Throws<ModelContextProtocol.McpException>(() => route.RequireDistinctInbox(("claude", session)));
                File.WriteAllText(Path.Combine(job, ClaudeAppJobs.SchemaFile), """{"required":["answer"]}""");
                File.WriteAllText(Path.Combine(job, ClaudeAppJobs.AnswerFile), "{}");
                Assert.Throws<ModelContextProtocol.McpException>(() => route.RequireDistinctInbox(("claude", session)));
                File.WriteAllText(Path.Combine(job, ClaudeAppJobs.AnswerFile), ClaudeAppJobs.Stopped);
            }
            route.RequireDistinctInbox(("claude", session));
        } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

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
            using var pc = LedgerReadClient.ForCoordination(new(endpoint, pcToken), LedgerTestLimits.Unhurried);
            using var mac = LedgerReadClient.ForCoordination(new(endpoint, macToken), LedgerTestLimits.Unhurried);
            using var pcHost = LedgerReadClient.ForCoordination(new(endpoint, pcHostToken), LedgerTestLimits.Unhurried);
            using var macHost = LedgerReadClient.ForCoordination(new(endpoint, macHostToken), LedgerTestLimits.Unhurried);

            var offline = await pc.SendThreadMessageAsync(Send with { Id = "offline-now" }, token);
            Assert.Equal(("refused", "target-machine-offline"), (offline.State, offline.Reason));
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

            // The host confirms a message left in the app's queue from the stored feed, not only from the writer's memory.
            var left = queued with { Id = "left-in-queue" };
            await pc.SendThreadMessageAsync(left, token);
            await macHost.ThreadMessageDeliveryAsync(left.Id, new("attempt-left", "sending"), token);
            await macHost.ThreadMessageDeliveryAsync(left.Id, new("attempt-left", "queued", "codex-queued-for-holder"), token);
            Assert.Equal(left.Id, Assert.Single((await macHost.QueuedCodexWakesAsync(0, token)).Items).Id);
            await macHost.ThreadMessageDeliveryAsync(left.Id, new("attempt-left", "observed", "codex-turn-789"), token);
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
            using var pc = LedgerReadClient.ForCoordination(new(endpoint, token), LedgerTestLimits.Unhurried);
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
            Assert.Equal("invalid-message-id", await Refusal(Send with { Id = "peer-" + new string('a', 64) }));
            Assert.Equal("invalid-message-session", await Refusal(Send with { SessionId = Guid.Empty.ToString() }));
            Assert.Equal("invalid-message-sender", await Refusal(Send with { SenderSessionId = Guid.Empty.ToString() }));
            Assert.Equal("invalid-message-session", await Refusal(Send with { SessionId = "224949cf" }));
            Assert.Equal("invalid-message-mode", await Refusal(Send with { Mode = "later" }));
            Assert.Equal("invalid-message-provider", await Refusal(Send with { Provider = "gemini" }));
            Assert.Equal("invalid-message-sender", await Refusal(Send with { SenderProvider = "gemini" }));
        });
    }

    [Fact]
    public void PausingDiscussionsSuppressesBothSignalAndInboxFeedsWithoutBlockingOrdinaryMessages() {
        var state = new CoordinationState { Policy = new(1, [new("mac", 1, 1, 4, 4096, ["fixture"])]) };
        var engine = new CoordinationEngine(state, DateTimeOffset.UtcNow);
        var sender = new CoordinationPrincipal("caller", "client", "unused", ["sample"], "pc");
        var host = new CoordinationPrincipal("host", "host", "unused", ["sample"], "mac");
        var request = Send with { Id = "peer-review-42", Provider = "claude", Mode = "queue" };
        var notice = request with { Id = "peer-" + new string('a', 64) };
        Assert.False(CoordinationThreadMessageOrigin.IsDiscussionNotice("peer-" + new string('A', 64)));
        engine.SendThreadMessage(notice, sender, false, discussion: true);
        state.Discussions["fixture"] = new(new("fixture", "sample", "test",
            new("pc", "codex", Sender), new("mac", "claude", Recipient), new("terms", "first", "second"),
            "revision", 1, 0, true, false, "open", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5), true),
            "key", null, [], [], notice.Id);
        engine.SendThreadMessage(request, sender, false);
        state.Policy = state.Policy with { Enabled = false };
        foreach (var session in new string?[] { null, Recipient })
            Assert.Equal(request.Id, Assert.Single(engine.ThreadMessagesToDeliver(host, 0, session).Items).Id);
        Assert.Equal("discussion-paused", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordThreadMessageDelivery(notice.Id, new("claim", "sending", CoordinationWakeDeliveryCommand.ClaudeMessageClaim) {
                QueueTranscriptStartByte = 0
            }, host)).Message);
        state.Policy = state.Policy with { Enabled = true };
        Assert.Equal(2, engine.ThreadMessagesToDeliver(host, 0, Recipient).Items.Length);
    }

    [Fact]
    public void OnlyAnUnprintedClaudeClaimCanReturnToTheFeedAfterTimeout() {
        var when = DateTimeOffset.UtcNow;
        var state = new CoordinationState { Policy = new(1, [new("mac", 1, 1, 4, 4096, ["fixture"]),
            new("pc", 1, 1, 4, 4096, ["fixture"])]) };
        var engine = new CoordinationEngine(state, when);
        var sender = new CoordinationPrincipal("caller", "client", "unused", ["sample"], "pc");
        var host = new CoordinationPrincipal("host", "host", "unused", ["sample"], "mac");
        var request = Send with { Provider = "claude", Mode = "queue" };
        engine.SendThreadMessage(request, sender, false);
        var claim = new CoordinationWakeDeliveryCommand("first", "sending", CoordinationWakeDeliveryCommand.ClaudeMessageClaim) {
            QueueTranscriptStartByte = 0
        };
        engine.RecordThreadMessageDelivery(request.Id, claim, host);
        var later = new CoordinationEngine(state, when.AddMinutes(state.Policy.Ask.DeliveryUnconfirmedMinutes + 1));
        later.ApplyWakes();
        var undo = new CoordinationWakeDeliveryCommand("first", "not-submitted", CoordinationWakeDeliveryCommand.ClaudeMessageQueued);
        void Reject(CoordinationWakeDeliveryCommand receipt, CoordinationPrincipal principal) =>
            Assert.Throws<CoordinationConflictException>(() => later.RecordThreadMessageDelivery(request.Id, receipt, principal));
        Reject(undo, host with { Id = "other" });
        Reject(undo with { AttemptId = "other" }, host);
        Reject(undo with { EvidenceRef = "other" }, host);
        Assert.Empty(later.ThreadMessagesToDeliver(host, 0, Recipient).Items);
        later.RecordThreadMessageDelivery(request.Id, undo, host);
        Assert.Equal(request.Id, Assert.Single(later.ThreadMessagesToDeliver(host, 0, Recipient).Items).Id);
        later.RecordThreadMessageDelivery(request.Id, claim with { AttemptId = "second" }, host);
        var second = undo with { AttemptId = "second" };
        later.RecordThreadMessageDelivery(request.Id, second with { Stage = "queued", QueueTranscriptStartByte = 0 }, host);
        Reject(second, host);
        later.RecordThreadMessageDelivery(request.Id, new("second", "observed", "claude-turn-" + Guid.NewGuid()), host);
        Reject(second, host);
        Assert.Empty(later.ThreadMessagesToDeliver(host, 0, Recipient).Items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedClaudeInboxClaimCanOnlyBeConfirmedAgainstItsOriginalAttempt(bool rolledBack) {
        var when = DateTimeOffset.UtcNow;
        var state = new CoordinationState { Policy = new(1, [new("mac", 1, 1, 4, 4096, ["fixture"]),
            new("pc", 1, 1, 4, 4096, ["fixture"])]) };
        var engine = new CoordinationEngine(state, when);
        var sender = new CoordinationPrincipal("caller", "client", "unused", ["sample"], "pc");
        var host = new CoordinationPrincipal("host", "host", "unused", ["sample"], "mac");
        var request = Send with { Provider = "claude", Mode = "queue" };
        engine.SendThreadMessage(request, sender, false);
        Assert.Empty(engine.ThreadMessagesToDeliver(host, 0, Sender).Items);
        Assert.Empty(engine.ThreadMessagesToDeliver(host with { Projects = ["other"] }, 0, Recipient).Items);
        const string attempt = "message-0123456789abcdef0123456789abcdef";
        var claim = new CoordinationWakeDeliveryCommand(attempt, "sending", CoordinationWakeDeliveryCommand.ClaudeMessageClaim) {
            QueueTranscriptStartByte = 900
        };
        engine.RecordThreadMessageDelivery(request.Id, claim, host);
        var responder = new CoordinationPrincipal("recipient", "client", "unused", ["sample"], "mac");
        var reply = new CoordinationThreadMessageReply("pending-reply", "response", "queue", "claude", Recipient);
        Assert.Throws<CoordinationConflictException>(() =>
            engine.ReplyToThreadMessage(request.Id, reply with { Mode = "now" }, responder, false));
        Assert.Equal("held", engine.ReplyToThreadMessage(request.Id, reply, responder, false).State);
        var waiting = state.ThreadMessages[reply.Id];
        Assert.Equal("waiting", waiting.State);
        Assert.Null(waiting.DueAtUtc);
        Assert.Null(waiting.Repo);
        Assert.Throws<CoordinationConflictException>(() => engine.RecordThreadMessageDelivery(request.Id,
            new(attempt, "submitted", "claude-turn-" + Guid.NewGuid()), host));
        var later = new CoordinationEngine(state, when.AddMinutes(state.Policy.Ask.DeliveryUnconfirmedMinutes + 1));
        later.ApplyWakes();
        if (rolledBack) {
            var message = state.ThreadMessages[request.Id];
            var legacy = message.Delivery! with { EvidenceRef = "delivery-unconfirmed" };
            foreach (var invalid in new[] {
                legacy with { QueueTranscriptStartByte = null }, legacy with { AttemptId = "hook-" + attempt[8..] },
                legacy with { AttemptId = "message-invalid" }, legacy with { EvidenceRef = "other" }
            }) Assert.Empty(CoordinationEngine.PendingClaudeMessages([message with { Delivery = invalid }], host, null, Recipient).Items);
            state.ThreadMessages[request.Id] = message with { Delivery = legacy };
        }
        Assert.Equal("uncertain", later.ThreadMessageStatus(request.Id, sender).State);
        Assert.Equal("held", later.ReplyToThreadMessage(request.Id, reply, responder, false).State);
        var senderHost = host with { Id = "pc-host", MachineId = "pc" };
        Assert.Empty(later.ThreadMessagesToDeliver(senderHost, 0).Items);
        Assert.Empty(later.ThreadMessagesToDeliver(host, 0, Recipient).Items);
        var pending = Assert.Single(CoordinationEngine.PendingClaudeMessages(state.ThreadMessages.Values, host, null, Recipient).Items);
        Assert.Equal(900, pending.Delivery!.QueueTranscriptStartByte);
        Assert.Throws<CoordinationConflictException>(() =>
            later.RecordThreadMessageDelivery(request.Id, claim with { AttemptId = "again" }, host));
        var observed = new CoordinationWakeDeliveryCommand(attempt, "observed", "claude-turn-" + Guid.NewGuid());
        Assert.Throws<CoordinationConflictException>(() =>
            later.RecordThreadMessageDelivery(request.Id, observed with { AttemptId = "wrong" }, host));
        later.RecordThreadMessageDelivery(request.Id, observed, host);
        Assert.Equal("delivered", later.ThreadMessageStatus(request.Id, sender).State);
        Assert.Equal(reply.Id, Assert.Single(later.ThreadMessagesToDeliver(senderHost, 0).Items).Id);
        Assert.Empty(CoordinationEngine.PendingClaudeMessages(state.ThreadMessages.Values, host, null, Recipient).Items);
    }

    [Fact]
    public async Task ClaudeAddressedDeliveryRequiresEnrollmentAndNativeObservationBeforeReleasingAReply() {
        var hostToken = new string('h', 32);
        var senderToken = new string('c', 32);
        var recipientToken = new string('m', 32);
        var sourceHostToken = new string('s', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("mac", 1, 1, 4, 4096, ["fixture"]), new("pc", 1, 1, 4, 4096, ["fixture"])]),
            Principals = [new("host", "host", hostToken, ["sample"], "mac"),
                new("source-host", "host", sourceHostToken, ["sample"], "pc"),
                new("target", "client", recipientToken, ["sample"], "mac"),
                new("source", "client", senderToken, ["sample"], "pc")]
        }, async (endpoint, settings, token) => {
            using var sender = LedgerReadClient.ForCoordination(new(endpoint, senderToken), LedgerTestLimits.Unhurried);
            using var recipient = LedgerReadClient.ForCoordination(new(endpoint, recipientToken), LedgerTestLimits.Unhurried);
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
            using var sourceHost = LedgerReadClient.ForCoordination(new(endpoint, sourceHostToken), LedgerTestLimits.Unhurried);
            var hostConfig = Path.Combine(settings.DataDirectory, "host.json");
            var agentConfig = Path.Combine(settings.DataDirectory, "agent.json");
            var transcript = Path.Combine(settings.DataDirectory, Recipient + ".jsonl");
            await File.WriteAllTextAsync(hostConfig, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, hostToken), LedgerJson.Options), token);
            await File.WriteAllTextAsync(agentConfig, JsonSerializer.Serialize(new {
                machineId = "mac", coordinationConfig = hostConfig, stateDirectory = settings.DataDirectory
            }), token);
            await File.WriteAllTextAsync(Path.Combine(settings.DataDirectory, "boot.json"), """{"BootId":"fixture-boot"}""", token);
            using var output = new StringWriter();
            async Task<int> Hook(string name, string? file = null, string? prompt = null, string? path = null, string session = Recipient) {
                output.GetStringBuilder().Clear();
                var input = JsonSerializer.Serialize(new { session_id = session, hook_event_name = name, file_path = file,
                    prompt, transcript_path = path, permission_mode = "default" });
                return await LedgerInbox.RunAsync(agentConfig, new StringReader(input), output, LedgerTestLimits.UnhurriedInbox);
            }
            var tools = new ThreadMessageTools(sender);
            Task<CoordinationThreadMessageStatus> Submit(bool apply) => tools.Send(Send.Id, Send.Project, Send.Machine, "claude",
                Recipient, Send.Text, "queue", apply, Sender, "codex", token);
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Submit(false));
            Assert.Empty((await host.ThreadMessagesAsync(0, token)).Items);
            Assert.Equal("accepted", (await Submit(true)).State);
            Assert.Empty((await host.WakesAsync(token)).Items);
            await host.ThreadMessageDeliveryAsync(Send.Id, new("check", "held", "claude-session-not-enrolled"), token);
            Assert.Equal(("held", "claude-session-not-enrolled"), await State(sender, Send.Id, token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                host.ThreadMessageDeliveryAsync(Send.Id, new("fake", "sending"), token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                host.ThreadMessageDeliveryAsync(Send.Id, new("fake", "sending", CoordinationWakeDeliveryCommand.ClaudeNativeClaim), token));
            Assert.Equal(0, await Hook("SessionStart"));
            var signal = LedgerInbox.WakeSignalPath(settings.DataDirectory, Recipient);
            Assert.Equal(0, await Hook("FileChanged", signal, session: Sender));
            Assert.Equal(2, await Hook("FileChanged", signal));
            var trigger = output.ToString().Trim();
            Assert.Contains("Ledger message signal", trigger);
            Assert.DoesNotContain(Send.Text, trigger);
            Assert.Equal(0, await Hook("UserPromptSubmit", prompt: trigger, path: Path.Combine(settings.DataDirectory, Sender + ".jsonl")));
            Assert.Empty(output.ToString());
            Assert.Equal(0, await Hook("UserPromptSubmit", prompt: "ordinary", path: transcript));
            Assert.DoesNotContain(Send.Text, output.ToString());
            Assert.Equal(0, await Hook("UserPromptSubmit", prompt: trigger, path: transcript));
            using var submitted = JsonDocument.Parse(output.ToString());
            var text = submitted.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
            Assert.Contains(Send.Text, text);
            Assert.Contains("[Ledger message receipt ", text);
            Assert.DoesNotContain("[Ledger wake receipt ", text);
            Assert.Equal(("queued", CoordinationWakeDeliveryCommand.ClaudeMessageQueued), await State(sender, Send.Id, token));
            Assert.Empty((await host.ThreadMessagesAsync(0, token)).Items);
            Assert.Equal(0, await Hook("FileChanged", signal));
            var replies = new ThreadMessageTools(recipient);
            Task<CoordinationThreadMessageStatus> Reply(string session) =>
                replies.Reply("reply", Send.Id, "answer", "queue", true, session, "claude", token);
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => Reply(Sender));
            Assert.Equal("held", (await Reply(Recipient)).State);
            Assert.Equal("awaiting-original-observation", (await recipient.ThreadMessageStatusAsync("reply", token)).Reason);
            Assert.Empty((await sourceHost.ThreadMessagesAsync(0, token)).Items);
            string Row(object row) => JsonSerializer.Serialize(row) + "\n";
            await File.WriteAllTextAsync(transcript, Row(new { type = "attachment", sessionId = Recipient, attachment = new {
                type = "hook_additional_context", hookEvent = "UserPromptSubmit", content = new[] { text }
            } }) + Row(new { type = "assistant", sessionId = Sender, uuid = Guid.NewGuid(), requestId = "wrong" }), token);
            Assert.Equal(0, await Hook("Stop", path: transcript));
            Assert.Equal("queued", (await sender.ThreadMessageStatusAsync(Send.Id, token)).State);
            Assert.Empty((await sourceHost.ThreadMessagesAsync(0, token)).Items);
            var turn = Guid.NewGuid();
            await File.AppendAllTextAsync(transcript, Row(new { type = "assistant", sessionId = Recipient, uuid = turn, requestId = "native" }), token);
            Assert.Equal(0, await Hook("Stop", path: transcript));
            Assert.Equal(("delivered", "claude-turn-" + turn), await State(sender, Send.Id, token));
            var returned = Assert.Single((await sourceHost.ThreadMessagesAsync(0, token)).Items);
            Assert.Equal(("reply", Sender, "codex"), (returned.Id, returned.SessionId, returned.Provider));
            Assert.Equal("accepted", (await Reply(Recipient)).State);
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

    // Protects messages to a chat the Codex app holds open: the app's queue takes the text once, the sender sees it as
    // queued until a turn has it, and neither a second send nor a cancel can follow.
    [Fact]
    public void AMessageLeftInTheCodexQueueStaysQueuedUntilItsTurnIsObserved() {
        var now = DateTimeOffset.UtcNow;
        var state = new CoordinationState { Policy = new(1, [new("mac", 1, 1, 4, 4096, ["fixture"]), new("pc", 1, 1, 4, 4096, ["fixture"])]) };
        var engine = new CoordinationEngine(state, now);
        var sender = new CoordinationPrincipal("caller", "client", "unused", ["sample"], "pc");
        var recipient = new CoordinationPrincipal("answerer", "client", "unused", ["sample"], "mac");
        var host = new CoordinationPrincipal("host", "host", "unused", ["sample"], "mac");
        var request = Send with { Mode = "queue" };
        engine.SendThreadMessage(request, sender, false);
        engine.RecordThreadMessageDelivery(request.Id, new("first", "sending"), host);
        // The recipient can answer within its turn, before the host has even recorded that it queued the message.
        Assert.Equal("held", engine.ReplyToThreadMessage(request.Id, new("early-reply", "Done", "queue", "codex", Recipient), recipient, false).State);
        engine.RecordThreadMessageDelivery(request.Id, new("first", "queued", "codex-queued-for-holder") { QueueSendStartedAtUtc = now }, host);

        Assert.Equal("queued", engine.ThreadMessageStatus(request.Id, sender).State);
        Assert.Empty(engine.ThreadMessagesToDeliver(host, 0).Items);
        var pending = Assert.Single(CoordinationEngine.WakesAwaitingCodexPickup(state, host, 0).Items);
        Assert.Equal((request.Id, (DateTimeOffset?)now), (pending.Id, pending.Delivery!.AtUtc));
        Assert.Empty(CoordinationEngine.WakesAwaitingCodexPickup(state, host with { Projects = ["other"] }, 0).Items);
        Assert.Throws<CoordinationConflictException>(() => engine.RecordThreadMessageDelivery(request.Id, new("second", "sending"), host));
        Assert.Equal("message-delivery-started",
            Assert.Throws<CoordinationConflictException>(() => engine.CancelThreadMessage(request.Id, sender)).Message);

        engine.RecordThreadMessageDelivery(request.Id, new("first", "observed", "codex-turn-7"), host);
        Assert.Equal("delivered", engine.ThreadMessageStatus(request.Id, sender).State);
        Assert.Equal("accepted", engine.ThreadMessageStatus("early-reply", recipient).State);
        Assert.Empty(CoordinationEngine.WakesAwaitingCodexPickup(state, host, 0).Items);

        // A message sent for now is never left in a queue.
        engine.SendThreadMessage(Send with { Id = "immediate" }, sender, false);
        // The machine has no heartbeat here, so the message is refused before a delivery could begin.
        Assert.Equal("refused", engine.ThreadMessageStatus("immediate", sender).State);
        Assert.Equal("message-already-closed",
            Assert.Throws<CoordinationConflictException>(() => engine.CancelThreadMessage("immediate", sender)).Message);

        // A receipt that says the turn started releases a reply just as reading that turn does.
        var started = request with { Id = "started" };
        engine.SendThreadMessage(started, sender, false);
        engine.RecordThreadMessageDelivery(started.Id, new("only", "sending"), host);
        engine.ReplyToThreadMessage(started.Id, new("quick-reply", "Done", "queue", "codex", Recipient), recipient, false);
        engine.RecordThreadMessageDelivery(started.Id, new("only", "submitted", "codex-turn-8"), host);
        Assert.Equal("accepted", engine.ThreadMessageStatus("quick-reply", recipient).State);
    }

    // Protects against a stale instruction arriving hours later: its sender can withdraw it while it waits.
    [Fact]
    public void OnlyTheSenderCanWithdrawAMessageThatHasNotBeenSent() {
        var state = new CoordinationState { Policy = new(1, [new("mac", 1, 1, 4, 4096, ["fixture"])]) };
        var engine = new CoordinationEngine(state, DateTimeOffset.UtcNow);
        var sender = new CoordinationPrincipal("caller", "client", "unused", ["sample"], "pc");
        var host = new CoordinationPrincipal("host", "host", "unused", ["sample"], "mac");
        var request = Send with { Mode = "queue" };
        engine.SendThreadMessage(request, sender, false);
        engine.RecordThreadMessageDelivery(request.Id, new("first", "sending"), host);
        Assert.Throws<CoordinationConflictException>(() => engine.CancelThreadMessage(request.Id, sender));
        engine.RecordThreadMessageDelivery(request.Id, new("first", "not-submitted", "codex-background-queue-busy"), host);
        Assert.Equal("message-not-found",
            Assert.Throws<CoordinationConflictException>(() => engine.CancelThreadMessage(request.Id, sender with { Id = "someone-else" })).Message);

        Assert.Equal(("cancelled", "cancelled-by-sender"), (engine.CancelThreadMessage(request.Id, sender).State, engine.CancelThreadMessage(request.Id, sender).Reason));
        Assert.Empty(engine.ThreadMessagesToDeliver(host, 0).Items);
        Assert.Throws<CoordinationConflictException>(() => engine.RecordThreadMessageDelivery(request.Id, new("late", "sending"), host));
    }
}
