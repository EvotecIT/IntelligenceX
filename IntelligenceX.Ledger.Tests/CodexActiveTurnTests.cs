using IntelligenceX.Ledger.Agents;
using System.Text.Json;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CodexActiveTurnTests {
    // Protects resumed helpers: Codex refusing a turn because another is still active must be waited out and retried,
    // not counted as the helper failing to start (which ended two CanopyX release asks before they did their work).
    [Fact]
    public void AnActiveTurnRefusalIsRecognisedAndOtherRefusalsAreNot() {
        Assert.True(CodexRunner.ActiveTurnRefusal(new CodexRpcException("failed to submit turn input: ActiveTurnOutputSchemaMismatch", -32600)));
        Assert.False(CodexRunner.ActiveTurnRefusal(new CodexRpcException("model not available", -32600)));
    }

    // Protects the wait's bound: settling and retrying share one deadline, so a pause never runs past it.
    [Fact]
    public void APauseNeverRunsPastTheSharedDeadline() {
        Assert.Equal(TimeSpan.FromSeconds(15), CodexRunner.Remaining(DateTimeOffset.UtcNow.AddMinutes(5), TimeSpan.FromSeconds(15)));
        Assert.True(CodexRunner.Remaining(DateTimeOffset.UtcNow.AddSeconds(3), TimeSpan.FromSeconds(15)) <= TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.Zero, CodexRunner.Remaining(DateTimeOffset.UtcNow.AddSeconds(-1), TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public void TheSameParametersCanBeSentInASecondRequest() {
        // A resumed ask forks an archived thread: the fork is refused, the source unarchived and the same fork sent again.
        var parameters = new System.Text.Json.Nodes.JsonObject { ["threadId"] = "source", ["excludeTurns"] = true };
        var first = CodexAppServer.Request(1, "thread/fork", parameters);
        var second = CodexAppServer.Request(3, "thread/fork", parameters);
        Assert.Equal(first["params"]!.ToJsonString(), second["params"]!.ToJsonString());
        Assert.Equal("source", second["params"]!["threadId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("92", "item/commandExecution/requestApproval", "{\"decision\":\"decline\"}")]
    [InlineData("\"file-approval\"", "item/fileChange/requestApproval", "{\"decision\":\"decline\"}")]
    [InlineData("93", "item/permissions/requestApproval", "{\"permissions\":{},\"scope\":\"turn\"}")]
    [InlineData("94", "mcpServer/elicitation/request", "{\"action\":\"decline\",\"content\":null}")]
    public void BackgroundDeliveryDeclinesInteractiveRequests(string id, string method, string decision) {
        using var requestId = JsonDocument.Parse(id);
        var response = CodexAppServer.DeclinedServerRequest(requestId.RootElement, method);
        Assert.Equal(id, response["id"]!.ToJsonString());
        Assert.Equal(decision, response["result"]!.ToJsonString());
        Assert.False(response.ContainsKey("error"));
    }

    [Fact]
    public void BackgroundDeliveryRejectsUnsupportedClientRequests() {
        using var requestId = JsonDocument.Parse("95");
        var response = CodexAppServer.DeclinedServerRequest(requestId.RootElement, "item/tool/requestUserInput");
        Assert.Equal(95, response["id"]!.GetValue<int>());
        Assert.Equal(-32601, response["error"]!["code"]!.GetValue<int>());
        Assert.False(response.ContainsKey("result"));
    }

    // Protects long chats: their whole history exceeds one app-server message, so only the turns an input can be in are read.
    [Fact]
    public async Task RecentTurnsStopAtTheTurnThatWasRunningWhenTheInputWasSent() {
        var asked = new List<string?>();
        Task<JsonElement> Request(string method, System.Text.Json.Nodes.JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            Assert.Equal(("thread/turns/list", 1), (method, parameters!["limit"]!.GetValue<int>()));
            var cursor = parameters["cursor"]?.GetValue<string>();
            asked.Add(cursor);
            var turn = int.Parse(cursor ?? "400", System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(JsonSerializer.SerializeToElement(new {
                data = new[] { new { id = "turn-" + turn, startedAt = turn, status = turn == 400 ? "interrupted" : "completed" } }, nextCursor = (turn - 100).ToString(System.Globalization.CultureInfo.InvariantCulture)
            }));
        }
        var turns = await CodexRunner.RecentTurnsAsync(Request, "chat", DateTimeOffset.FromUnixTimeSeconds(250), CancellationToken.None);
        Assert.Equal(["turn-400", "turn-300", "turn-200"], turns.EnumerateArray().Select(turn => turn.GetProperty("id").GetString()));
        Assert.Equal([null, "300", "200"], asked);

        // Start times are whole seconds, so a turn in the input's own second doesn't end the read.
        turns = await CodexRunner.RecentTurnsAsync(Request, "chat", DateTimeOffset.FromUnixTimeSeconds(200), CancellationToken.None);
        Assert.Equal("turn-100", turns[turns.GetArrayLength() - 1].GetProperty("id").GetString());

        // A turn running in the app looks interrupted from outside: a later check reads it again and takes the finished ones from the earlier read.
        asked.Clear();
        var again = await CodexRunner.RecentTurnsAsync(Request, "chat", DateTimeOffset.FromUnixTimeSeconds(250), CancellationToken.None, turns);
        Assert.Equal(["turn-400", "turn-300", "turn-200"], again.EnumerateArray().Select(turn => turn.GetProperty("id").GetString()));
        Assert.Equal([null, "300"], asked);
    }

    // Protects a chat its user stopped: it takes no message, while one still running in the app does.
    [Theory]
    [InlineData("turn_aborted", true)]
    [InlineData("task_complete", false)]
    [InlineData(null, false)]
    public void TheChatsOwnLogSeparatesAStoppedTurnFromARunningOne(string? last, bool stopped) {
        var directory = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("codex-stopped-turn")).FullName;
        try {
            static string Event(string type, int minute) =>
                $$$"""{"timestamp":"2026-11-01T11:0{{{minute}}}:00Z","type":"event_msg","payload":{"type":"{{{type}}}","turn_id":"t"}}""" + "\n";
            var log = Path.Combine(directory, "rollout-2026-11-01T11-00-00-224949cf-f9b9-4bad-abc5-bbab1e3ad725.jsonl");
            File.WriteAllText(log, Event("task_started", 1) + (last is null ? "" : Event(last, 2)));
            Assert.Equal(stopped, CodexRunner.StoppedByUser(log, CancellationToken.None));
            if (last is null)
                Assert.Equal("codex-thread-busy", Assert.Throws<CodexDeliveryRefusedException>(() =>
                    CodexRunner.CheckCiHolder(log, CancellationToken.None)).Message);
            else
                CodexRunner.CheckCiHolder(log, CancellationToken.None);
            if (last == "task_complete") {
                File.AppendAllText(log, """{"type":"event_msg","payload":{"type":"task_started" """);
                Assert.Equal(CodexRunner.StateUnavailable, Assert.Throws<CodexDeliveryRefusedException>(() =>
                    CodexRunner.CheckCiHolder(log, CancellationToken.None)).Message);
                Assert.False(CodexRunner.StoppedByUser(log, CancellationToken.None));
                File.AppendAllText(log, "\n" + Event("task_complete", 3));
                CodexRunner.CheckCiHolder(log, CancellationToken.None);
            }
            Assert.True(CodexRunner.PassingHold(Assert.Throws<CodexDeliveryRefusedException>(() =>
                CodexRunner.StoppedByUser(Path.Combine(directory, "missing.jsonl"), CancellationToken.None)).Message));
        } finally { Directory.Delete(directory, recursive: true); }
    }
}
