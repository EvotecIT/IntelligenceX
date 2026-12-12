using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class SessionContextSourceTests : IDisposable {
    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public void NativeDiscoveryIsScopedToOneProvider(string provider) {
        Assert.All(Telemetry.Agents.LocalAgentWorkStateService.DiscoverNativeRoots(provider), root => {
            Assert.Equal(provider, root.ProviderId);
            Assert.Equal(Telemetry.Usage.UsageSourceKind.LocalLogs, root.SourceKind);
            Assert.False(root.Path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase));
            Assert.False(root.Path.StartsWith(@"\\wsl$", StringComparison.OrdinalIgnoreCase));
        });
    }

    private const string Id = "018cc251-f400-7000-8000-0123456789ab"; // 2024-01-01 UTC
    private readonly string _root = LedgerTestPaths.NewDirectory("session-context");
    private readonly SessionContextQuery _codex = new("desktop", "codex", Id);
    private readonly SessionContextQuery _claude = new("desktop", "claude", Id);
    private string Rollout => Path.Combine(_root, "sessions", "2023", "12", "31", $"rollout-2023-12-31T23-00-00-{Id}.jsonl");
    private string Claude => Path.Combine(_root, "project", Id + ".jsonl");

    [Fact]
    public async Task LongMarkdownRepliesContinueWithoutSplittingUnicodeOrFollowingADifferentReply() {
        var text = new string('a', 5999) + "📄" + new string('b', 53210);
        Write(Rollout, Header(), Message("assistant", text));
        var query = _codex with { Mode = "recent", Limit = 1 };
        var first = Assert.Single((await Read(query)).Entries);
        Assert.Equal(5999, first.Text.Length);
        var combined = first.Text;
        var page = first;
        while (page.NextCursor is { } cursor) {
            page = Assert.Single((await Read(query with { Cursor = cursor })).Entries);
            combined += page.Text;
        }
        Assert.Equal(text, combined);
        Append(Rollout, Message("assistant", "newer"));
        Assert.Equal("cursor-expired", (await Read(query with { Cursor = first.NextCursor })).State);
    }

    [Fact]
    public async Task CodexSeparatesTheLatestPlanFromVisibleTextAndExplicitUserMessages() {
        Write(Rollout, Header(), Message("user", "# AGENTS.md instructions for workspace"),
            Message("user", "question"), Message("assistant", "<proposed_plan>\nfirst\n</proposed_plan>"),
            Message("developer", "private"), Response(new { type = "reasoning", text = "private" }),
            Response(new { type = "function_call_output", output = "private" }));
        Assert.Equal("first", Assert.Single((await Read(_codex)).Entries).Text);
        var args = JsonSerializer.Serialize(new { explanation = "private", plan = new[] { new { step = "check", status = "in_progress" } } });
        Append(Rollout, Response(new { type = "function_call", name = "update_plan", arguments = args }),
            Message("assistant", "reply"), Message("user", "<environment_context>private</environment_context>"));
        Assert.Equal("[in_progress] check", Assert.Single((await Read(_codex)).Entries).Text);
        var recent = _codex with { Mode = "recent" };
        Assert.Equal(["<proposed_plan>\nfirst\n</proposed_plan>", "reply"], (await Read(recent)).Entries.Select(e => e.Text));
        Assert.Equal(["question", "<proposed_plan>\nfirst\n</proposed_plan>", "reply"],
            (await Read(recent with { IncludeUser = true })).Entries.Select(e => e.Text));
    }

    [Fact]
    public async Task ParentReplayDoesNotChangeTheCanonicalForkIdentity() {
        var start = DateTimeOffset.UtcNow;
        object Reply(string value, int minutes) => new { type = "response_item", timestamp = start.AddMinutes(minutes),
            payload = new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = value } } } };
        Write(Rollout, new { type = "session_meta", timestamp = start, payload = new { id = Id } },
            Header(Guid.NewGuid().ToString()), Reply("parent", -1), Reply("fork", 1));
        var result = await Read(_codex with { Mode = "recent" });
        Assert.Equal("fork", Assert.Single(result.Entries).Text);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task UntimedForkCannotDiscloseReplayedParentTextOrPlans() {
        Write(Rollout, Header(), Header(Guid.NewGuid().ToString()),
            Message("assistant", "<proposed_plan>parent</proposed_plan>"));
        foreach (var mode in new[] { "recent", "plan" }) {
            var result = await Read(_codex with { Mode = mode });
            Assert.Equal("unavailable", result.State);
            Assert.Empty(result.Entries);
        }
    }

    [Fact]
    public async Task ClaudeStreamingUpdatesCountOnceBeforeApplyingLimit() {
        object Reply(string id, string content) => new { type = "assistant", sessionId = Id,
            message = new { role = "assistant", id, content } };
        Write(Claude, Reply("a", "first"), Reply("b", "part"), Reply("b", "partial"), Reply("b", "complete"));
        var result = await Read(_claude with { Mode = "recent", Limit = 2 });
        Assert.Equal(["first", "complete"], result.Entries.Select(e => e.Text));
    }

    [Fact]
    public async Task WithheldPlanSupersedesAnOlderReadablePlan() {
        Write(Rollout, Header(), Message("assistant", "<proposed_plan>old</proposed_plan>"),
            Message("assistant", "<proposed_plan>new <instructions>hidden</instructions></proposed_plan>"));
        var result = await Read(_codex);
        Assert.Equal("redacted", result.State);
        Assert.True(result.Truncated);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public async Task ClaudeNativeUuidIdentifiesRepeatedEnvelopesWithoutMessageId() {
        object Reply(string uuid, string content) => new { type = "assistant", sessionId = Id, uuid,
            message = new { role = "assistant", content } };
        Write(Claude, Reply("a", "first"), Reply("b", "part"), Reply("b", "complete"));
        var result = await Read(_claude with { Mode = "recent", Limit = 2 });
        Assert.Equal(["first", "complete"], result.Entries.Select(e => e.Text));
    }

    [Fact]
    public async Task ClaudeUsesOnlyStructuredPlanSnapshotsWhenAnExitCallHasNoInlineText() {
        object Proposal(string id) => new { type = "assistant", sessionId = Id, message = new { role = "assistant",
            content = new[] { new { type = "tool_use", id, name = "ExitPlanMode", input = new { } } } } };
        object Result(string id) => new { type = "user", sessionId = Id, toolUseResult = new { plan = "linked" },
            message = new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = id, content = "private" } } } };
        Write(Claude, Proposal("one"), Result("one"));
        Assert.Equal("linked", Assert.Single((await Read(_claude)).Entries).Text);
        Append(Claude, Proposal("two"), Result("different"));
        Assert.Equal("plan-unavailable", (await Read(_claude)).State);
        Append(Claude, new { type = "user", sessionId = Id, planContent = "snapshot",
            message = new { role = "user", content = "private" } });
        Assert.Equal("snapshot", Assert.Single((await Read(_claude)).Entries).Text);
        Assert.Empty((await Read(_claude with { Mode = "recent", IncludeUser = true })).Entries);
    }

    [Fact]
    public async Task ClaudeBlocksSharingAResponseKeepTheirOwnNativeIdentities() {
        object Block(string uuid, string text) => new { type = "assistant", sessionId = Id, uuid,
            message = new { role = "assistant", id = "shared", content = new[] { new { type = "text", text } } } };
        Write(Claude, Block("block-a", "partial"), Block("block-a", "first"), Block("block-b", "second"));
        var result = await Read(_claude with { Mode = "recent", Limit = 2 });
        Assert.Equal(["first", "second"], result.Entries.Select(e => e.Text));
        Assert.False(result.Truncated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForeignWslProfileDoesNotBlockNativeLookup(bool foreignFirst) {
        Write(Rollout, Header(), Message("assistant", "native"));
        const string foreign = @"\\wsl$\Distro\home\profile\.codex";
        string[] roots = foreignFirst ? [foreign, _root] : [_root, foreign];
        var result = await SessionContextSource.ReadAsync(_codex with { Mode = "recent" }, roots, default);
        Assert.Equal("native", Assert.Single(result.Entries).Text);
        var other = await SessionContextSource.ReadAsync(_codex with { Mode = "recent" }, [foreign], default);
        Assert.Equal("unavailable", other.State);
    }

    [Fact]
    public async Task ExtendedLocalDrivesRemainAvailableAlongsideExcludedNetworkRoots() {
        if (!OperatingSystem.IsWindows()) return;
        Write(Rollout, Header(), Message("assistant", "native"));
        var result = await SessionContextSource.ReadAsync(_codex with { Mode = "recent" },
            [@"\\?\UNC\server\share", @"\\?\" + _root], default);
        Assert.Equal("native", Assert.Single(result.Entries).Text);
    }

    [Fact]
    public async Task UnphasedRepliesNeedRecentModeBecauseCompletionIsUnknown() {
        Write(Rollout, Header(), Message("assistant", "older format"));
        var final = await Read(_codex with { Mode = "final" });
        Assert.Empty(final.Entries);
        Assert.True(final.Truncated);
        Assert.Equal("older format", Assert.Single((await Read(_codex with { Mode = "recent" })).Entries).Text);
    }

    [Fact]
    public async Task CompletedRepliesSurviveAWindowOfProgressUpdates() {
        var query = _codex with { Mode = "final", Limit = 1 };
        Assert.False((query with { IncludeUser = true }).Valid());
        object Reply(string phase) => Response(new { type = "message", role = "assistant", phase,
            content = new[] { new { type = "output_text", text = phase } } });
        Write(Rollout, new { type = "session_meta", timestamp = DateTimeOffset.UtcNow.AddMinutes(-1), payload = new { id = Id } },
            Reply("final_answer"), Response(new { type = "function_call_output", output = new string('x', 4_300_000) }),
            Reply("commentary"), Message("user", "private"));
        Assert.Equal("final_answer", Assert.Single((await Read(query)).Entries).Text);
        Assert.Equal("commentary", Assert.Single((await Read(query with { Mode = "recent" })).Entries).Text);
        object ClaudeReply(string stop) => new { type = "assistant", sessionId = Id,
            message = new { role = "assistant", stop_reason = stop, content = stop } };
        Write(Claude, ClaudeReply("end_turn"), ClaudeReply("tool_use"));
        Assert.Equal("end_turn", Assert.Single((await Read(_claude with { Mode = "final" })).Entries).Text);
    }

    [Fact]
    public async Task ClaudeBindsEachMessageAndExcludesHiddenBlocksAndToolResults() {
        Write(Claude, new { type = "user", sessionId = Id, message = new { role = "user", content = "question" } },
            new { type = "user", sessionId = Id, isMeta = true, message = new { role = "user", content = "private" } },
            new { type = "assistant", sessionId = Id, message = new { role = "assistant", content = new object[] {
                new { type = "thinking", thinking = "private" }, new { type = "text", text = "reply" },
                new { type = "tool_use", name = "ExitPlanMode", input = new { plan = "approved scope", other = "private" } }
            } } },
            new { type = "user", sessionId = Id, message = new { role = "user", content = new object[] {
                new { type = "tool_result", content = "private" }, new { type = "text", text = "private" }
            } } },
            new { type = "assistant", sessionId = Id, isApiErrorMessage = true, message = new { role = "assistant", content = "provider failure" } },
            new { type = "assistant", sessionId = Guid.NewGuid(), message = new { role = "assistant", content = "unrelated" } });
        Assert.Equal("approved scope", Assert.Single((await Read(_claude)).Entries).Text);
        var recent = _claude with { Mode = "recent" };
        Assert.Equal("reply", Assert.Single((await Read(recent)).Entries).Text);
        Assert.Equal(["question", "reply"], (await Read(recent with { IncludeUser = true })).Entries.Select(e => e.Text));
    }

    [Fact]
    public async Task AmbiguousMismatchedOrEscapingSessionSelectorsReturnNoText() {
        Write(Rollout, Header(Guid.NewGuid().ToString()), Message("assistant", "unrelated"));
        var recent = _codex with { Mode = "recent" };
        Assert.Equal("unavailable", (await Read(recent)).State);
        Assert.Equal("invalid", (await Read(recent with { SessionId = "../" + Id })).State);
        Write(Path.Combine(_root, "archived_sessions", Path.GetFileName(Rollout)), Header(), Message("assistant", "duplicate"));
        Assert.Equal("ambiguous", (await Read(recent)).State);
    }

    [Fact]
    public async Task OversizedHistoryReturnsOnlyCompleteRecentRowsAndPreservesUnicode() {
        Write(Rollout, new { type = "session_meta", timestamp = DateTimeOffset.UtcNow.AddMinutes(-1), payload = new { id = Id } },
            Message("assistant", "earlier"));
        File.AppendAllText(Rollout, new string('x', 5_000_000) + "\n");
        Append(Rollout, Message("assistant", new string('z', 5999) + "🙂"), Message("assistant", "latest"));
        File.AppendAllText(Rollout, "{\"type\":");
        var recent = _codex with { Mode = "recent" };
        var result = await Read(recent);
        Assert.True(result.Truncated);
        Assert.Equal([new string('z', 5999), "latest"], result.Entries.Select(e => e.Text));
        Assert.Equal("latest", Assert.Single((await Read(recent with { Limit = 1 })).Entries).Text);
        Assert.Equal("plan-unavailable", (await Read(_codex)).State);
    }

    [Fact]
    public async Task LinkedTranscriptCannotReadFromAnotherProject() {
        var outside = Path.Combine(_root, "unrelated.txt");
        Write(outside, new { type = "assistant", sessionId = Id, message = new { role = "assistant", content = "private" } });
        Directory.CreateDirectory(Path.GetDirectoryName(Claude)!);
        File.CreateSymbolicLink(Claude, outside);
        Assert.Equal("unavailable", (await Read(_claude with { Mode = "recent" })).State);
    }

    [Theory]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("api_key=example")]
    [InlineData("Authorization: Bearer example")]
    [InlineData("-----BEGIN PRIVATE KEY-----")]
    [InlineData("ghp_0123456789abcdef")]
    public async Task CredentialsSuppressTheWholeExcerptBeforeClipping(string sensitive) {
        Write(Rollout, Header(), Message("assistant", new string('x', 5995) + " " + sensitive));
        var result = await Read(_codex with { Mode = "recent" });
        Assert.Equal("redacted", result.State);
        Assert.Empty(result.Entries);
    }

    private Task<SessionContextResult> Read(SessionContextQuery query) =>
        SessionContextSource.ReadAsync(query, [_root], CancellationToken.None);

    private static object Header(string id = Id) => new { type = "session_meta", payload = new { id } };
    private static object Response(object payload) => new { type = "response_item", timestamp = DateTimeOffset.UtcNow, payload };
    private static object Message(string role, string text) => Response(new {
        type = "message", role, content = new[] { new { type = role == "user" ? "input_text" : "output_text", text } }
    });

    private static void Write(string file, params object[] records) {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Append(file, records);
    }

    private static void Append(string file, params object[] records) =>
        File.AppendAllLines(file, records.Select(row => JsonSerializer.Serialize(row)));

    public void Dispose() {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
