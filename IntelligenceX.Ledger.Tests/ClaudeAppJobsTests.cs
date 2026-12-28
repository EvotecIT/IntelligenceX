using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

/// <summary>Claude jobs in a chat of the app: the agent's side and the chat's hook, working on the same folder.</summary>
public sealed class ClaudeAppJobsTests : IDisposable {
    private const string Chat = "6b1f0c7e-3a52-4c1e-9d0e-0f2a4b6c8d10", Other = "0d5c3f0a-5b0c-4a53-8a55-1f9d7c2b6e11", Job = "a4f1c2d3-0b1a-4c5d-8e9f-001122334455";
    private readonly string _state = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
    private readonly string _config;

    public ClaudeAppJobsTests() {
        Directory.CreateDirectory(_state);
        _config = Path.Combine(_state, "agent.json");
        File.WriteAllText(_config, JsonSerializer.Serialize(new { machineId = "builder", coordinationConfig = Path.Combine(_state, "none.json"), stateDirectory = _state }));
        File.WriteAllText(Path.Combine(_state, "boot.json"), """{"BootId":"boot"}""");
    }

    private async Task<(int Exit, string Text)> HookAsync(string session, string name, string? prompt = null, string? mode = null) {
        using var output = new StringWriter();
        var exit = await LedgerInbox.RunAsync(_config, new StringReader(JsonSerializer.Serialize(new {
            session_id = session, hook_event_name = name, prompt, permission_mode = mode, file_path = LedgerInbox.WakeSignalPath(_state, session)
        })), output, LedgerTestLimits.UnhurriedInbox);
        return (exit, output.ToString());
    }

    private async Task TurnOnAsync() {
        await HookAsync(Chat, "SessionStart");
        await HookAsync(Other, "SessionStart");
        await HookAsync(Chat, "UserPromptSubmit", ClaudeAppJobs.On);
    }

    private Task<TurnOutcome> Run(string turn, bool resume, Action accepted, CancellationToken token) =>
        new ClaudeAppRunner(_state, TimeSpan.FromMilliseconds(20)).RunTurnAsync(Job, turn, resume, Path.Combine(_state, "work"), "Fix the parser.",
            AgentService.HelperOutputSchema, "opus", null, TimeSpan.FromHours(3), () => { accepted(); return Task.CompletedTask; }, token);

    private static async Task Until(Func<bool> done, CancellationToken token) { while (!done()) await Task.Delay(10, token); }

    // Protects the only way jobs run without a CLI sign-in: one turn starts per job, only in the chosen chat, and its answer comes back.
    [Fact]
    public async Task AJobRunsOnceInTheChosenChatAndItsAnswerSurvivesARestart() {
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        await TurnOnAsync();
        var folder = Path.Combine(ClaudeAppJobs.Root(_state), Job, "one");
        var accepted = 0;
        using var restart = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var turn = Run("one", false, () => accepted++, restart.Token);
        await Until(() => File.Exists(Path.Combine(folder, ClaudeAppJobs.JobFile)), limit.Token);

        Assert.Equal(0, (await HookAsync(Other, "FileChanged")).Exit);
        Assert.DoesNotContain("Ledger job", (await HookAsync(Other, "UserPromptSubmit", "hello")).Text);
        var signal = await HookAsync(Chat, "FileChanged");
        Assert.Equal(2, signal.Exit);
        Assert.Equal(0, (await HookAsync(Chat, "FileChanged")).Exit);
        Assert.Equal(0, accepted);
        var started = (await HookAsync(Chat, "UserPromptSubmit", signal.Text)).Text;
        Assert.Contains(JsonEncodedText.Encode(Path.Combine(folder, ClaudeAppJobs.PromptFile)).ToString(), started);
        Assert.Contains("model opus", started);
        Assert.DoesNotContain("Ledger job.", (await HookAsync(Chat, "UserPromptSubmit", "anything else")).Text);
        await Until(() => accepted == 1, limit.Token);

        await restart.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        turn = Run("one", true, () => accepted++, limit.Token);
        File.WriteAllText(Path.Combine(folder, ClaudeAppJobs.AnswerFile), """{"outcome":"result","text":"Parser fixed."}""");
        var outcome = await turn;
        Assert.Equal(("completed", ("result", "Parser fixed.")), (outcome.Status, AgentService.ParseAnswer(outcome.FinalText)));
        Assert.Equal(0, (await HookAsync(Chat, "FileChanged")).Exit);

        // A later turn is a new subagent, so it is pointed at the earlier one.
        _ = Run("two", true, () => { }, limit.Token);
        var next = Path.Combine(ClaudeAppJobs.Root(_state), Job, "two", ClaudeAppJobs.JobFile);
        await Until(() => File.Exists(next), limit.Token);
        Assert.Contains(Path.Combine(folder, ClaudeAppJobs.AnswerFile), File.ReadAllText(Path.Combine(Path.GetDirectoryName(next)!, ClaudeAppJobs.PromptFile)));
        await limit.CancelAsync();
    }

