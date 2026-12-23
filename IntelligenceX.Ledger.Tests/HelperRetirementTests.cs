using System.Text.Json;
using System.Text.Json.Nodes;
using DBAClientX;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Mcp;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Telemetry.Agents;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class HelperRetirementTests : IDisposable {
    private readonly string _root = LedgerTestPaths.NewDirectory("helper-retirement");
    private readonly HelperRetirement _helper = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "result-1");

    [Fact]
    public void HelperAuthorityRequiresAnExactAcceptedTurnAndNativeLineage() {
        var thread = _helper.Thread;
        var turn = _helper.Turn.ToString("D");
        Assert.True(_helper.ValidFor(thread, turn));
        Assert.False(_helper.ValidFor(thread, Guid.NewGuid().ToString("D")));
        Assert.False(_helper.ValidFor(Guid.NewGuid(), turn));
        Assert.False((_helper with { Requester = thread }).ValidFor(thread, turn));
        Assert.False((_helper with { AcceptedResult = "new\nresult" }).ValidFor(thread, turn));
        Assert.False(_helper.Matches("user", "vscode", "codex-bridge-metadata", null));
        Assert.False(_helper.Matches("automation", "vscode", "codex-bridge-metadata", null));
        Assert.False(_helper.Matches(null, "vscode", "Codex Desktop", null));
        Assert.False(_helper.Matches(null, "vscode", "codex-bridge-metadata", Guid.NewGuid().ToString()));
        Assert.True(_helper.Matches(null, "vscode", "codex-bridge-metadata", null));
        var source = JsonSerializer.Serialize(new { subagent = new { thread_spawn = new { parent_thread_id = _helper.Requester } } });
        Assert.True(_helper.Matches("subagent", source, "Codex Desktop", null));
        Assert.False((_helper with { Requester = Guid.NewGuid() }).Matches("subagent", source, "Codex Desktop", null));
    }

    [Fact]
    public async Task BoundBridgeRegistrationIsArchiveOnlyAndRetainsItsReceiptThroughWriterRefusal() {
        var settings = new ReporterSettings {
            Endpoint = "http://127.0.0.1:1", Token = new('t', 32), MachineId = "fixture", ReporterId = "fixture",
            SpoolDirectory = Directory.CreateDirectory(Path.Combine(_root, "spool")).FullName
        };
        var queue = new DeferredArchiveStore(settings, codexHome: _root);
        var thread = _helper.Thread;
        var turn = _helper.Turn.ToString();
        var chat = new AgentSessionState {
            Provider = "codex", Id = thread.ToString(), SessionSource = "vscode", SourceRootId = DeferredCodexArchive.NativeSourceRoot(),
            WorkingDirectory = _root, ArchiveStateKnown = true, Title = "Auto: untrusted"
        };
        using var database = new SQLite();
        await using var writer = await database.OpenSessionAsync(Path.Combine(_root, "state_5.sqlite"));
        await writer.ExecuteNonQueryAsync("CREATE TABLE threads(id TEXT PRIMARY KEY, cwd TEXT, archived INTEGER, thread_source TEXT, source TEXT, originator TEXT, attached_thread_parent_id TEXT)");
        await writer.ExecuteNonQueryAsync("INSERT INTO threads VALUES (@id, @cwd, 0, NULL, 'vscode', 'Codex Desktop', NULL)",
            new Dictionary<string, object?> { ["id"] = chat.Id, ["cwd"] = _root });
        Task<DeferredArchiveRequest> Register(HelperRetirement? accepted, bool delete = false) =>
            queue.EnqueueAsync(thread, chat, turn, null, [], CancellationToken.None, delete, accepted);
        Assert.Equal("not-registered", LocalArchiveTools.Read(settings.SpoolDirectory, thread).State);
        await Assert.ThrowsAsync<InvalidDataException>(() => Register(_helper));
        await writer.ExecuteNonQueryAsync("UPDATE threads SET originator='codex-bridge-metadata'");
        await Assert.ThrowsAsync<InvalidDataException>(() => Register(_helper));
        var directory = Directory.CreateDirectory(Path.Combine(_root, ".ix-helper-bindings"));
        var record = Path.Combine(directory.FullName, thread + ".json");
        await File.WriteAllTextAsync(record, JsonSerializer.Serialize(new { thread, requester = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register(_helper));
        await File.WriteAllTextAsync(record, JsonSerializer.Serialize(new { thread, requester = _helper.Requester }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register(null));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register(_helper, true));
        var job = await Register(_helper);
        Assert.Equal(job.RequestId, (await Register(_helper)).RequestId);
        await Assert.ThrowsAsync<InvalidDataException>(() => Register(_helper with { AcceptedResult = "result-2" }));
        var now = DateTimeOffset.UtcNow;
        await queue.SweepAsync((_, attempt) => {
            attempt.RecordSending();
            return Task.FromResult("waiting-for-writer");
        }, now, CancellationToken.None);
        var status = LocalArchiveTools.Read(settings.SpoolDirectory, thread);
        Assert.True(status.Helper);
        Assert.Equal("waiting-for-writer", status.State);
        Assert.NotNull(status.RetryAtUtc);
        Assert.Equal(job.RequestId, status.RequestId);
        var restarted = new DeferredArchiveStore(settings);
        await restarted.SweepAsync((request, _) => {
            Assert.Equal(_helper, request.Helper);
            Assert.False(request.DeleteWorktree);
            return Task.FromResult("archived");
        }, now.AddHours(1), CancellationToken.None);
        Assert.Equal("archived", LocalArchiveTools.Read(settings.SpoolDirectory, thread).State);
        Assert.Throws<InvalidDataException>(() => restarted.RequestWorktreeDeletion(thread, job.RequestId));
        await writer.ExecuteNonQueryAsync("UPDATE threads SET archived=1");
        Assert.False(await _helper.ConfirmAsync(_root, CancellationToken.None, _root));
        Assert.True(await _helper.ConfirmAsync(_root, CancellationToken.None, _root, archived: true));
        await File.WriteAllTextAsync(record, JsonSerializer.Serialize(new { thread, requester = Guid.NewGuid() }));
        Assert.False(await _helper.ConfirmAsync(_root, CancellationToken.None, _root, archived: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedHelperCheckoutOnlyHoldsForNativeManagement(bool managed) {
        var target = new ArchiveCleanupRegistration(_helper.Thread, "test", "root", DateTimeOffset.UtcNow, _root, _root, []);
        var job = new DeferredArchiveRequest(Guid.NewGuid(), target, _helper.Turn.ToString("D"), null) { Helper = _helper };
        Task<JsonElement> Call(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            Assert.Equal("thread/attachment/list", method);
            return Task.FromResult(JsonSerializer.SerializeToElement(new {
                data = new[] { new { attachmentType = "worktree", identityKey = _root, payload = new { managed } } },
                nextCursor = (string?)null
            }));
        }
        Assert.Equal(managed, await DeferredCodexArchive.WorktreeHeldAsync(Call, job, _root, new(default, () => { }, () => { })));
    }

    [Theory]
    [InlineData(true, false, "archived")]
    [InlineData(false, false, "checkpoint-changed")]
    [InlineData(true, true, "archive-unconfirmed")]
    public async Task DeferredHelperRequiresTheAcceptedTurnEvenWhenAlreadyArchived(bool same, bool restored, string expected) {
        var reads = 0;
        var target = new ArchiveCleanupRegistration(_helper.Thread, "test", "root", DateTimeOffset.UtcNow, _root, null, []);
        var job = new DeferredArchiveRequest(Guid.NewGuid(), target, _helper.Turn.ToString("D"), null) { Helper = _helper };
        Task<JsonElement> Call(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) =>
            Task.FromResult(method == "thread/list"
                ? JsonSerializer.SerializeToElement(new { data = restored && ++reads > 1 ? [] : new[] { new { id = _helper.Thread, cwd = _root } }, nextCursor = (string?)null })
                : JsonSerializer.SerializeToElement(new {
                    data = new[] { new { id = same ? _helper.Turn : Guid.NewGuid(), status = "completed", completedAt = 123 } }
                }));
        Assert.Equal(expected, await DeferredCodexArchive.ConfirmArchiveAsync(Call, job, new(default, () => { }, () => { })));
    }

    [Theory]
    [InlineData(0, null, true)]
    [InlineData(0, "more", false)]
    [InlineData(1, null, false)]
    public async Task NeverStartedHelpersRequireAnExplicitEmptyNativeHistory(int count, string? cursor, bool expected) {
        var run = new RunRecord {
            RequestId = "r", Generation = 1, GrantId = "grant", Workspace = _root, ThreadId = _helper.Thread.ToString(),
            Bound = true, Submitted = true, KnownTurns = 0, Phase = "done", ResultRef = "result"
        };
        Assert.Null(CodexRunner.ArchiveTurn(run with { Started = true }));
        Assert.Null(CodexRunner.ArchiveTurn(run with { PendingSucceeded = true }));
        Assert.Null(CodexRunner.ArchiveTurn(run with { KnownTurns = null }));
        Assert.Equal("", CodexRunner.ArchiveTurn(run));
        var sends = 0;
        Task<JsonElement> Call(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            if (method == "thread/archive") sends++;
            object result = method switch {
                "thread/queue/list" => new { data = Array.Empty<string>(), nextCursor = (string?)null },
                "thread/read" => new { thread = new { id = run.ThreadId, cwd = run.Workspace } },
                "thread/turns/list" => new { data = Enumerable.Repeat("turn", count).ToArray(), nextCursor = cursor },
                "thread/archive" => new { },
                "thread/list" => new { data = new[] { new { id = run.ThreadId, cwd = _root, status = new { type = "notLoaded" } } }, nextCursor = (string?)null },
                _ => throw new Xunit.Sdk.XunitException(method)
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }
        var hold = await CodexRunner.ArchiveHelperAsync(Call, run, _ => { }, CancellationToken.None);
        Assert.Equal(expected ? null : "archive-checkpoint-changed", hold);
        Assert.Equal(expected ? 1 : 0, sends);
    }

    // Codex continues a chat toward a goal after the helper has answered. Those turns carry no user message, unlike one from
    // someone who reopened the chat.
    [Theory]
    [InlineData("agentMessage", "completed", "last")]
    [InlineData(null, "interrupted", "last")]
    [InlineData("userMessage", "completed", null)]
    [InlineData("agentMessage", "inProgress", null)]
    public async Task RetirementFollowsTurnsCodexContinuedByItselfButNotAReopenedChat(string? item, string status, string? expected) {
        object Turn(string id, string? type, string state) => new { id, status = state, clientTurnId = (string?)null, itemsView = "summary",
            items = type is null ? [] : new[] { new { type } } };
        Task<JsonElement> Call(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            Assert.Equal("thread/turns/list", method);
            return Task.FromResult(JsonSerializer.SerializeToElement(parameters!["cursor"] is null
                ? new { data = new[] { Turn("last", "agentMessage", "completed"), Turn("wake", "userMessage", "completed"), Turn("middle", item, status) }, nextCursor = "older" }
                : new { data = new[] { Turn("result", "userMessage", "completed") }, nextCursor = "oldest" }));
        }
        Assert.Equal(expected, await CodexRunner.LaterArchiveTurnAsync(Call, "thread", "result", ["wake"], CancellationToken.None));
    }

    [Theory]
    [InlineData("question", false)]
    [InlineData("question", true)]
    [InlineData("turn", false)]
    public void CancellationDuringPauseRetainsTheLastTurnAcrossRestart(string phase, bool legacy) {
        var id = _helper.Turn.ToString();
        var run = new RunRecord {
            RequestId = "paused", Generation = 1, GrantId = "grant", Workspace = _root, ThreadId = _helper.Thread.ToString(),
            Started = true, TurnId = id, Phase = phase, UsageTurn = phase == "question" ? id : null
        };
        var paused = legacy ? run with { TurnId = null } : run.PauseCodexTurn();
        (paused with { Phase = "done" }).Save(_root);
        var restored = RunRecord.Load(_root, run.RequestId, run.Generation)!;
        Assert.Null(restored.TurnId);
        Assert.Equal(id, CodexRunner.ArchiveTurn(restored));
        var resumed = restored with { TurnId = "new-turn" };
        Assert.Equal("new-turn", CodexRunner.ArchiveTurn(resumed));
        Assert.Equal("new-turn", CodexRunner.ArchiveTurn(resumed.PauseCodexTurn()));
    }

    [Theory]
    [InlineData(true, false, false, "archive-waiting-queue")]
    [InlineData(false, true, false, "archive-checkpoint-changed")]
    [InlineData(false, false, true, "archive-waiting-writer")]
    [InlineData(false, false, false, "archive-unconfirmed")]
    [InlineData(false, false, false, "archive-waiting-connection")]
    public async Task ManagedArchiveWaitsForEmptyQueueAndOriginalTurnAndDoesNotResendUncertainCalls(
        bool queued, bool resumed, bool refused, string expected) {
        var run = new RunRecord {
            RequestId = "r", Generation = 1, GrantId = "grant", Workspace = _root, ThreadId = _helper.Thread.ToString(),
            TurnId = _helper.Turn.ToString(), Started = true
        };
        if (resumed) run = run.PauseCodexTurn() with { Phase = "done" };
        var sent = 0;
        Task<JsonElement> Call(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            if (method == "thread/archive") {
                Assert.True(run.ArchiveSubmitting);
                sent++;
                if (expected == "archive-waiting-connection") throw new CodexRequestNotSentException(new IOException());
                if (refused) throw new CodexRpcException("active writer", -1);
            }
            object result = method switch {
                "thread/queue/list" => new { data = queued ? new[] { "pending" } : [], nextCursor = (string?)null },
                "thread/read" => new { thread = new { id = run.ThreadId, cwd = run.Workspace } },
                "thread/turns/list" => new { data = new[] { new { id = resumed ? "another" : run.TurnId, status = "completed", completedAt = 123 } } },
                "thread/archive" => new { },
                "thread/list" => new { data = Array.Empty<string>(), nextCursor = (string?)null },
                _ => throw new Xunit.Sdk.XunitException(method)
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }
        Task<string?> Attempt() => CodexRunner.ArchiveHelperAsync(Call, run, sending =>
            run = (run with { ArchiveSubmitting = sending }).Save(_root), CancellationToken.None);
        Assert.Equal(expected, await Attempt());
        Assert.Equal(queued || resumed ? 0 : 1, sent);
        if (sent == 1) {
            run = RunRecord.Load(_root, run.RequestId, run.Generation)!;
            Assert.Equal(expected == "archive-unconfirmed", run.ArchiveSubmitting);
            Assert.Equal(expected, await Attempt());
            Assert.Equal(run.ArchiveSubmitting ? 1 : 2, sent);
        }
    }

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(false, false, null)]
    [InlineData(true, true, "rejected")]
    [InlineData(false, true, "timeout")]
    [InlineData(true, false, "read-timeout")]
    [InlineData(false, false, "cancel")]
    public async Task UsesExistingSectionEvenOnLaterPagesAndSupportsOlderServers(bool live, bool sort, string? failure) {
        var moves = new List<JsonObject>();
        Task<JsonElement> Call(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            if (method == "thread/list") Assert.Empty(parameters!["modelProviders"]!.AsArray());
            if (method == "thread/list" && failure == "read-timeout") throw new TimeoutException();
            if (method == "thread/list" && failure == "cancel") throw new OperationCanceledException();
            object result = method switch {
                "thread/name/set" => new { },
                "threadSection/list" when parameters!["cursor"] is null => new { data = Array.Empty<string>(), nextCursor = "next" },
                "threadSection/list" => new { data = new[] { new { id = "section", name = "Auto-routed" } } },
                "thread/list" when sort && parameters!["sortKey"]!.GetValue<string>() == "section_position" => new { data = new[] { new { id = "previous" } } },
                "thread/list" when !sort => throw new CodexRpcException("unsupported", -32602),
                "thread/section/move" => new { },
                _ => throw new Xunit.Sdk.XunitException(method)
            };
            if (method == "thread/section/move") {
                moves.Add((JsonObject)parameters!.DeepClone());
                if (moves.Count == 1 && failure == "rejected") throw new CodexRpcException("invalid position", -32602);
                if (moves.Count == 1 && failure == "timeout") throw new TimeoutException();
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }
        await CodexHelperSection.RouteAsync(Call, live, "new", "test", CancellationToken.None);
        if (failure == "cancel") {
            Assert.Empty(moves);
            return;
        }
        Assert.Equal(failure == "rejected" ? 2 : 1, moves.Count);
        var move = moves[0];
        if (failure == "rejected") Assert.Null(moves[1]["beforeThreadId"]);
        Assert.Equal("section", move["sectionId"]!.GetValue<string>());
        Assert.Equal("new", move["threadId"]!.GetValue<string>());
        Assert.Equal(sort ? "previous" : null, move["beforeThreadId"]?.GetValue<string>());
    }

    public void Dispose() {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
