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
        const string wakeId = "local-wake-during-stall";
        var desired = Guid.NewGuid().ToString("D");
        var wakeSession = Guid.NewGuid().ToString("D");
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
                    var recipient = new CoordinationReturnBinding("claude-desired", machine, "claude", desired, source);
                    var request = new CoordinationRequest(id, "goal", "help", "reservation", machine, null, new(AgentSlots: 1),
                        source, [], 1, "authorization", ReturnTo: recipient);
                    state.Goals["goal"] = new("goal", machine + "-sessions", 1, false, false, "authorization", ["result"], ControlRevision: 1);
                    state.Work[id] = new CoordinationWork(request, machine + "-sessions", 1, "succeeded", now, Generation: 1,
                        Machine: machine, GrantId: "grant", ResultRef: result.ResultRef) { Origin = "ask" };
                    state.ResultOutbox[id] = new(id, 1, result.ResultRef, source, recipient);
                    state.Goals["paused"] = state.Goals["goal"] with { Id = "paused", Paused = true };
                    state.Work["paused-ask"] = state.Work[id] with { Request = request with { Id = "paused-ask", GoalId = "paused" } };
                    state.ResultOutbox["paused-ask"] = state.ResultOutbox[id] with { RequestId = "paused-ask" };
                    state.Questions[id + "#1"] = new(id, 1, 1, "notice", "Local result notice", now, Order: 2);
                    state.Wakes[wakeId] = new(wakeId, "fixture", machine, "claude", wakeSession, null, "Wake locally", null, null,
                        now, now, now, State: "due", Outcome: "Fixture timer elapsed", Order: 3);
                    state.Sequence = 3;
                    return true;
                }, now);
            }
            File.WriteAllText(Path.Combine(settings.StateDirectory, "boot.json"), """{"BootId":"shared-boot"}""");
            var config = Path.Combine(path, "agent.json");
            File.WriteAllText(config, JsonSerializer.Serialize(settings, LedgerJson.Options));
            await using var local = await LocalCoordination.StartAsync(settings, CancellationToken.None);
            Assert.NotNull(local);
            using var host = LedgerReadClient.ForCoordination(new(local.Endpoint, local.HostToken), LedgerTestLimits.Unhurried);
            await host.HostAsync(new(machine, "shared-boot", DateTimeOffset.UtcNow, ["reservation"]));

            // A paused ask's result isn't offered: its host would be refused on every attempt.
            Assert.Equal(id, Assert.Single((await host.ResultsAsync(0, "claude", desired)).Items).RequestId);

            // The agent's signal alone starts the turn that collects the result; nothing is claimed until that turn.
            using var resultTrigger = new StringWriter();
            Assert.Equal(2, await LedgerInbox.RunAsync(config, new StringReader(JsonSerializer.Serialize(new { session_id = desired,
                hook_event_name = "FileChanged", file_path = LedgerInbox.WakeSignalPath(settings.StateDirectory, desired) })), resultTrigger, LedgerTestLimits.UnhurriedInbox));
            Assert.DoesNotContain("Local helper result", resultTrigger.ToString(), StringComparison.Ordinal);
            Assert.Single((await host.ResultsAsync(0, "claude", desired)).Items);

            var transcript = Path.Combine(path, desired + ".jsonl");
            var payload = JsonSerializer.Serialize(new { session_id = desired,
                hook_event_name = "UserPromptSubmit", prompt = resultTrigger.ToString() });
            using var output = new StringWriter();
            await LedgerInbox.RunAsync(config, new StringReader(payload), output, LedgerTestLimits.UnhurriedInbox);
            Assert.Contains("Local helper result", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Local result notice", output.ToString(), StringComparison.Ordinal);
            Assert.Empty((await host.QuestionsAsync(0, "claude", desired)).Items);
            var recorded = await host.RequestAsync(id);
            Assert.Equal("uncertain", recorded.Result?.State);
            var context = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString();
            var stop = JsonSerializer.Serialize(new { session_id = desired, transcript_path = transcript, hook_event_name = "Stop" });
            File.WriteAllText(transcript, JsonSerializer.Serialize(new { type = "attachment", sessionId = desired, attachment =
                new { type = "hook_additional_context", hookEvent = "UserPromptSubmit", content = new[] { context } } }) + "\n");
            await LedgerInbox.RunAsync(config, new StringReader(stop), TextWriter.Null, LedgerTestLimits.UnhurriedInbox);
            Assert.Null((await host.RequestAsync(id)).Result?.ConsumedAtUtc);
            File.AppendAllText(transcript, JsonSerializer.Serialize(new { type = "assistant", sessionId = desired,
                uuid = Guid.NewGuid(), requestId = "native" }) + "\n");
            await LedgerInbox.RunAsync(config, new StringReader(stop), TextWriter.Null, LedgerTestLimits.UnhurriedInbox);
            var delivered = await host.RequestAsync(id);
            Assert.Equal("submitted", delivered.Result?.State);
            Assert.Equal("submitted", Assert.Single(delivered.Questions!).Delivery?.Stage);
            using var repeated = new StringWriter();
            await LedgerInbox.RunAsync(config, new StringReader(payload), repeated, LedgerTestLimits.UnhurriedInbox);
            Assert.Empty(repeated.ToString());

            using var stalledShared = new TcpListener(IPAddress.Loopback, 0);
            stalledShared.Start();
            var sharedPort = ((IPEndPoint)stalledShared.LocalEndpoint).Port;
            File.WriteAllText(settings.CoordinationConfig, JsonSerializer.Serialize(
                new CoordinationClientSettings($"http://127.0.0.1:{sharedPort}/", new string('x', 32)), LedgerJson.Options));
            var wakePayload = JsonSerializer.Serialize(new { session_id = wakeSession, hook_event_name = "FileChanged",
                file_path = LedgerInbox.WakeSignalPath(settings.StateDirectory, wakeSession) });
            using var trigger = new StringWriter();
            Assert.Equal(2, await LedgerInbox.RunAsync(config, new StringReader(wakePayload), trigger, LedgerTestLimits.UnhurriedInbox));
            Assert.NotEmpty(trigger.ToString());
            Assert.Null(Assert.Single((await host.WakesAsync(sessionId: wakeSession)).Items).Delivery);

            // A store that doesn't answer leaves a note for the agent; one that has nothing doesn't. Only the limits can end
            // these two runs, so they are short.
            var impatient = LedgerTestLimits.UnhurriedInbox with { Stores = TimeSpan.FromSeconds(1), Wakes = TimeSpan.FromSeconds(1) };
            var missed = LedgerInbox.MissedPickupPath(settings.StateDirectory, desired)!;
            Directory.CreateDirectory(Path.GetDirectoryName(missed)!);
            File.WriteAllText(LedgerInbox.WakeSignalPath(settings.StateDirectory, desired)!, "");
            await LedgerInbox.RunAsync(config, new StringReader(payload), repeated, impatient);
            Assert.True(File.Exists(missed));
            File.Delete(missed);
            // The same goes for the check that decides whether to start a turn at all.
            var probe = JsonSerializer.Serialize(new { session_id = desired, hook_event_name = "FileChanged",
                file_path = LedgerInbox.WakeSignalPath(settings.StateDirectory, desired) });
            Assert.Equal(0, await LedgerInbox.RunAsync(config, new StringReader(probe), repeated, impatient));
            Assert.True(File.Exists(missed));
            File.Delete(missed);
            File.WriteAllText(settings.CoordinationConfig, JsonSerializer.Serialize(
                new CoordinationClientSettings(local.Endpoint, local.HostToken), LedgerJson.Options));
            await LedgerInbox.RunAsync(config, new StringReader(payload), repeated, LedgerTestLimits.UnhurriedInbox);
            Assert.Equal(0, await LedgerInbox.RunAsync(config, new StringReader(probe), repeated, LedgerTestLimits.UnhurriedInbox));
            Assert.False(File.Exists(missed));
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(path); }
    }

    private static int FreePort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task ClaudeWakeWaitsForItsNativeTurnAfterTheMatchingFileSignal() {
        const string machine = "synthetic-machine";
        const string wakeId = "native-claude-wake";
        const int earlierWakes = 18;
        var session = Guid.NewGuid().ToString("D");
        var batchSession = Guid.NewGuid().ToString("D");
        var earlierTurn = Guid.NewGuid().ToString("D");
        var hostToken = new string('h', 32);
        var clientToken = new string('c', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new(machine, 1, 1, 4, 4096, ["fixture"])]),
            Principals = [new("host", "host", hostToken, [], machine), new("client", "client", clientToken, [], machine)]
        }, async (endpoint, settings, token) => {
            using var client = LedgerReadClient.ForCoordination(new(endpoint, clientToken), LedgerTestLimits.Unhurried);
            var hostConfig = Path.Combine(settings.DataDirectory, "host.json");
            var agentConfig = Path.Combine(settings.DataDirectory, "agent.json");
            await File.WriteAllTextAsync(hostConfig, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, hostToken), LedgerJson.Options), token);
            await File.WriteAllTextAsync(agentConfig, JsonSerializer.Serialize(new {
                machineId = machine, coordinationConfig = hostConfig, stateDirectory = settings.DataDirectory
            }), token);
            await File.WriteAllTextAsync(Path.Combine(settings.DataDirectory, "boot.json"), """{"BootId":"fixture-boot"}""", token);
            using var output = new StringWriter();
            async Task<int> Invoke(string name, string? file = null, string? prompt = null, string? transcript = null, string? targetSession = null) {
                output.GetStringBuilder().Clear();
                var payload = JsonSerializer.Serialize(new {
                    session_id = targetSession ?? session, hook_event_name = name, file_path = file, prompt, transcript_path = transcript
                });
                return await LedgerInbox.RunAsync(agentConfig, new StringReader(payload), output, LedgerTestLimits.UnhurriedInbox);
            }
            Assert.Equal(0, await Invoke("SessionStart"));
            using var enrollment = JsonDocument.Parse(output.ToString());
            var signal = enrollment.RootElement.GetProperty("hookSpecificOutput").GetProperty("watchPaths")[0].GetString()!;
            Assert.True(File.Exists(signal));
            Assert.Equal(0, await Invoke("CwdChanged"));
            using var changed = JsonDocument.Parse(output.ToString());
            var changeOutput = changed.RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("CwdChanged", changeOutput.GetProperty("hookEventName").GetString());
            Assert.Equal(signal, changeOutput.GetProperty("watchPaths")[0].GetString());
            Assert.Equal(0, await Invoke("FileChanged", Path.ChangeExtension(signal, ".other")));
            Assert.Empty(output.ToString());
            var due = await client.WakeStatusAsync(wakeId, token);
            Assert.Equal("due", due.State);
            Assert.Null(due.Delivery);

            Assert.Equal(2, await Invoke("FileChanged", signal));
            var trigger = output.ToString().Trim();
            Assert.NotEmpty(trigger);
            Assert.DoesNotContain("Wake fixture résumé", trigger, StringComparison.Ordinal);
            Assert.Null((await client.WakeStatusAsync(wakeId, token)).Delivery);

            var transcript = Path.Combine(settings.DataDirectory, session + ".jsonl");
            var earlierAttachment = JsonSerializer.Serialize(new {
                type = "attachment", sessionId = session,
                attachment = new {
                    type = "hook_additional_context", hookEvent = "UserPromptSubmit",
                    content = new[] { "[Ledger wake receipt earlier-attempt-1]" }
                }
            });
            var earlierAssistant = JsonSerializer.Serialize(new {
                type = "assistant", sessionId = session, uuid = earlierTurn, requestId = "earlier-provider-request"
            });
            var olderRow = JsonSerializer.Serialize(new { type = "user", sessionId = session, fixture = new string('a', 530_000) }) + "\n";
            await File.WriteAllTextAsync(transcript, earlierAttachment + "\n" + earlierAssistant + "\n" + olderRow, token);
            Assert.Equal(0, await Invoke("UserPromptSubmit", prompt: trigger, transcript: transcript));
            using var submitted = JsonDocument.Parse(output.ToString());
            var context = submitted.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString();
            Assert.Contains("Wake fixture résumé", context, StringComparison.Ordinal);
            var queued = await client.WakeStatusAsync(wakeId, token);
            Assert.Equal("queued", queued.State);
            Assert.Equal("claude-hook-rewake", queued.Delivery?.EvidenceRef);
            Assert.Equal(new FileInfo(transcript).Length, queued.Delivery?.QueueTranscriptStartByte);
            Assert.Equal(0, await Invoke("FileChanged", signal));
            Assert.Empty(output.ToString());

            var attachment = JsonSerializer.Serialize(new {
                type = "attachment", sessionId = session,
                attachment = new {
                    type = "hook_additional_context", hookEvent = "UserPromptSubmit",
                    content = new[] { context, new string('c', 530_000) }
                }
            });
            await File.AppendAllTextAsync(transcript, attachment + "\n", token);
            Assert.Equal(0, await Invoke("Stop", transcript: transcript));
            Assert.Equal("queued", (await client.WakeStatusAsync(wakeId, token)).State);
            Assert.Equal("claude-turn-" + earlierTurn, (await client.WakeStatusAsync("earlier-wake-1", token)).Delivery?.EvidenceRef);

            var turn = Guid.NewGuid().ToString("D");
            await File.AppendAllTextAsync(transcript, JsonSerializer.Serialize(new {
                type = "assistant", sessionId = session, uuid = turn, requestId = "fixture-provider-request"
            }) + "\n", token);
            await File.AppendAllTextAsync(transcript, JsonSerializer.Serialize(new {
                type = "user", sessionId = session, fixture = new string('b', 530_000)
            }) + "\n", token);
            // No Stop after the assistant wrote its turn. Resuming must recover without another delivery.
            Assert.Equal(0, await Invoke("SessionStart", transcript: transcript));
            var delivered = await client.WakeStatusAsync(wakeId, token);
            Assert.Equal("delivered", delivered.State);
            Assert.Equal(queued.Delivery?.AttemptId, delivered.Delivery?.AttemptId);
            Assert.Equal("claude-turn-" + turn, delivered.Delivery?.EvidenceRef);
            Assert.Equal("queued", (await client.WakeStatusAsync("earlier-wake-18", token)).State);
            Assert.Equal(0, await Invoke("Stop", transcript: transcript));
            Assert.Equal(delivered.Delivery, (await client.WakeStatusAsync(wakeId, token)).Delivery);

            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
            var lateReceipt = await host.WakeDeliveryAsync("earlier-wake-1", new("earlier-attempt-1", "queued", "claude-hook-rewake"), token);
            Assert.Equal("claude-turn-" + earlierTurn, lateReceipt.Delivery?.EvidenceRef);

            Assert.Equal("due", (await client.WakeStatusAsync("long-wake-a", token)).State);
            Assert.Equal("due", (await client.WakeStatusAsync("long-wake-b", token)).State);
            Assert.Equal(0, await Invoke("UserPromptSubmit", prompt: trigger, targetSession: batchSession));
            using var bounded = JsonDocument.Parse(output.ToString());
            var batchContext = bounded.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
            Assert.True(batchContext.Length <= 10_000);
            var first = await client.WakeStatusAsync("long-wake-a", token);
            var second = await client.WakeStatusAsync("long-wake-b", token);
            Assert.Equal("queued", first.State);
            Assert.Contains(first.Prompt, batchContext, StringComparison.Ordinal);
            Assert.Contains("[Ledger wake receipt " + first.Delivery!.AttemptId + "]", batchContext, StringComparison.Ordinal);
            Assert.Equal("due", second.State);
            Assert.Null(second.Delivery);
            Assert.DoesNotContain(second.Prompt, batchContext, StringComparison.Ordinal);
        }, initialize: (_, state) => {
            var readyAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            for (var order = 1; order <= earlierWakes; order++) {
                var earlierId = "earlier-wake-" + order;
                var preReceipt = order == 1;
                state.Wakes[earlierId] = new(earlierId, "client", machine, "claude", session, null, "Earlier wake", null, null,
                    readyAt, readyAt, readyAt, State: preReceipt ? "due" : "uncertain", Order: order,
                    Delivery: new("earlier-attempt-" + order, preReceipt ? "sending" : "uncertain", "host",
                        preReceipt ? CoordinationWakeDeliveryCommand.ClaudeNativeClaim : "claude-hook-rewake", readyAt) {
                        QueueTranscriptStartByte = order == 1 ? 0 : order * 32
                    });
            }
            state.Wakes[wakeId] = new(wakeId, "client", machine, "claude", session.ToUpperInvariant(), null, "Wake fixture résumé", null, null,
                readyAt, readyAt, readyAt, State: "due", Outcome: "Fixture timer elapsed", Order: earlierWakes + 1);
            state.Sequence = earlierWakes + 1;
            foreach (var suffix in new[] { "a", "b" }) {
                var longId = "long-wake-" + suffix;
                state.Wakes[longId] = new(longId, "client", machine, "claude", batchSession, null, "Long prompt " + suffix + new string('x', 8100),
                    null, null, readyAt, readyAt, readyAt, State: "due", Outcome: "Fixture timer elapsed", Order: ++state.Sequence);
            }
        });
    }

    [Fact]
    public async Task StopContinuesPastEightUnmatchedMessagePagesAndStillChecksNewestReceipts() {
        const string machine = "synthetic-machine";
        const int newest = 145;
        var hostToken = new string('h', 32);
        var clientToken = new string('c', 32);
        var session = Guid.NewGuid().ToString("D");
        var sender = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        string Attempt(int order) => "message-" + order.ToString("x32");
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new(machine, 1, 1, 4, 4096, ["fixture"])]),
            Principals = [new("host", "host", hostToken, ["sample"], machine), new("client", "client", clientToken, ["sample"], machine)]
        }, async (endpoint, settings, token) => {
            using var client = LedgerReadClient.ForCoordination(new(endpoint, clientToken), LedgerTestLimits.Unhurried);
            var hostConfig = Path.Combine(settings.DataDirectory, "host.json");
            var agentConfig = Path.Combine(settings.DataDirectory, "agent.json");
            var transcript = Path.Combine(settings.DataDirectory, session + ".jsonl");
            await File.WriteAllTextAsync(hostConfig, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, hostToken), LedgerJson.Options), token);
            await File.WriteAllTextAsync(agentConfig, JsonSerializer.Serialize(new {
                machineId = machine, coordinationConfig = hostConfig, stateDirectory = settings.DataDirectory
            }), token);
            var stop = JsonSerializer.Serialize(new { session_id = session, hook_event_name = "Stop", transcript_path = transcript });
            async Task Confirm() => Assert.Equal(0, await LedgerInbox.RunAsync(agentConfig, new StringReader(stop), TextWriter.Null, LedgerTestLimits.UnhurriedInbox));
            async Task<string> Status(string id) => (await client.ThreadMessageStatusAsync(id, token)).State;
            string Evidence(int order) => JsonSerializer.Serialize(new {
                type = "attachment", sessionId = session, attachment = new {
                    type = "hook_additional_context", hookEvent = "UserPromptSubmit",
                    content = new[] { "[Ledger message receipt " + Attempt(order) + "]" }
                }
            }) + "\n" + JsonSerializer.Serialize(new {
                type = "assistant", sessionId = session, uuid = Guid.NewGuid(), requestId = "provider-" + order
            }) + "\n";

            await File.WriteAllTextAsync(transcript, Evidence(1), token);
            await Confirm();
            Assert.Equal("queued", await Status("item-1"));
            Assert.Equal("held", await Status("reply"));
            await File.AppendAllTextAsync(transcript, Evidence(newest), token);
            await Confirm();
            Assert.Equal("delivered", await Status("item-1"));
            Assert.Equal("delivered", await Status("item-" + newest));
            Assert.Equal("accepted", await Status("reply"));
            Assert.Equal("queued", await Status("item-70"));
            // End of feed wraps the next bounded pass back to the middle of the backlog.
            await File.AppendAllTextAsync(transcript, Evidence(70), token);
            await Confirm();
            Assert.Equal("delivered", await Status("item-70"));
        }, (_, state) => {
            for (var order = 1; order <= newest; order++) {
                var id = "item-" + order;
                state.ThreadMessages[id] = new(id, "client", machine, "claude", session, null, "pending", null, null,
                    now, now, now.AddHours(1), State: "uncertain", Delivery: new(Attempt(order), "uncertain", "host",
                        CoordinationWakeDeliveryCommand.ClaudeMessageQueued, now) { QueueTranscriptStartByte = 0 },
                    Order: order, ClosedAtUtc: now) { Message = new("sample", machine, "codex", sender, "queue") };
            }
            state.ThreadMessages["reply"] = new("reply", "client", machine, "codex", sender, null, "response", null, null,
                now, null, now.AddHours(1), State: "waiting", Order: newest + 1) {
                Message = new("sample", machine, "claude", session, "queue", "item-1")
            };
            state.Sequence = newest + 1;
        });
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
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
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
            await LedgerInbox.RunAsync(agent, new StringReader("""{"session_id":"central-only","hook_event_name":"UserPromptSubmit"}"""), output, LedgerTestLimits.UnhurriedInbox);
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
                state.Goals[request.GoalId] = new(request.GoalId, "sessions", 1, false, false, request.AuthorizationRef, ["result"], ControlRevision: request.ControlRevision);
                state.Work[id] = new(request, "sessions", number, "succeeded", now, Generation: 1, Machine: machine);
                if (number < 133) state.ResultOutbox[id] = new(id, 1, "result", source, recipient);
                state.Questions[id + "#1"] = new(id, 1, 1, "notice", "Test notice", now, Order: number);
            }
            state.Sequence = 133;
        });
    }
}
