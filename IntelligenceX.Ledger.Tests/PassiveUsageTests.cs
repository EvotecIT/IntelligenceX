using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class PassiveUsageTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("ix-usage-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void CodexUsesDeltasAcrossEffortsAndWaitsForCompleteLines() {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(_root, "sample.jsonl");
        string Context(string effort) => JsonSerializer.Serialize(new { timestamp = now, type = "turn_context", payload = new { model = "gpt-test", effort } });
        string Tokens(int count) => JsonSerializer.Serialize(new { timestamp = now, type = "event_msg", payload = new {
            type = "token_count", info = new { total_token_usage = new { input_tokens = count * 10, output_tokens = count * 6,
                cached_input_tokens = count * 5, reasoning_output_tokens = count * 2 } }
        } });
        File.WriteAllText(path, string.Join("\n", Context("medium"), Tokens(1), Tokens(1), Context("high"), Tokens(3)));
        var reader = new PassiveUsage();
        ModelUsageSnapshot Scan() => reader.Scan([("codex", _root)], now, default);
        var first = Assert.Single(Scan().Rows, r => r.Days == 7);
        Assert.Equal(10, first.Input);
        Assert.Equal(1, first.Samples);
        File.AppendAllText(path, "\n");
        var second = Assert.Single(Scan().Rows, r => r.Days == 7 && r.Effort == "high");
        Assert.Equal(20, second.Input);
        Assert.Equal(10, second.Cached);
        Assert.Equal(4, second.Reasoning);
        Assert.Equal(32, second.P90SessionDay);
        Assert.Equal(Scan().Rows, new PassiveUsage().Scan([("codex", _root)], now, default).Rows);
    }

    [Fact]
    public void ClaudeDeduplicatesAcrossFilesAndKeepsUnknownValuesUnknown() {
        var now = DateTimeOffset.UtcNow;
        string Line(string id, int count, int age) => JsonSerializer.Serialize(new {
            timestamp = now.AddDays(-age), type = "assistant", sessionId = "private-session",
            effort = "high", perTurnEffort = "medium",
            message = new { id, model = "claude-test", content = "private answer", usage = new {
                input_tokens = 20, cache_read_input_tokens = 10, cache_creation_input_tokens = 3, output_tokens = count
            } }
        });
        var path = Path.Combine(_root, "sample.jsonl");
        File.WriteAllLines(path, [Line("a", 1, 0), Line("a", 4, 0), Line("b", 9, 6), Line("c", 1, 8), Line("d", 3, 30)]);
        File.Copy(path, path + ".jsonl");
        var report = new PassiveUsage().Scan([("claude", _root)], now, default);
        var week = Assert.Single(report.Rows, r => r.Days == 7);
        Assert.Equal("medium", week.Effort);
        Assert.Equal(2, week.Samples);
        Assert.Equal(2, week.SessionDays);
        Assert.Equal(66, week.Input);
        Assert.Equal(20, week.Cached);
        Assert.Equal(6, week.Written);
        Assert.Equal(13, week.Output);
        Assert.Null(week.Reasoning);
        Assert.Equal(37, week.MedianSessionDay);
        Assert.Equal(42, week.P90SessionDay);
        Assert.Equal(3, Assert.Single(report.Rows, r => r.Days == 30).Samples);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(report));
    }

    [Fact]
    public void AnyChatWithoutAHostWaitsAndAStaleHostIsClosed() {
        var root = Directory.CreateDirectory(ClaudeAppJobs.Root(_root)).FullName;
        Assert.Null(ClaudeAppJobs.Route(_root, DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(root, "any"), "");
        Assert.Equal("waiting", ClaudeAppJobs.Route(_root, DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(root, "host"), "example");
        Assert.Equal("closed", ClaudeAppJobs.Route(_root, DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(root, "seen-example"), "");
        Assert.Equal("ready", ClaudeAppJobs.Route(_root, DateTimeOffset.UtcNow));
    }
}
