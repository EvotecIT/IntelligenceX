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
        var partial = Scan();
        Assert.Equal(1, partial.IncompleteFiles);
        var first = Assert.Single(partial.Rows, r => r.Days == 7);
        Assert.Equal(10, first.Input);
        Assert.Equal(1, first.Samples);
        File.AppendAllText(path, "\n");
        var complete = Scan();
        Assert.Equal(0, complete.IncompleteFiles);
        var second = Assert.Single(complete.Rows, r => r.Days == 7 && r.Effort == "high");
        Assert.Equal(20, second.Input);
        Assert.Equal(10, second.Cached);
        Assert.Equal(4, second.Reasoning);
        Assert.Equal(32, second.P90SessionDay);
        Assert.Equal(Scan().Rows, new PassiveUsage().Scan([("codex", _root)], now, default).Rows);
    }

    [Fact]
    public void RejectedCountersCannotMoveTheCodexBaseline() {
        var now = DateTimeOffset.UtcNow;
        string Line(int input, int output, int cached, int reasoning) => JsonSerializer.Serialize(new { timestamp = now, type = "event_msg",
            payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = input, output_tokens = output,
                cached_input_tokens = cached, reasoning_output_tokens = reasoning } } } });
        File.WriteAllLines(Path.Combine(_root, "sample.jsonl"), [
            Line(100, 10, 20, 2), Line(90, 9, 20, 2), Line(99, 11, 20, 2),
            Line(105, 11, 30, 2), Line(105, 11, 23, 5), Line(110, 11, 24, 3)
        ]);
        var report = new PassiveUsage().Scan([("codex", _root)], now, default);
        Assert.Equal(4, report.MissingUsage);
        var week = Assert.Single(report.Rows, r => r.Days == 7);
        Assert.Equal(2, week.Samples);
        Assert.Equal(110, week.Input);
        Assert.Equal(11, week.Output);
        Assert.Equal(24, week.Cached);
        Assert.Equal(3, week.Reasoning);
    }

    [Fact]
    public void CopiedCodexRolloutsUseTheNestedSessionIdentity() {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(_root, "original.jsonl");
        var thread = Guid.NewGuid().ToString();
        string Count(int input, int output) => JsonSerializer.Serialize(new { timestamp = now, type = "event_msg",
            payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = input, output_tokens = output } } } });
        File.WriteAllLines(path, [
            JsonSerializer.Serialize(new { type = "session_meta", timestamp = now, payload = new { meta = new { id = thread } } }),
            JsonSerializer.Serialize(new { type = "turn_context", timestamp = now, payload = new { model = "gpt-6.2-sol", effort = "medium" } }),
            Count(40, 10), Count(65, 15)
        ]);
        File.Copy(path, Path.Combine(_root, "copy.jsonl"));
        var reader = new PassiveUsage();
        var report = reader.Scan([("codex", _root)], now, default);
        var week = Assert.Single(report.Rows, r => r.Days == 7);
        Assert.Equal(2, week.Samples);
        Assert.Equal(65, week.Input);
        Assert.Equal(15, week.Output);
        Assert.Equal(1, week.SessionDays);
        // The session's model totals in the catalog count the copy once too.
        var session = Assert.Single(reader.Catalog(null, null, now).Sessions);
        Assert.Equal((thread, 65L, 15L), (session.SessionId, session.Models.Sum(m => m.Input), session.Models.Sum(m => m.Output)));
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

    [Theory]
    [InlineData("ultra")]
    [InlineData("persistent")]
    public void CodexEffortSurvivesLargeUnrelatedRecords(string effort) {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(_root, "sample.jsonl");
        File.WriteAllLines(path, [
            JsonSerializer.Serialize(new { type = "response_item", data = new string('a', 2500000) }),
            JsonSerializer.Serialize(new { type = "turn_context", timestamp = now, payload = new { effort } }),
            JsonSerializer.Serialize(new { type = "event_msg", timestamp = now, payload = new { type = "token_count",
                info = new { total_token_usage = new { input_tokens = 1, output_tokens = 2 } } } })
        ]);
        var report = new PassiveUsage().Scan([("codex", _root)], now, default);
        Assert.Equal(0, report.IncompleteFiles);
        Assert.Equal(effort, Assert.Single(report.Rows, r => r.Days == 7).Effort);
    }

    [Fact]
    public void RecordsWrittenDuringSlowScansAreRetainedForNextSnapshot() {
        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(_root, "sample.jsonl");
        File.WriteAllLines(path, [JsonSerializer.Serialize(new { timestamp = now, type = "event_msg",
            payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = 20, output_tokens = 1 } } } })]);
        var monitor = new PassiveUsage();
        Assert.Empty(monitor.Scan([("codex", _root)], now.AddSeconds(-30), default).Rows);
        var report = monitor.Scan([("codex", _root)], now, default);
        Assert.Equal(20, Assert.Single(report.Rows, r => r.Days == 1).Input);
    }

    [Fact]
    public void ExpiredSamplesReleaseBudgetAndPreserveCodexBaseline() {
        var path = Path.Combine(_root, "sample.jsonl");
        var now = DateTimeOffset.UtcNow;
        string Line(int n, DateTimeOffset at) => JsonSerializer.Serialize(new { timestamp = at, type = "event_msg",
            payload = new { type = "token_count", info = new { total_token_usage = new { input_tokens = n * 10, output_tokens = n } } } });
        var monitor = new PassiveUsage(maxSamples: 1);
        File.WriteAllLines(path, [Line(1, now.AddDays(-29)), Line(2, now)]);
        var full = monitor.Scan([("codex", _root)], now, default);
        Assert.True(full.Truncated);
        Assert.Equal(0, full.IncompleteFiles);
        var next = monitor.Scan([("codex", _root)], now.AddDays(1), default);
        Assert.Equal(10, Assert.Single(next.Rows, r => r.Days == 7).Input);
    }

    [Fact]
    public void CachedTailsStayWithinUploadBoundsAfterNewFilesAndAppends() {
        var now = DateTimeOffset.UtcNow;
        string Line(string id) => JsonSerializer.Serialize(new { timestamp = now, type = "assistant",
            message = new { id, model = "claude-test", usage = new { input_tokens = 20, output_tokens = 10 } } });
        var roots = new[] { "one", "two", "three" }.Select(name => ("claude", Directory.CreateDirectory(Path.Combine(_root, name)).FullName)).ToArray();
        foreach (var (_, folder) in roots)
            File.WriteAllLines(Path.Combine(folder, "log.jsonl"), [Line(folder + "-a"), Line(folder + "-b")]);
        var monitor = new PassiveUsage(maxFiles: 2, maxSamples: 4);
        monitor.Scan(roots.Take(2), now, default);
        File.AppendAllLines(Path.Combine(roots[0].Item2, "log.jsonl"), [Line("extra")]);
        var next = monitor.Scan(roots, now, default);
        Assert.True(next.Truncated);
        Assert.Equal(4, Assert.Single(next.Rows, r => r.Days == 7).Samples);
        var limited = new PassiveUsage(maxFiles: 2);
        limited.Scan(roots.Take(2), now, default);
        var changed = limited.Scan(roots.Reverse(), now, default);
        Assert.True(changed.Truncated);
        Assert.Equal(2, changed.Files);
        Assert.Equal(4, Assert.Single(changed.Rows, r => r.Days == 7).Samples);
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