    // Protects cancelled work: nobody is waiting for a job the agent stopped refreshing, so opening the chat must not start it.
    [Fact]
    public async Task AJobTheAgentNoLongerWaitsForIsNotStarted() {
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        await TurnOnAsync();
        var turn = Run("one", false, () => { }, limit.Token);
        var job = Path.Combine(ClaudeAppJobs.Root(_state), Job, "one", ClaudeAppJobs.JobFile);
        await Until(() => File.Exists(job), limit.Token);
        await limit.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.False(File.Exists(job));
        Assert.Equal(0, (await HookAsync(Chat, "FileChanged")).Exit);
        Assert.DoesNotContain("Ledger job.", (await HookAsync(Chat, "UserPromptSubmit", "hello")).Text);
    }

    // Protects the workspace: a job that ran too long or was cancelled still runs in the chat until the chat says otherwise,
    // also after the chat stopped taking new jobs.
    [Fact]
    public async Task NothingElseRunsUntilTheChatConfirmsTheStop() {
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        await TurnOnAsync();
        var folder = Path.Combine(ClaudeAppJobs.Root(_state), Job, "one");
        var answer = Path.Combine(folder, ClaudeAppJobs.AnswerFile);
        var started = false;
        var turn = Run("one", false, () => started = true, limit.Token);
        await Until(() => File.Exists(Path.Combine(folder, ClaudeAppJobs.JobFile)), limit.Token);
        await HookAsync(Chat, "UserPromptSubmit", "hello");
        await Until(() => started, limit.Token);
        await HookAsync(Chat, "UserPromptSubmit", ClaudeAppJobs.Off);

        File.WriteAllText(answer, "{\"stopped\":false");
        Assert.False(new ClaudeAppRunner(_state).Stop(Job, DateTimeOffset.UtcNow));
        File.WriteAllText(answer, "{\"stopped\":false}");
        Assert.False(new ClaudeAppRunner(_state).Stop(Job, DateTimeOffset.UtcNow));
        Assert.False(turn.IsCompleted);
        File.Delete(answer);
        File.Delete(Path.Combine(folder, ClaudeAppJobs.StopFile));
        File.SetLastWriteTimeUtc(Path.Combine(folder, ClaudeAppJobs.ClaimFile), DateTime.UtcNow.AddHours(-4));
        await Until(() => File.Exists(Path.Combine(folder, ClaudeAppJobs.StopFile)), limit.Token);
        Assert.False(turn.IsCompleted);
        Assert.False(new ClaudeAppRunner(_state).Stop(Job, DateTimeOffset.UtcNow));
        Assert.Equal(2, (await HookAsync(Chat, "FileChanged")).Exit);
        Assert.Contains("Ledger job to stop", (await HookAsync(Chat, "UserPromptSubmit", ClaudeAppJobs.Trigger)).Text);
        Assert.DoesNotContain("Ledger job to stop", (await HookAsync(Chat, "UserPromptSubmit", "hello")).Text);
        File.WriteAllText(answer, ClaudeAppJobs.Stopped);
        Assert.Equal("timed-out", (await turn).Status);
        Assert.True(new ClaudeAppRunner(_state).Stop(Job, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task AnAnswerInTheWrongFormatFailsTheTurnOnlyAfterTheStop() {
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        await TurnOnAsync();
        var folder = Path.Combine(ClaudeAppJobs.Root(_state), Job, "one");
        var runner = new ClaudeAppRunner(_state, TimeSpan.FromMilliseconds(20)) { InvalidLimit = TimeSpan.FromMilliseconds(100) };
        var turn = runner.RunTurnAsync(Job, "one", false, _state, "Fix the parser.", AgentService.HelperOutputSchema, null, null,
            TimeSpan.FromHours(3), () => Task.CompletedTask, limit.Token);
        await Until(() => File.Exists(Path.Combine(folder, ClaudeAppJobs.JobFile)), limit.Token);
        await HookAsync(Chat, "UserPromptSubmit", "hello");
        File.WriteAllText(Path.Combine(folder, ClaudeAppJobs.AnswerFile), "{}");
        await Until(() => File.Exists(Path.Combine(folder, ClaudeAppJobs.StopFile)), limit.Token);
        Assert.Equal(2, (await HookAsync(Chat, "FileChanged")).Exit);
        Assert.Contains("Ledger job to stop", (await HookAsync(Chat, "UserPromptSubmit", ClaudeAppJobs.Trigger)).Text);
        Assert.False(turn.IsCompleted);
        File.WriteAllText(Path.Combine(folder, ClaudeAppJobs.AnswerFile), ClaudeAppJobs.Stopped);
        var outcome = await turn;
        Assert.Equal(("failed", "{}"), (outcome.Status, outcome.FinalText));
    }

    [Fact]
    public async Task AJobEndedByAClosedChatIsNotStoppedAgainWhenTheChatReturns() {
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        await TurnOnAsync();
        var folder = Path.Combine(ClaudeAppJobs.Root(_state), Job, "one");
        var turn = Run("one", false, () => { }, limit.Token);
        await Until(() => File.Exists(Path.Combine(folder, ClaudeAppJobs.JobFile)), limit.Token);
        await HookAsync(Chat, "UserPromptSubmit", "hello");
        await limit.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        var runner = new ClaudeAppRunner(_state);
        var closed = DateTimeOffset.UtcNow + ClaudeAppJobs.AliveFor + TimeSpan.FromMinutes(1);
        Assert.False(runner.Stop(Job, DateTimeOffset.UtcNow));
        Assert.False(runner.Stop(Job, closed));
        Assert.True(runner.Stop(Job, closed + ClaudeAppRunner.ClosedLimit + TimeSpan.FromMinutes(1)));
        Assert.Equal(0, (await HookAsync(Chat, "FileChanged")).Exit);
    }

    // The app sends this shape as the first message of a chat without a project folder.
    [Fact]
    public async Task TheAppsNotesBeforeTheLineDoNotHideIt() {
        await HookAsync(Chat, "SessionStart");
        await HookAsync(Chat, "UserPromptSubmit", "<system-reminder>\nType \"" + ClaudeAppJobs.On + "\" in a chat.\n</system-reminder>\n\nExplain it.");
        Assert.Null(ClaudeAppJobs.Host(_state));
        await HookAsync(Chat, "UserPromptSubmit", "<system-reminder>\nNo folder was chosen.\n</system-reminder>\n\n\n" + ClaudeAppJobs.On);
        Assert.Equal(Chat, ClaudeAppJobs.Host(_state));
    }

    // Protects the user's other sessions: only an open app chat that can work without approvals takes jobs by itself,
    // and it never takes them from a chat that is still open or after the user said no.
    [Fact]
    public async Task AnyOpenChatTakesTheJobsOnlyWhenTheMachineAllowsItAndNoOtherChatDoes() {
        const string bypass = "bypassPermissions";
        var entryPoint = Environment.GetEnvironmentVariable("CLAUDE_CODE_ENTRYPOINT");
        try {
            Environment.SetEnvironmentVariable("CLAUDE_CODE_ENTRYPOINT", "claude-desktop");
            await HookAsync(Chat, "SessionStart");
            await HookAsync(Other, "SessionStart");
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", bypass);
            Assert.Null(ClaudeAppJobs.Host(_state));

            Directory.CreateDirectory(ClaudeAppJobs.Root(_state));
            File.WriteAllText(Path.Combine(ClaudeAppJobs.Root(_state), "any"), "");
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", "default");
            await HookAsync(Chat, "UserPromptSubmit", "<scheduled-task name=\"news\">\nRead the news.\n</scheduled-task>", bypass);
            Environment.SetEnvironmentVariable("CLAUDE_CODE_ENTRYPOINT", "sdk-cli");
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", bypass);
            Assert.Null(ClaudeAppJobs.Host(_state));

            Environment.SetEnvironmentVariable("CLAUDE_CODE_ENTRYPOINT", "claude-desktop");
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", bypass);
            await HookAsync(Other, "UserPromptSubmit", "Write the docs.", bypass);
            Assert.Equal(Chat, ClaudeAppJobs.Host(_state));
            File.SetLastWriteTimeUtc(Path.Combine(ClaudeAppJobs.Root(_state), "seen-" + Chat), DateTime.UtcNow - ClaudeAppJobs.AliveFor);
            await HookAsync(Other, "UserPromptSubmit", "Write the docs.", bypass);
            Assert.Equal(Other, ClaudeAppJobs.Host(_state));

            await HookAsync(Other, "UserPromptSubmit", ClaudeAppJobs.Off, bypass);
            await HookAsync(Other, "UserPromptSubmit", "Write the docs.", bypass);
            Assert.Null(ClaudeAppJobs.Host(_state));
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", bypass);
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", "default");
            Assert.Null(ClaudeAppJobs.Host(_state));
            await HookAsync(Other, "UserPromptSubmit", ClaudeAppJobs.On, bypass);
            await HookAsync(Other, "UserPromptSubmit", "Write the docs.", "default");
            Assert.Equal(Other, ClaudeAppJobs.Host(_state));
            // A chat that said no keeps its answer when the chosen one closes.
            await HookAsync(Chat, "UserPromptSubmit", ClaudeAppJobs.Off, bypass);
            File.SetLastWriteTimeUtc(Path.Combine(ClaudeAppJobs.Root(_state), "seen-" + Other), DateTime.UtcNow - ClaudeAppJobs.AliveFor);
            await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.", bypass);
            Assert.Equal(Other, ClaudeAppJobs.Host(_state));
        } finally { Environment.SetEnvironmentVariable("CLAUDE_CODE_ENTRYPOINT", entryPoint); }
    }

    // A working chat can be busy for longer than an idle one gets to pick a job up.
    [Fact]
    public async Task AJobWaitsForAChatThatIsStillWorking() {
        using var limit = new CancellationTokenSource(LedgerTestLimits.Hang);
        await TurnOnAsync();
        await HookAsync(Chat, "UserPromptSubmit", "Fix the parser.");
        var runner = new ClaudeAppRunner(_state, TimeSpan.FromMilliseconds(20)) { PickupLimit = TimeSpan.FromMilliseconds(100) };
        var turn = runner.RunTurnAsync(Job, "one", false, _state, "Fix the parser.", AgentService.HelperOutputSchema, null, null,
            TimeSpan.FromHours(3), () => Task.CompletedTask, limit.Token);
        await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
        Assert.False(turn.IsCompleted);
        // The end of an earlier turn, reported late, says nothing about this one.
        ClaudeAppJobs.TurnEnded(_state, Chat, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
        Assert.True(ClaudeAppJobs.Busy(_state, Chat));
        await HookAsync(Chat, "Stop");
        Assert.Equal("rejected", (await turn).Status);
    }

    [Fact]
    public async Task ClaudeTakesJobsOnlyWhileTheChosenChatIsOpen() {
        var published = new List<SignInFact>();
        var prompted = false;
        var service = new AgentService(new AgentSettings {
            MachineId = "builder", ReporterConfig = "", CoordinationConfig = "", StateDirectory = _state, WorkspaceRoot = Path.Combine(_state, "work"), Capabilities = []
        }, "builder", new LedgerReadClient(new LedgerClientSettings { Endpoint = "http://127.0.0.1:9/", ReadToken = new string('r', 32) }), published.Add) {
            SignInPrompt = (_, _) => { prompted = true; return Task.CompletedTask; }
        };
        service.ObserveCheck("claude", "signed-out");
        service.ObserveCheck("claude", "signed-out");
        Assert.False(service.CanCreateHelper("claude"));
        Assert.False(prompted);

        await TurnOnAsync();
        var now = DateTimeOffset.UtcNow;
        service.CheckAppChat(now);
        Assert.True(service.CanCreateHelper("claude"));
        service.CheckAppChat(now + ClaudeAppJobs.AliveFor + TimeSpan.FromMinutes(1));
        Assert.False(service.CanCreateHelper("claude"));
        Assert.Equal(AgentService.AppChatClosed, published[^1].Reason);

        await HookAsync(Chat, "FileChanged");
        service.CheckAppChat(DateTimeOffset.UtcNow);
        Assert.True(service.CanCreateHelper("claude"));
        await HookAsync(Chat, "UserPromptSubmit", ClaudeAppJobs.Off);
        Assert.Null(ClaudeAppJobs.Host(_state));
        service.CheckAppChat(DateTimeOffset.UtcNow);
        Assert.False(service.CanCreateHelper("claude"));
    }

    public void Dispose() { try { Directory.Delete(_state, recursive: true); } catch (IOException) { } }
}
