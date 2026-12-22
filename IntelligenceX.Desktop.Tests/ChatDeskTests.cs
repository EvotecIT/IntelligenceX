using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Chat;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public sealed class ChatDeskTests : IDisposable {
    private const string Approval = "Ready.\n\n[Action]\nix:action:v1\nid: sync\ntitle: Replicate now?\nrequest: Pull changes on DC04.\nMUTATINGreply: /act sync";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ix-chats-" + Guid.NewGuid().ToString("N"));
    private readonly FakeService _service = new();
    private readonly ChatDesk _desk;

    public ChatDeskTests() => _desk = Desk();
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private readonly List<ChatChoice> _kept = [];
    private readonly HashSet<string> _running = [];

    private ChatDesk Desk() => Desk(new(ChatProvider.ChatGpt));

    private ChatDesk Desk(ChatChoice? choice) {
        var desk = new ChatDesk(_service, new ChatStore(_folder), run => run(), _ => { }, choice, _kept.Add, new(server => Task.FromResult(_running.Contains(server)), provider => Task.FromResult(provider is ChatProvider.ChatGpt)));
        desk.Apply(UseCase.All);
        return desk;
    }

    [Fact]
    public async Task Text_and_tools_show_while_the_answer_comes_in() {
        var seen = new List<string>();
        _service.Turn = async (request, update, _) => {
            await update(Status(request, ChatStatusCodes.ToolRunning));
            seen.Add(_desk.Current!.Turns[0].StepLine);
            await update(Status(request, ChatStatusCodes.ToolCompleted));
            await update(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Text = "All " })!);
            seen.Add(_desk.Current.Turns[0].Answer);
            return Answer(request, "All good");
        };
        await _desk.ConnectAsync();
        await _desk.AskAsync("Is replication healthy?");
        var turn = Assert.Single(_desk.Current!.Turns);
        Assert.Equal(["Replication summary", "All "], seen);
        Assert.Equal(("All good", AnswerState.Done), (turn.Answer, turn.State));
        Assert.True(Assert.Single(turn.Steps).IsDone);
        Assert.Equal("t", _desk.Current.ThreadId);
    }

    [Theory]
    [InlineData("mutating: true\n", true)]
    [InlineData("mutating: false\n", false)]
    [InlineData("", false)]
    public async Task Tools_that_change_things_are_on_only_for_an_approved_change(string field, bool allowed) {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, request.Text == "/act sync" ? "Done" : Approval.Replace("MUTATING", field)));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        Assert.True(_desk.Current!.Waits);
        await _desk.RunAsync(_desk.Current.Turns[0].Actions[0]);
        await _desk.AskAsync("And now?");
        Assert.Equal(["ad_reset"], Held(0));
        Assert.Equal(allowed ? [] : ["ad_reset"], Held(1));
        Assert.Equal(["ad_reset"], Held(2));
        Assert.Equal("Replicate now?", _desk.Current.Turns[1].Question);
        Assert.False(_desk.Current.Turns[0].HasActions);

        List<string> Held(int turn) => [.. _service.Asked[turn].Options!.DisabledTools ?? []];
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_service_does_not_list_its_tools() {
        await _desk.ConnectAsync();
        _service.ToolDefinitions = null;
        await _desk.AskAsync("Hello");
        Assert.Empty(_service.Asked);
        Assert.Equal(AnswerState.Failed, _desk.Current!.Turns[0].State);
    }

    [Fact]
    public async Task A_use_that_is_off_takes_its_packs_along_but_not_shared_or_added_ones() {
        await _desk.ConnectAsync();
        _desk.Apply(UseCase.All.Where(use => use.Id != "active-directory").ToArray());
        await _desk.AskAsync("Hello");
        var off = _service.Asked[0].Options!.DisabledPackIds!;
        Assert.Contains("active_directory", off);
        Assert.DoesNotContain("eventlog", off);
        Assert.DoesNotContain("my_plugin", off);
        Assert.Equal("2 tool packs ready", _desk.Line);
    }

    [Fact]
    public async Task What_the_model_writes_after_its_tools_replaces_the_draft_before_them() {
        var seen = new List<string>();
        _service.Turn = async (request, update, _) => {
            await update(Asked(request, ChatStatusCodes.Thinking));
            await update(Delta(request, "Let me check."));
            await update(Asked(request, ChatStatusCodes.PhaseExecute));
            seen.Add(_desk.Current!.Turns[0].Answer);
            await update(Delta(request, "Two"));
            await update(Delta(request, " servers"));
            seen.Add(_desk.Current.Turns[0].Answer);
            return Answer(request, "Two servers.");
        };
        await _desk.ConnectAsync();
        await _desk.AskAsync("How many?");
        Assert.Equal(["Let me check.", "Two servers"], seen);

        static ChatTurnUpdate Asked(ChatRequest request, string status) => ChatTurnUpdate.FromMessage(new ChatStatusMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Status = status })!;
        static ChatTurnUpdate Delta(ChatRequest request, string text) => ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Text = text })!;
    }

    [Fact]
    public async Task Stop_keeps_what_was_written_and_tells_the_service() {
        _service.Turn = async (request, update, stop) => {
            await update(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Text = "Half" })!);
            _desk.Stop.Execute(null);
            await Task.Delay(Timeout.Infinite, stop);
            return Answer(request, "never");
        };
        await _desk.ConnectAsync();
        await _desk.AskAsync("Long question");
        Assert.Equal(("Half", AnswerState.Stopped), (_desk.Current!.Turns[0].Answer, _desk.Current.Turns[0].State));
        Assert.Equal(_service.Asked[0].RequestId, _service.Canceled);
        Assert.False(_desk.IsRunning);
    }

    [Fact]
    public async Task A_conversation_the_service_forgot_is_started_again_once() {
        await _desk.ConnectAsync();
        await _desk.AskAsync("First");
        Assert.True(_service.Asked[0] is { ThreadId: null, NewThread: true, EarlierTurns: null });
        _service.Turn = (request, _, _) => request.ThreadId is null ? Task.FromResult(Answer(request, "Back", "t2")) : throw new InvalidOperationException("Transport thread not found.");
        await _desk.AskAsync("Second");
        Assert.Equal("Back", _desk.Current!.Turns[1].Answer);
        Assert.Equal("t2", _desk.Current.ThreadId);
        Assert.True(_service.Asked[^1].NewThread);
        Assert.Equal([new ChatEarlierTurn("First", "Answer")], _service.Asked[^1].EarlierTurns!);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("http://127.0.0.1:1234/v1", true)]
    [InlineData("https://models.example.com/v1", false)]
    public async Task Another_provider_gets_earlier_messages_only_on_this_pc(string? server, bool gets) {
        await _desk.ConnectAsync();
        await _desk.AskAsync("First");
        _service.Models = [Model("m")];
        var next = Desk(server is null ? new(ChatProvider.Copilot) : new(ChatProvider.Local, server));
        await next.LoadAsync();
        await next.ConnectAsync();
        next.Open(next.Chats[0]);
        Assert.Equal(!gets, next.HasUnseen);
        await next.AskAsync("Second");
        Assert.Equal(gets, _service.Asked[^1].EarlierTurns is not null);
        await next.AskAsync("Third");
        Assert.Equal(gets ? ["First", "Second"] : ["Second"], _service.Asked[^1].EarlierTurns!.Select(turn => turn.Question));
    }

    [Theory]
    [InlineData("https://MODELS.example.com/Team/v1/", true)]
    [InlineData("https://models.example.com/team/v1", false)]
    [InlineData("https://models.example.com:8443/Team/v1", false)]
    public void A_server_only_sees_what_it_was_asked_itself(string server, bool same) =>
        Assert.Equal(same, new ChatChoice(ChatProvider.Local, server).MaySee(new ChatChoice(ChatProvider.Local, "https://models.example.com/Team/v1").Source));

    [Fact]
    public async Task The_sample_service_passes_the_check() => Assert.NotEmpty((await new SampleChat().RunTurnAsync(new() { RequestId = "1", Text = "Ready?" }, null, default)).Response.Text);

    [Fact]
    public async Task An_approval_that_could_not_be_sent_is_offered_again() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        var first = _desk.Current!.Turns[0];
        var (action, tools) = (Assert.Single(first.Actions), _service.ToolDefinitions);
        _service.ToolDefinitions = null;
        for (var attempt = 0; attempt < 2; attempt++) {
            await _desk.RunAsync(action);
            Assert.Single(_service.Asked);
            Assert.Equal(action, Assert.Single(_desk.Current.Turns.SelectMany(turn => turn.Actions)));
            Assert.True(_desk.Current.Waits);
        }
        _service.ToolDefinitions = tools;
        _service.Turn = (_, _, _) => throw new InvalidOperationException("Lost");
        await _desk.RunAsync(action);
        // This time it may have run, so it isn't offered again.
        Assert.Empty(_desk.Current.Turns.SelectMany(turn => turn.Actions));
    }

    [Fact]
    public async Task A_stopped_answer_keeps_its_beginning_and_an_example_of_an_action() {
        var text = "Start " + new string('x', 70_000) + "\n```\n[Action]\nix:action:v1\n```\nEnd";
        _service.Turn = async (request, update, stop) => {
            foreach (var part in new[] { text, "\n[Action]\nix:action:v1\nid: one" })
                await update(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Text = part })!);
            _desk.Stop.Execute(null);
            await Task.Delay(Timeout.Infinite, stop);
            return Answer(request, "never");
        };
        await _desk.ConnectAsync();
        await _desk.AskAsync("Long question");
        Assert.Equal(text, _desk.Current!.Turns[0].Answer);
    }

    [Fact]
    public async Task A_chat_that_is_too_long_to_read_again_keeps_its_last_good_copy_and_says_so() {
        var desk = new ChatDesk(_service, new ChatStore(_folder, 2_000), run => run(), _ => { }, new(ChatProvider.ChatGpt));
        await desk.ConnectAsync();
        await desk.AskAsync("Short");
        Assert.False(desk.Current!.IsUnsaved);
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, new string('x', 3_000)));
        await desk.AskAsync("Long");
        Assert.True(desk.Current.IsUnsaved);
        // The question was written before its answer turned out too long.
        Assert.Equal(["Short", "Long"], Assert.Single(await new ChatStore(_folder, 2_000).LoadAsync()).Turns.Select(turn => turn.Question));
    }

    [Fact]
    public async Task Stopping_a_sign_in_also_ends_its_question() {
        _service.SignedIn = false;
        await _desk.ConnectAsync();
        Task<string?>? asked = null;
        _service.Login = async (callbacks, stop) => {
            asked = callbacks.PromptForInput!(new("login", "prompt", "Paste the address"));
            await Task.Delay(Timeout.Infinite, stop);
            return new(false, null);
        };
        _desk.SignIn.Execute(null);
        Assert.True(_desk.AsksForInput && _desk.ShowsCard);
        _desk.Stop.Execute(null);
        Assert.Null(await asked!.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Signing_in_opens_the_question_box() {
        _service.SignedIn = false;
        await _desk.ConnectAsync();
        Assert.True(_desk.NeedsSignIn);
        await _desk.AskAsync("Too early");
        Assert.Empty(_service.Asked);
        _desk.SignIn.Execute(null);
        Assert.True(_desk.IsReady);
    }

    [Fact]
    public async Task A_service_that_does_not_start_says_so_and_can_be_tried_again() {
        _service.Broken = new IOException("The service file is missing.");
        await _desk.ConnectAsync();
        Assert.True(_desk.HasFailed);
        Assert.Equal("The service file is missing.", _desk.Problem);
        _service.Broken = null;
        await _desk.ConnectAsync();
        Assert.True(_desk.IsReady);
    }

    [Fact]
    public async Task Chats_come_back_after_a_restart_and_deleted_ones_do_not() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Keep this");
        _desk.Open(null);
        await _desk.AskAsync("Drop this");
        var dropped = _desk.Current!.Id;
        _desk.Delete.Execute(null);
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(Path.Combine(_folder, dropped + ".json")), 5000));
        var next = Desk();
        await next.LoadAsync();
        var chat = Assert.Single(next.Chats);
        Assert.Equal(("Keep this", "Ready.", "t"), (chat.Title, chat.Turns[0].Answer, chat.ThreadId));
        Assert.True(chat.Waits);
        Assert.True(chat.Turns[0].Actions[0].Changes);
    }

    [Fact]
    public async Task Nothing_starts_before_a_provider_is_picked() {
        _running.Add(LocalModelServers.OllamaBaseUrl);
        var desk = Desk(null);
        await desk.ConnectAsync();
        Assert.True(desk.IsPicking);
        Assert.False(desk.CanGoBack);
        Assert.Equal(0, _service.Logins);
        Assert.Equal([true, false], desk.Setup.Accounts.Select(row => row.IsGood));
        Assert.Equal([false, true], desk.Setup.Servers.Select(row => row.CanUse));
        Assert.Equal([true, false], desk.Setup.Servers.Select(row => row.CanGet));
    }

    [Fact]
    public async Task A_picked_provider_is_saved_and_checked_without_tools_and_leaves_no_chat() {
        _service.Models = [Model("embed", type: "embeddings"), Model("small"), Model("big", state: "loaded")];
        var desk = Desk(null);
        await desk.UseAsync(new(ChatProvider.Local, LocalModelServers.OllamaBaseUrl));
        Assert.True(desk.IsReady);
        Assert.Equal(1, _service.Restarts);
        Assert.Equal(new ChatChoice(ChatProvider.Local, LocalModelServers.OllamaBaseUrl, "big"), _kept[^1]);
        Assert.Equal(["small", "big"], desk.Models.Select(row => row.Name));
        var check = Assert.Single(_service.Asked).Options!;
        Assert.Equal("big", check.Model);
        Assert.Equal(["ad_replication_summary", "ad_reset"], check.DisabledTools!);
        Assert.False(desk.HasChats);
        await desk.AskAsync("Hello");
        Assert.Equal("big", _service.Asked[1].Options!.Model);
    }

    [Fact]
    public async Task A_model_that_was_picked_before_is_kept_while_it_is_offered() {
        _service.Models = [Model("one", isDefault: true), Model("two")];
        var kept = Desk(new(ChatProvider.Copilot, null, "two"));
        await kept.ConnectAsync();
        Assert.Equal("two", kept.Model);
        Assert.Empty(_service.Asked);
        var gone = Desk(new(ChatProvider.Copilot, null, "three"));
        await gone.ConnectAsync();
        Assert.Equal("one", gone.Model);
        gone.Models[1].Pick.Execute(null);
        Assert.Equal("two", _kept[^1].Model);
        Assert.True(gone.Models[1].IsCurrent);
    }

    [Fact]
    public async Task A_model_without_tools_says_so_and_gets_none() {
        _service.Models = [Model("talker", can: ["completion"]), Model("worker", can: ["completion", "tools"])];
        var desk = Desk(new(ChatProvider.Local, LocalModelServers.OllamaBaseUrl));
        await desk.ConnectAsync();
        Assert.Contains("can't use tools", desk.Line);
        Assert.Equal([true, false], desk.Models.Select(row => row.HasNote));
        await desk.AskAsync("Hello");
        Assert.Equal(["ad_replication_summary", "ad_reset"], _service.Asked[0].Options!.DisabledTools!);
        desk.Models[1].Pick.Execute(null);
        await desk.AskAsync("Hello");
        Assert.Equal(["ad_reset"], _service.Asked[1].Options!.DisabledTools!);
    }

    [Theory]
    [InlineData("models_failed", false, "Ollama isn't running.")]
    [InlineData("models_failed", true, "raw")]
    [InlineData("access_denied", true, "Ollama asks for a key")]
    public async Task A_local_server_problem_says_what_to_do(string code, bool running, string expected) {
        if (running) _running.Add(LocalModelServers.OllamaBaseUrl);
        _service.ModelsError = new ChatServiceRequestException("raw", code);
        var desk = Desk(new(ChatProvider.Local, LocalModelServers.OllamaBaseUrl));
        await desk.ConnectAsync();
        Assert.True(desk.HasFailed);
        Assert.StartsWith(expected, desk.Problem);
        Assert.False(desk.CanSignInAgain);
    }

    [Fact]
    public async Task A_server_that_stops_later_is_named_in_the_chat() {
        _service.Models = [Model("one")];
        var desk = Desk(new(ChatProvider.Local, LocalModelServers.OllamaBaseUrl));
        await desk.ConnectAsync();
        _service.Turn = (_, _, _) => throw new ChatServiceRequestException("raw", "chat_failed");
        await desk.AskAsync("Hello");
        Assert.StartsWith("Ollama isn't running.", desk.Current!.Turns[0].Error);
    }

    [Fact]
    public async Task Copilot_shows_its_code_then_checks_and_a_refused_plan_is_explained() {
        _service.SignedIn = false;
        _service.Code = "WDJB-MJHT";
        var desk = Desk(null);
        await desk.UseAsync(new(ChatProvider.Copilot));
        Assert.True(desk.NeedsSignIn);
        var seen = new List<string>();
        desk.PropertyChanged += (_, _) => { if (desk.HasCode) seen.Add(desk.Code); };
        _service.ModelsError = new ChatServiceRequestException("raw", "access_denied");
        desk.SignIn.Execute(null);
        Assert.Contains("WDJB-MJHT", seen);
        Assert.False(desk.HasCode);
        Assert.True(desk.CanSignInAgain);
        Assert.Contains("Copilot plan", desk.Problem);
        (_service.ModelsError, _service.Models) = (null, [Model("one")]);
        await desk.ConnectAsync();
        Assert.True(desk.IsReady);
        Assert.Single(_service.Asked);
    }

    [Fact]
    public async Task An_expired_sign_in_leads_back_to_signing_in() {
        _service.ModelsError = new ChatServiceRequestException("raw", "not_authenticated");
        await _desk.ConnectAsync();
        Assert.True(_desk.NeedsSignIn);
    }

    [Fact]
    public async Task Another_provider_can_be_picked_while_the_first_one_is_checked() {
        _service.Models = [Model("one")];
        _service.Turn = async (request, _, stop) => { await Task.Delay(Timeout.Infinite, stop); return Answer(request, "never"); };
        var desk = Desk(null);
        var first = desk.UseAsync(new(ChatProvider.Copilot));
        Assert.True(desk.IsChecking);
        desk.Change.Execute(null);
        Assert.True(desk.IsPicking && desk.CanGoBack);
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "ready"));
        await desk.UseAsync(new(ChatProvider.Local, LocalModelServers.OllamaBaseUrl));
        await first;
        Assert.True(desk.IsReady);
        Assert.Equal("Ollama", desk.Provider);
        Assert.Equal(_service.Asked[0].RequestId, _service.Canceled);
    }

    private static ModelInfoDto Model(string name, string? type = null, string? state = null, bool isDefault = false, string[]? can = null) =>
        new() { Id = name, Model = name, ModelType = type, RuntimeState = state, IsDefault = isDefault, Capabilities = can ?? [] };

    private static ChatTurnUpdate Status(ChatRequest request, string status) => ChatTurnUpdate.FromMessage(new ChatStatusMessage {
        Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Status = status, ToolName = "ad_replication_summary", ToolCallId = "1", DurationMs = 100 })!;

    private static ChatTurnRunResult Answer(ChatRequest request, string text, string thread = "t") =>
        new(new() { Kind = ChatServiceMessageKind.Response, RequestId = request.RequestId, ThreadId = thread, Text = text }, null);

    private sealed class FakeService : IChatServiceRuntime {
        public bool SignedIn = true;
        public Exception? Broken;
        public string? Canceled, Code;
        public int Logins, Restarts;
        public Exception? ModelsError;
        public Func<ChatLoginCallbacks, CancellationToken, Task<ChatLoginResult>>? Login;
        public IReadOnlyList<ModelInfoDto> Models = [];
        public List<ChatRequest> Asked { get; } = [];
        public Func<ChatRequest, Func<ChatTurnUpdate, ValueTask>, CancellationToken, Task<ChatTurnRunResult>> Turn = (request, _, _) => Task.FromResult(Answer(request, "Answer"));

        public SessionPolicyDto? SessionPolicy { get; } = new() {
            ReadOnly = true, DangerousToolsEnabled = false, MaxToolRounds = 1, ParallelTools = true, AllowMutatingParallelToolCalls = false,
            Packs = [.. new[] { "active_directory", "eventlog", "my_plugin" }.Select(id => new ToolPackInfoDto { Id = id, Name = id, Tier = CapabilityTier.ReadOnly, Enabled = true, IsDangerous = false })]
        };
        public IReadOnlyList<ToolDefinitionDto>? ToolDefinitions { get; set; } = [
            new() { Name = "ad_replication_summary", Description = "", DisplayName = "Replication summary" }, new() { Name = "ad_reset", Description = "", IsWriteCapable = true }];

        public Task EnsureRequestMetadataAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ChatLoginResult> EnsureLoginAsync(Func<string, Task> status, CancellationToken cancellationToken) {
            Logins++;
            return Broken is { } error ? Task.FromException<ChatLoginResult>(error) : Task.FromResult(new ChatLoginResult(SignedIn, null));
        }
        public Task<IReadOnlyList<ModelInfoDto>> ListModelsAsync(CancellationToken cancellationToken) => ModelsError is { } error ? Task.FromException<IReadOnlyList<ModelInfoDto>>(error) : Task.FromResult(Models);
        public Task RestartAsync(CancellationToken cancellationToken) { Restarts++; return Task.CompletedTask; }
        public async Task<ChatLoginResult> StartLoginAsync(ChatLoginCallbacks callbacks, CancellationToken cancellationToken) {
            if (Login is { } login) return await login(callbacks, cancellationToken);
            if (Code is not null) await callbacks.ShowCode!(Code, new("https://github.com/login/device"));
            return new(SignedIn = true, null);
        }
        public Task CancelTurnAsync(string requestId, CancellationToken cancellationToken) { Canceled = requestId; return Task.CompletedTask; }
        public Task<ChatTurnRunResult> RunTurnAsync(ChatRequest request, Func<ChatTurnUpdate, CancellationToken, ValueTask>? onUpdate, CancellationToken cancellationToken) {
            Asked.Add(request);
            return Turn(request, update => onUpdate!(update, cancellationToken), cancellationToken);
        }
    }
}
