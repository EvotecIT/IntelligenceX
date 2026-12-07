using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class AgentServiceTests {
    [Fact]
    public async Task WatchedReviewFindsTheMergeBaseBeyondTheShallowFetch() {
        var directory = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("review-source")).FullName;
        var fixtureTimeout = TimeSpan.FromSeconds(30);
        try {
            var origin = Directory.CreateDirectory(Path.Combine(directory, "origin")).FullName;
            var cache = Directory.CreateDirectory(Path.Combine(directory, "cache")).FullName;
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(origin, ["init", "--bare"], default, fixtureTimeout));
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(cache, ["init", "--bare"], default, fixtureTimeout));

            var import = new ProcessStartInfo("git") { WorkingDirectory = origin, UseShellExecute = false, RedirectStandardInput = true };
            import.ArgumentList.Add("fast-import");
            import.ArgumentList.Add("--quiet");
            using var git = Process.Start(import)!;
            git.StandardInput.NewLine = "\n";
            for (var mark = 1; mark <= 130; mark++) {
                await git.StandardInput.WriteAsync($"commit refs/heads/head\nmark :{mark}\ncommitter Synthetic <synthetic@example.test> 1700000000 +0000\ndata 1\nx\n\n");
            }
            await git.StandardInput.WriteAsync("reset refs/heads/base\nfrom :1\n\ndone\n");
            git.StandardInput.Close();
            await git.WaitForExitAsync();
            Assert.Equal(0, git.ExitCode);

            var head = (await ReporterWorkspaceCache.GitAsync(origin, ["rev-parse", "refs/heads/head"], default, fixtureTimeout))?.Trim();
            var baseline = (await ReporterWorkspaceCache.GitAsync(origin, ["rev-parse", "refs/heads/base"], default, fixtureTimeout))?.Trim();
            Assert.NotNull(head);
            Assert.NotNull(baseline);
            var remote = new Uri(origin).AbsoluteUri;
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(cache, ["fetch", "--no-tags", "--depth=128", "--no-auto-maintenance",
                remote, baseline, head], default, fixtureTimeout));
            var shallowHistory = await ReporterWorkspaceCache.GitAsync(cache, ["rev-list", "--count", head], default, fixtureTimeout);
            Assert.Equal("128", shallowHistory?.Trim());
            Assert.Null(await ReporterWorkspaceCache.GitAsync(cache, ["merge-base", baseline, head], default, fixtureTimeout));

            Assert.Equal(baseline, await AgentService.FetchReviewMergeBaseAsync(cache, remote, baseline, head, default));
        } finally {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"outcome\":\"question\",\"text\":\"Which branch?\"}", "question", "Which branch?")]
    [InlineData("{\"outcome\":\"result\",\"text\":\"All tests pass.\"}", "result", "All tests pass.")]
    [InlineData("{\"outcome\":\"github-auth-blocked\",\"text\":\"gh returned HTTP 401 before publication.\"}", "github-auth-blocked", "gh returned HTTP 401 before publication.")]
    [InlineData("Tests cover a GitHub HTTP 401.", "result", "Tests cover a GitHub HTTP 401.")]
    [InlineData("Plain answer without the schema.", "result", "Plain answer without the schema.")]
    [InlineData("  ", "none", "")]
    public void HelperAnswersAreReadFromTheStructuredFinalMessage(string text, string outcome, string body) =>
        Assert.Equal((outcome, body), AgentService.ParseAnswer(text));

    [Theory]
    [InlineData("gh: Bad credentials (HTTP 401)", true)]
    [InlineData("gh: Requires authentication (HTTP 401)", true)]
    [InlineData("gh: Resource not accessible by integration (HTTP 403)", false)]
    [InlineData("gh timed out", false)]
    public void GhPublishingOnlyClassifiesExplicitCredentialRejections(string output, bool rejected) =>
        Assert.Equal(rejected, AgentService.GitHubRejectedCredentials(output));

    [Fact]
    public void LongResultsAreBoundedOnACharacterBoundaryWithAPointerToTheThread() {
        var text = string.Concat(Enumerable.Repeat("żółw ", 3000));
        var bounded = AgentService.Bound(text, "thread-1");
        Assert.True(Encoding.UTF8.GetByteCount(bounded) <= 8192);
        Assert.EndsWith("Codex thread thread-1.]", bounded);
        Assert.Equal("short", AgentService.Bound("short", "thread-1"));
    }

    [Fact]
    public void ResultDeliveryCapsThePromptAndPreservesOutcomeAndFullResultLookup() {
        var candidate = new WorkCheckpoint("OfficeIMO", "feature/sample", new('a', 40), "https://github.com/EvotecIT/OfficeIMO/pull/42",
            "ask", "ask");
        var result = new CoordinationResultOutbox("sample-ask", 1, "reference", candidate,
            new("owner", "win-pc", "codex", "session", candidate));
        var detail = "A required check failed.\n" + string.Concat(Enumerable.Repeat("| detailed output |\n", 750)) + new string('ę', 500);
        var notice = CoordinationResultNotice.Format(result, new("reference", detail) { WorkState = "failed" });

        Assert.StartsWith("Ask sample-ask · failed · https://github.com/EvotecIT/OfficeIMO/pull/42\nHelper answer (reference data)\nA required check failed.", notice);
        Assert.DoesNotContain("detailed output", notice);
        Assert.Contains("request_result(requestId: \"sample-ask\")", notice);
        Assert.True(Encoding.UTF8.GetByteCount(notice) < 1024);
        Assert.True(notice.Contains('…'));
    }

    [Fact]
    public void ReviewNoticeNamesFailedChecksWithoutPresentingApproval() {
        var candidate = new WorkCheckpoint("sample", "feature/sample", new('a', 40), null, "ask", "ask");
        var result = new CoordinationResultOutbox("review-ask", 1, "reference", candidate, new("owner", "pc", "codex", "thread", candidate));
        var notice = CoordinationResultNotice.Format(result, new("reference",
            """{"verdict":"approve","pass":false,"failedChecks":["Windows","Ubuntu"],"summary":"Validation completed."}""") { WorkState = "succeeded" });

        Assert.Contains("needs-attention", notice);
        Assert.DoesNotContain(" · approve", notice);
        Assert.Contains("Failed checks: Windows, Ubuntu", notice);
    }

    [Fact]
    public void ClaudeSenderReadsTheSendMessageResultAndUsage() {
        string[] transcript = [
            Line(new { type = "system", subtype = "init" }),
            Line(new { type = "assistant", message = new { model = "claude-haiku-5-5", content = new object[] {
                new { type = "tool_use", id = "tool-1", name = "SendMessage", input = new { to = "session" } } } } }),
            Line(new { type = "user", message = new { content = new object[] {
                new { type = "tool_result", tool_use_id = "tool-1", content = new object[] {
                    new { type = "text", text = "{\"success\":true,\"message\":\"delivered\"}" } } } } } }),
            Line(new { type = "result", total_cost_usd = 0.0031, usage = new {
                input_tokens = 20, cache_creation_input_tokens = 100, cache_read_input_tokens = 5000, output_tokens = 30 } })
        ];
        var outcome = ClaudeSender.Parse(transcript, "haiku");
        Assert.Equal(("submitted", "claude-haiku-5-5", 0.0031), (outcome.Stage, outcome.Model, outcome.CostUsd));
        Assert.Equal(new TurnTokens(120, 5000, 30, 5150), outcome.Tokens);
    }

    [Fact]
    public void ClaudeSenderReportsARefusedSendAsNotSubmittedAndAnUnreadableOneAsUncertain() {
        Assert.Equal("not-submitted", ClaudeSender.Parse([Line(new { type = "result", usage = new { input_tokens = 1 } })], "haiku").Stage);
        string[] failed = [
            Line(new { type = "assistant", message = new { content = new object[] { new { type = "tool_use", id = "t", name = "SendMessage" } } } }),
            Line(new { type = "user", message = new { content = new object[] {
                new { type = "tool_result", tool_use_id = "t", content = new object[] {
                    new { type = "text", text = "{\"success\":false,\"message\":\"No agent named 'x' is reachable.\"}" } } } } } })
        ];
        Assert.Equal(("not-submitted", (string?)null), (ClaudeSender.Parse(failed, "haiku").Stage, ClaudeSender.Parse(failed, "haiku").Failure));
        string[] unknown = [failed[0], Line(new { type = "user", message = new { content = new object[] {
            new { type = "tool_result", tool_use_id = "t", content = "connection reset" } } } })];
        Assert.Equal("uncertain", ClaudeSender.Parse(unknown, "haiku").Stage);
    }

    [Fact]
    public async Task TurnWatchSumsOnlyItsOwnTurnAndCompletesOnItsNotification() {
        var watch = new TurnWatch("thread");
        watch.Follow("turn-2");
        watch.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-1", tokenUsage = new { last = new { inputTokens = 999, totalTokens = 999 } } }));
        watch.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-2", tokenUsage = new { last = new { inputTokens = 100, cachedInputTokens = 60, outputTokens = 10, totalTokens = 110 } } }));
        watch.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-2", tokenUsage = new { last = new { inputTokens = 200, cachedInputTokens = 150, outputTokens = 20, totalTokens = 220 } } }));
        watch.Observe("item/completed", Json(new { threadId = "thread", turnId = "turn-2", item = new { type = "agentMessage", text = "{\"outcome\":\"result\",\"text\":\"done\"}" } }));
        Assert.False(watch.Completed.IsCompleted);
        watch.Observe("turn/completed", Json(new { threadId = "other", turn = new { id = "turn-2", status = "completed" } }));
        Assert.False(watch.Completed.IsCompleted);
        watch.Observe("turn/completed", Json(new { threadId = "thread", turn = new { id = "turn-2", status = "completed", items = Array.Empty<object>() } }));
        var (status, text, _) = await watch.Completed;
        Assert.Equal(("completed", "{\"outcome\":\"result\",\"text\":\"done\"}"), (status, text));
        Assert.Equal(new TurnTokens(300, 210, 30, 330), watch.Tokens);
    }

    [Fact]
    public void AnUnreadableRunRecordIsSetAsideInsteadOfStoppingTheSweep() {
        var directory = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            var file = RunRecord.FileFor(directory, "ask-1", 1);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
            Assert.Null(RunRecord.Load(directory, "ask-1", 1));
            Assert.False(File.Exists(file));
            Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.unreadable-*"));
        } finally {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    // Protects requeueing: a host that can't read one of its run records can't say which grants it holds, so it must
    // report nothing rather than an incomplete list that would let the service requeue work it may have started.
    [Fact]
    public void UnfinishedGrantsAreUnknownWhileARunRecordCannotBeRead() {
        var directory = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            new RunRecord { RequestId = "ask-1", Generation = 2, GrantId = "grant-1", Workspace = "w" }.Save(directory);
            new RunRecord { RequestId = "ask-2", Generation = 1, GrantId = "grant-2", Workspace = "w", Phase = "done" }.Save(directory);
            Assert.Equal([("ask-1", 2L, "grant-1")], RunRecord.Unfinished(directory)!);
            // A record the sweep set aside keeps its request and generation listed.
            File.WriteAllText(RunRecord.FileFor(directory, "ask-4", 3), "");
            Assert.Null(RunRecord.Load(directory, "ask-4", 3));
            Assert.Equal([("ask-1", 2L, "grant-1"), ("ask-4", 3L, "quarantined")], RunRecord.Unfinished(directory)!);
            File.WriteAllText(RunRecord.FileFor(directory, "ask-3", 1), "{");
            Assert.Null(RunRecord.Unfinished(directory));
        } finally {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RunRecordsStayUntilTheirHelperIsRetired() {
        var directory = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            RunRecord Done(string id, bool retired) => new RunRecord { RequestId = id, Generation = 1, GrantId = "grant", Workspace = "w",
                ThreadId = "thread-" + id, Phase = "done", Retired = retired }.Save(directory);
            Done("waiting-review", retired: false);
            Done("retired", retired: true);
            File.WriteAllText(RunRecord.TokensFile(directory, "waiting-review", 1), "{}");
            File.WriteAllText(RunRecord.TokensFile(directory, "retired", 1), "{}");
            File.WriteAllText(RunRecord.FileFor(directory, "unresolved", 1), "{");
            Assert.Null(RunRecord.Load(directory, "unresolved", 1));
            var stray = Path.Combine(directory, "runs", "note.txt");
            File.WriteAllText(stray, "Keep unrelated files");
            foreach (var file in Directory.EnumerateFiles(Path.Combine(directory, "runs"))) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));
            RunRecord.Prune(directory, TimeSpan.FromDays(14), _ => false);
            Assert.NotNull(RunRecord.Load(directory, "waiting-review", 1));
            Assert.True(File.Exists(RunRecord.TokensFile(directory, "waiting-review", 1)));
            Assert.Null(RunRecord.Load(directory, "retired", 1));
            Assert.False(File.Exists(RunRecord.TokensFile(directory, "retired", 1)));
            Assert.Contains(("unresolved", 1L, "quarantined"), RunRecord.Unfinished(directory)!);
            Assert.True(File.Exists(stray));
        } finally {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheInboxHookFinishesWithinTheTimeClaudeGivesIt() =>
        Assert.True((IntelligenceX.Ledger.Contracts.LedgerInbox.CollectBudget + IntelligenceX.Ledger.Contracts.LedgerInbox.RecordBudget).TotalSeconds
            < AgentInstaller.HookTimeoutSeconds - 2);

    [Fact]
    public void UsageThatArrivesBeforeTheTurnIdIsKnownCountsForThatTurn() {
        var watch = new TurnWatch("thread");
        watch.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-1", tokenUsage = new { last = new { inputTokens = 100, totalTokens = 110 } } }));
        watch.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-0", tokenUsage = new { last = new { inputTokens = 999, totalTokens = 999 } } }));
        watch.Follow("turn-1");
        Assert.Equal(new TurnTokens(100, 0, 0, 110), watch.Tokens);
        // A new turn starts from zero rather than adding to the turn before it.
        var next = new TurnWatch("thread", watch.Tokens);
        next.Reset();
        next.Follow("turn-2");
        next.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-2", tokenUsage = new { last = new { inputTokens = 5, totalTokens = 6 } } }));
        Assert.Equal(new TurnTokens(5, 0, 0, 6), next.Tokens);
    }

    [Fact]
    public void ATurnFollowedAfterARestartKeepsTheTokensRecordedBeforeIt() {
        var directory = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(Path.Combine(directory, "runs"));
            var file = RunRecord.TokensFile(directory, "ask-1", 1);
            var before = new TurnWatch("thread", null, tokens => File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(tokens)));
            before.Follow("turn-1");
            before.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-1", tokenUsage = new { last = new { inputTokens = 100, cachedInputTokens = 60, outputTokens = 10, totalTokens = 110 } } }));

            var after = new TurnWatch("thread", RunRecord.LoadTokens(directory, "ask-1", 1));
            after.Follow("turn-1");
            after.Observe("thread/tokenUsage/updated", Json(new { threadId = "thread", turnId = "turn-1", tokenUsage = new { last = new { inputTokens = 200, cachedInputTokens = 150, outputTokens = 20, totalTokens = 220 } } }));
            Assert.Equal(new TurnTokens(300, 210, 30, 330), after.Tokens);
        } finally {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BootIdentitySurvivesServiceRestartsWithinOneBoot() {
        var directory = Path.Combine(Path.GetTempPath(), "ix-agent-boot-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(directory);
            var first = BootIdentity.Get(directory, "pc");
            Assert.StartsWith("boot-", first);
            Assert.Equal(first, BootIdentity.Get(directory, "pc"));
        } finally { Directory.Delete(directory, recursive: true); }
    }

    private static string Line(object value) => JsonSerializer.Serialize(value);
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);


    private static string ReviewAnswer(string verdict, string findings, string validation) =>
        "{\"outcome\":\"result\",\"text\":\"Summary.\",\"review\":{\"verdict\":\"" + verdict + "\",\"summary\":\"Looked at it.\"," +
        "\"findings\":[" + findings + "],\"validation\":[" + validation + "]}}";

    private static string Check(string name, string result, bool final) =>
        "{\"check\":\"" + name + "\",\"command\":\"dotnet test\",\"result\":\"" + result + "\",\"final\":" + (final ? "true" : "false") + ",\"notes\":\"\"}";

    private static string Finding(string severity, string detail = "Detail.") =>
        "{\"severity\":\"" + severity + "\",\"title\":\"Title\",\"file\":\"a.cs\",\"line\":1,\"detail\":\"" + detail + "\",\"recommendation\":\"Fix it.\"}";

    [Fact]
    public void AReviewPassesOnlyOnApprovalWithNoBlockingFindingAndNoFinalFailedCheck() {
        bool Pass(string answer) => JsonDocument.Parse(AgentService.ReviewResult(answer, "thread-1")!).RootElement.GetProperty("pass").GetBoolean();
        // A setup failure that was corrected and rerun does not count; the rerun does.
        Assert.True(Pass(ReviewAnswer("approve", Finding("medium"), Check("tests", "fail", false) + "," + Check("tests", "pass", true))));
        Assert.False(Pass(ReviewAnswer("approve", "", Check("tests", "pass", false) + "," + Check("tests", "fail", true))));
        Assert.False(Pass(ReviewAnswer("approve", Finding("high"), Check("tests", "pass", true))));
        Assert.False(Pass(ReviewAnswer("needs-attention", "", "")));
        var failed = JsonDocument.Parse(AgentService.ReviewResult(ReviewAnswer("approve", "", Check("build", "fail", true)), "thread-1")!).RootElement;
        Assert.Equal("build", Assert.Single(failed.GetProperty("failedChecks").EnumerateArray()).GetString());
        Assert.Null(AgentService.ReviewResult("{\"outcome\":\"result\",\"text\":\"No review.\"}", "thread-1"));
    }

    [Fact]
    public void ALongReviewDropsTheLeastSevereFindingsToFitAndStaysValidJson() {
        var findings = string.Join(",", Enumerable.Range(0, 40).Select(i => Finding(i == 0 ? "critical" : "low", new string('x', 300))));
        var result = AgentService.ReviewResult(ReviewAnswer("needs-attention", findings, Check("tests", "pass", true)), "thread-1")!;
        Assert.True(Encoding.UTF8.GetByteCount(result) <= 8192);
        var root = JsonDocument.Parse(result).RootElement;
        Assert.Contains("thread-1", root.GetProperty("truncated").GetString());
        Assert.Contains(root.GetProperty("findings").EnumerateArray(), f => f.GetProperty("severity").GetString() == "critical");
    }

    [Fact]
    public void AQueuedMessageIsConfirmedOnlyByATurnWhoseInputIsThatMessage() {
        static JsonElement Turns(params string[] inputs) => JsonDocument.Parse("[" + string.Join(",", inputs.Select(input =>
            "{\"items\":[{\"type\":\"userMessage\",\"content\":[{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(input) +
            "}]},{\"type\":\"agentMessage\",\"text\":\"Merging.\"}]}")) + "]").RootElement;
        const string notice = "Notice about your ask a-1: the helper is waiting.";
        // The same words already in the history are the baseline, so an unchanged history never confirms a new delivery.
        var before = Turns(notice, "Something the user typed.");
        Assert.Equal(1, CodexRunner.InputCount(before, notice));
        Assert.Equal(1, CodexRunner.InputCount(Turns(notice, "Something the user typed.", "Another user turn."), notice));
        // Only the message itself, taken again, raises the count; agent text with the same words doesn't.
        Assert.Equal(2, CodexRunner.InputCount(Turns(notice, "Something the user typed.", notice), notice));
        Assert.Equal(0, CodexRunner.InputCount(Turns("Something the user typed."), "Merging."));
    }

    [Fact]
    public void QueuedWakePickupRequiresTheExactUserInputInANewEnoughTurn() {
        const string notice = "Wake notice-1: checks passed.";
        using var rejected = JsonDocument.Parse("""
            [
              {"id":"old","startedAt":99,"items":[{"type":"userMessage","content":[{"type":"text","text":"Wake notice-1: checks passed."}]}]},
              {"id":"echo","startedAt":101,"items":[{"type":"agentMessage","text":"Wake notice-1: checks passed."}]},
              {"id":"quote","startedAt":102,"items":[{"type":"userMessage","content":[{"type":"text","text":"Quoted: Wake notice-1: checks passed."}]}]},
              {"id":"undated","startedAt":null,"items":[{"type":"userMessage","content":[{"type":"text","text":"Wake notice-1: checks passed."}]}]}
            ]
            """);
        using var exact = JsonDocument.Parse("""
            [{"id":"pickup","startedAt":103,"items":[{"type":"userMessage","content":[{"type":"text","text":"Wake notice-1: checks passed."}]}]}]
            """);
        var since = DateTimeOffset.FromUnixTimeSeconds(100);
        Assert.Null(CodexRunner.WakePickupTurn(rejected.RootElement, notice, since));
        Assert.Equal("pickup", CodexRunner.WakePickupTurn(exact.RootElement, notice, since));
        Assert.Null(CodexRunner.WakePickupTurn(exact.RootElement, notice + "\n", since, exactText: true));
        Assert.Null(CodexRunner.WakePickupTurn(exact.RootElement, notice, since, exactText: true, expectedTurnId: "other"));
        Assert.Equal("pickup", CodexRunner.WakePickupTurn(exact.RootElement, notice, since, exactText: true, expectedTurnId: "pickup"));
        var skewed = since.AddSeconds(10);
        Assert.Null(CodexRunner.WakePickupTurn(exact.RootElement, notice, skewed));
        Assert.Equal("pickup", CodexRunner.WakePickupTurn(exact.RootElement, notice, skewed, usingWriterClock: true));
        Assert.Null(CodexRunner.WakePickupTurn(exact.RootElement, notice, since.AddMinutes(6), usingWriterClock: true));
    }

    [Theory]
    [InlineData("01a236fc-d0b6-7210-b2d4-4540943ca185", "Wake test: checks passed.", "running")]
    [InlineData("01a236f4-4fd8-7210-b2d4-4540943ca185", "Wake test: checks passed.", null)]
    [InlineData("01a236fc-d0b6-4210-b2d4-4540943ca185", "Wake test: checks passed.", null)]
    [InlineData("01a236fc-d0b6-7210-72d4-4540943ca185", "Wake test: checks passed.", null)]
    [InlineData("01a236fc-d0b6-7210-b2d4-4540943ca185", "Another message.", null)]
    public void SteeredWakePickupRequiresTheExactInputAndANewEnoughNativeItem(string itemId, string input, string? expectedTurn) {
        const string notice = "Wake test: checks passed.";
        var started = new DateTimeOffset(2026, 12, 2, 12, 18, 39, TimeSpan.Zero);
        var sent = new DateTimeOffset(2026, 12, 2, 13, 37, 39, TimeSpan.Zero);
        using var history = JsonDocument.Parse($$"""
            [{"id":"running","startedAt":{{started.ToUnixTimeSeconds()}},"items":[
                {"type":"userMessage","content":[{"type":"text","text":"Work already in progress."}]},
                {"type":"userMessage","id":"{{itemId}}","content":[{"type":"text","text":"{{input}}"}]}
            ]}]
            """);

        Assert.Equal(expectedTurn, CodexRunner.WakePickupTurn(history.RootElement, notice, sent));
    }

    [Fact]
    public void AQueuedMessageCountsAsDeliveredOnlyWhenTheDaemonResumedTheThread() {
        // The exact output of codex 0.169 (app) and 0.162 (npm) on a machine without the local app-server daemon.
        const string parked = "Warning: message was queued, but could not resume thread 01a1f04c-2799-7f33-b8ee-8e45e5fc36f1: " +
            "start a local daemon or specify a server with --remote\n";
        const string old = "error: unexpected argument '--resume' found\n\n  tip: a similar argument exists: '--remote'\n";
        Assert.Equal(CodexRunner.QueueOutcome.Resumed, CodexRunner.ClassifyQueue(0, "", askedToResume: true));
        Assert.Equal(CodexRunner.QueueOutcome.Parked, CodexRunner.ClassifyQueue(0, parked, askedToResume: true));
        // With the Codex app holding the thread, the queued message is the app's next turn (seen live on win-pc).
        Assert.Equal(CodexRunner.QueueOutcome.HolderOwned, CodexRunner.ClassifyQueue(0, "Warning: message was queued, but could not " +
            "resume thread 01a1f068-824a-7fb1-9112-782fffce7e77: thread 01a1f068-824a-7fb1-9112-782fffce7e77 already has an active writer\n",
            askedToResume: true));
        Assert.Equal(CodexRunner.QueueOutcome.ResumeUnsupported, CodexRunner.ClassifyQueue(2, old, askedToResume: true));
        // Without --resume nothing asks the daemon, so the message is only parked.
        Assert.Equal(CodexRunner.QueueOutcome.Parked, CodexRunner.ClassifyQueue(0, "", askedToResume: false));
        Assert.Equal(CodexRunner.QueueOutcome.Failed, CodexRunner.ClassifyQueue(2, old, askedToResume: false));
        Assert.Equal(CodexRunner.QueueOutcome.Failed, CodexRunner.ClassifyQueue(1, "queue failed", askedToResume: true));
    }

    [Fact]
    public void ATurnStoppedByTheCodexUsageLimitIsToldApartFromOtherFailures() {
        using var limited = JsonDocument.Parse("{\"message\":\"You've hit your usage limit.\",\"codexErrorInfo\":\"usageLimitExceeded\"}");
        using var other = JsonDocument.Parse("{\"message\":\"Server overloaded.\",\"codexErrorInfo\":\"serverOverloaded\"}");
        Assert.True(new TurnOutcome("t", "failed", null, TurnTokens.None, "m", CodexRunner.ErrorText(limited.RootElement)).UsageLimited);
        Assert.False(new TurnOutcome("t", "failed", null, TurnTokens.None, "m", CodexRunner.ErrorText(other.RootElement)).UsageLimited);
        Assert.Equal("Server overloaded.", CodexRunner.ErrorText(other.RootElement));
    }


    [Fact]
    public void ChecksWithBlankNamesAreKeptApartByTheirCommands() {
        var answer = ReviewAnswer("approve", "",
            "{\"check\":\" \",\"command\":\"dotnet build\",\"result\":\"fail\",\"final\":true,\"notes\":\"\"}," +
            "{\"check\":\"\",\"command\":\"dotnet test\",\"result\":\"pass\",\"final\":true,\"notes\":\"\"}");
        var root = JsonDocument.Parse(AgentService.ReviewResult(answer, "thread-1")!).RootElement;
        Assert.False(root.GetProperty("pass").GetBoolean());
        Assert.Equal("dotnet build", Assert.Single(root.GetProperty("failedChecks").EnumerateArray()).GetString());

        // An unnamed check without a command is keyed by its position, never by a check that is named like one.
        var positional = ReviewAnswer("approve", "",
            "{\"check\":\"\",\"command\":\"\",\"result\":\"fail\",\"final\":true,\"notes\":\"\"}," + Check("#0", "pass", true));
        var kept = JsonDocument.Parse(AgentService.ReviewResult(positional, "thread-1")!).RootElement;
        Assert.False(kept.GetProperty("pass").GetBoolean());
        Assert.Equal("#0", Assert.Single(kept.GetProperty("failedChecks").EnumerateArray()).GetString());

        // Commands that differ only in case may check different things, so they stay apart.
        var cased = ReviewAnswer("approve", "",
            "{\"check\":\"\",\"command\":\"./check Foo\",\"result\":\"fail\",\"final\":true,\"notes\":\"\"}," +
            "{\"check\":\"\",\"command\":\"./check foo\",\"result\":\"pass\",\"final\":true,\"notes\":\"\"}");
        Assert.False(JsonDocument.Parse(AgentService.ReviewResult(cased, "thread-1")!).RootElement.GetProperty("pass").GetBoolean());
        // A check whose only attempt failed still fails, even when that attempt is marked superseded.
        var only = JsonDocument.Parse(AgentService.ReviewResult(ReviewAnswer("approve", "", Check("build", "fail", false)), "thread-1")!).RootElement;
        Assert.False(only.GetProperty("pass").GetBoolean());
        Assert.Equal("build", Assert.Single(only.GetProperty("failedChecks").EnumerateArray()).GetString());
    }

    [Fact]
    public void ACompactReviewFitsTheByteLimitEvenWhenItsTextIsEscapedNonAscii() {
        var name = new string('\u68c0', 100);
        var checks = string.Join(",", Enumerable.Range(0, 10).Select(i => "{\"check\":\"" + name + i + "\",\"command\":\"" + name +
            "\",\"result\":\"fail\",\"final\":true,\"notes\":\"" + name + "\"}"));
        var answer = "{\"outcome\":\"result\",\"text\":\"\",\"review\":{\"verdict\":\"approve\",\"summary\":\"" + new string('\u68c0', 3000) +
            "\",\"findings\":[],\"validation\":[" + checks + "]}}";
        var result = AgentService.ReviewResult(answer, "thread-1")!;
        Assert.True(Encoding.UTF8.GetByteCount(result) <= 8192);
        var root = JsonDocument.Parse(result).RootElement;
        Assert.False(root.GetProperty("pass").GetBoolean());
        Assert.NotEmpty(root.GetProperty("failedChecks").EnumerateArray());
    }

    [Fact]
    public void AReviewWhoseTextAloneIsTooLongStaysValidJsonWithItsDecision() {
        var notes = new string('n', 9000);
        var answer = "{\"outcome\":\"result\",\"text\":\"S\",\"review\":{\"verdict\":\"approve\",\"summary\":\"" + new string('s', 9000) +
            "\",\"findings\":[],\"validation\":[{\"check\":\"build\",\"command\":\"dotnet build\",\"result\":\"fail\",\"final\":true,\"notes\":\"" +
            notes + "\"}]}}";
        var result = AgentService.ReviewResult(answer, "thread-1")!;
        Assert.True(Encoding.UTF8.GetByteCount(result) <= 8192);
        var root = JsonDocument.Parse(result).RootElement;
        Assert.False(root.GetProperty("pass").GetBoolean());
        Assert.Equal("build", Assert.Single(root.GetProperty("failedChecks").EnumerateArray()).GetString());
        Assert.Contains("thread-1", root.GetProperty("truncated").GetString());
    }

    [Fact]
    public void AReviewThatEndsWithoutAVerdictStillAnswersInTheReviewShape() {
        var root = JsonDocument.Parse(AgentService.ReviewWithoutVerdict("Stopped with an open question.", "thread-1")).RootElement;
        Assert.False(root.GetProperty("pass").GetBoolean());
        Assert.Equal("needs-attention", root.GetProperty("verdict").GetString());
        Assert.Equal("Stopped with an open question.", root.GetProperty("summary").GetString());
    }
}
