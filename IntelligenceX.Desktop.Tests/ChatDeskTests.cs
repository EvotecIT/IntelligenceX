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
    public void Dispose() {
        // Some saves run on after the call that asked for them.
        foreach (var store in _stores) store.SettleAsync().Wait(TimeSpan.FromSeconds(10));
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private readonly List<ChatStore> _stores = [];
    private readonly List<ChatChoice> _kept = [];
    private readonly HashSet<string> _running = [], _keyed = [];
    private readonly List<ChatAccount> _accounts = [new("a", "ada@example.com", "plus")];

    private ChatDesk Desk() => Desk(new(ChatProvider.ChatGpt));

    private ChatDesk Desk(ChatChoice? choice) {
        _stores.Add(new(_folder));
        var desk = new ChatDesk(_service, _stores[^1], run => run(), _ => { }, choice, _kept.Add, new(server => Task.FromResult(_running.Contains(server)), provider => Task.FromResult<IReadOnlyList<ChatAccount>>(provider is ChatProvider.ChatGpt ? _accounts : []), _keyed.Contains));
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
    [InlineData("mutating: true\ntools: ad_reset\n", "ad_reset")]
    [InlineData("mutating: true\ntools: `AD_Reset`, ad_replication_summary, made_up\n", "ad_reset")]
    [InlineData("mutating: true\ntools: ad_reset, ad_unlock\n", "ad_reset,ad_unlock")]
    // A change that names no tool, or none that exists, can't be agreed to at all.
    [InlineData("mutating: true\n", null)]
    [InlineData("mutating: true\ntools: made_up\n", null)]
    [InlineData("mutating: true\ntools: ad_replication_summary\n", null)]
    // It didn't say it changes something, so nothing that does is on.
    [InlineData("mutating: false\ntools: ad_reset\n", "")]
    [InlineData("tools: ad_reset\n", "")]
    [InlineData("", "")]
    public async Task Agreeing_turns_on_only_the_tools_the_action_names(string field, string? allowed) {
        _service.ToolDefinitions = [.. _service.ToolDefinitions!, new() { Name = "ad_unlock", Description = "", DisplayName = "Unlock account", IsWriteCapable = true }];
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, request.Text == "/act sync" ? "Done" : Approval.Replace("MUTATING", field)));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        Assert.True(_desk.Current!.Waits);
        var action = _desk.Current.Turns[0].Actions[0];
        Assert.Equal(allowed is not null, action.CanRun);
        await _desk.RunAsync(action);
        Assert.Equal(allowed is null ? 1 : 2, _service.Asked.Count);
        await _desk.AskAsync("And now?");
        string[] all = ["ad_reset", "ad_unlock"];
        Assert.Equal(all, Held(0));
        Assert.Equal(all, Held(_service.Asked.Count - 1));
        if (allowed is null) return;
        var on = allowed.Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(all.Except(on), Held(1));
        // The person sees every one of them before the click.
        foreach (var tool in on) Assert.Contains(tool, action.Effect);
        Assert.Equal("Replicate now?", _desk.Current.Turns[1].Question);
        Assert.False(_desk.Current.Turns[0].HasActions);

        List<string> Held(int turn) => [.. _service.Asked[turn].Options!.DisabledTools ?? []];
    }

    /// <summary>The service doesn't run another name for a tool while the tool itself is off.</summary>
    [Fact]
    public async Task Agreeing_to_another_name_for_a_tool_turns_on_that_tool() {
        _service.ToolDefinitions = [.. _service.ToolDefinitions!,
            new() { Name = "ad_renew", AliasOf = "ad_reset", Description = "", IsWriteCapable = true }, new() { Name = "ad_unlock", Description = "", IsWriteCapable = true }];
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\ntools: ad_renew\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        await _desk.RunAsync(Assert.Single(_desk.Current!.Turns[0].Actions));
        Assert.Equal(["ad_unlock"], _service.Asked[^1].Options!.DisabledTools!);
    }

    [Fact]
    public async Task A_saved_action_keeps_its_tools_and_one_from_an_older_version_cannot_run() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\ntools: ad_reset\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        var next = Desk();
        await next.LoadAsync();
        var action = Assert.Single(next.Chats[0].Turns[0].Actions);
        Assert.Equal([new ChangeTool("ad_reset", "ad_reset")], action.Tools!);
        Assert.True(action.CanRun);
        // The tool is gone after the restart, so there is nothing left to agree to.
        _service.ToolDefinitions = [_service.ToolDefinitions![0]];
        await next.ConnectAsync();
        next.Open(next.Chats[0]);
        action = next.Chats[0].Turns[0].Actions[0];
        Assert.False(action.CanRun);
        Assert.Contains("isn't available", action.Effect);
        await next.RunAsync(action);
        Assert.Single(_service.Asked);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<ChatAction>("""{"Title":"Sync","Request":"","Reply":"/act sync","Changes":true}""")!.CanRun);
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
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\ntools: ad_reset\n")));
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
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\ntools: ad_reset\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Keep this");
        _desk.Open(null);
        await _desk.AskAsync("Drop this");
        var dropped = _desk.Current!.Id;
        await _desk.DeleteAsync(_desk.Current);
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

    [Fact]
    public async Task Questions_written_during_an_answer_go_out_in_order_and_leave_the_open_chat_alone() {
        var first = Pending();
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("One");
        await _desk.AskAsync("Two");
        var busy = _desk.Current!;
        _desk.Open(null);
        await _desk.AskAsync("Elsewhere");
        var other = _desk.Current!;
        await _desk.AskAsync("Elsewhere again");
        Assert.Single(_service.Asked);
        Assert.Equal(("Elsewhere", 2), (other.Title, other.Waiting.Count));
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "Next"));
        first.SetResult();
        await asking;
        Assert.Equal(["One", "Two", "Elsewhere", "Elsewhere again"], _service.Asked.Select(request => request.Text));
        Assert.Equal(["One", "Two"], busy.Turns.Select(turn => turn.Question));
        Assert.Same(other, _desk.Current);
        Assert.False(busy.HasWaiting || other.HasWaiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_or_failed_answer_holds_the_rest_back_until_the_person_sends_it(bool stopped) {
        var first = Pending();
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("One");
        await _desk.AskAsync("Two");
        if (stopped) _desk.Stop.Execute(null); else first.SetException(new IOException("Lost"));
        await asking;
        Assert.Single(_service.Asked);
        Assert.True(_desk.Current!.CanSendWaiting);
        // A restart doesn't send it either.
        var next = Desk();
        await next.LoadAsync();
        await next.ConnectAsync();
        Assert.Equal("Two", Assert.Single(next.Chats[0].Waiting).Text);
        Assert.Single(_service.Asked);
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "Done"));
        _desk.SendWaiting.Execute(null);
        Assert.Equal(["One", "Two"], _service.Asked.Select(request => request.Text));
    }

    [Fact]
    public async Task A_waiting_question_that_could_not_be_sent_keeps_waiting() {
        var first = Pending();
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("One");
        await _desk.AskAsync("Two");
        await _desk.AskAsync("Three");
        var tools = _service.ToolDefinitions;
        _service.ToolDefinitions = null;
        first.SetResult();
        await asking;
        var chat = _desk.Current!;
        Assert.Single(_service.Asked);
        Assert.Equal("One", Assert.Single(chat.Turns).Question);
        Assert.Equal(["Two", "Three"], chat.Waiting.Select(waiting => waiting.Text));
        Assert.True(chat.CanSendWaiting);
        Assert.Contains("still waits", _desk.Notice);
        _service.ToolDefinitions = tools;
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "Done"));
        _desk.SendWaiting.Execute(null);
        Assert.Equal(["One", "Two", "Three"], _service.Asked.Select(request => request.Text));
    }

    [Theory]
    [InlineData("mutating: true\ntools: ad_reset\n")]
    [InlineData("mutating: false\n")]
    public async Task An_action_that_was_suggested_to_another_account_cannot_run(string kind) {
        _service.Account = "a";
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", kind)));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        Assert.True(Assert.Single(_desk.Current!.Turns[0].Actions).CanRun);
        _service.Account = "b";
        await _desk.UseAsync(new(ChatProvider.ChatGpt, Account: "b"));
        _desk.Open(_desk.Chats[0]);
        var (action, asked) = (_desk.Current!.Turns[0].Actions[0], _service.Asked.Count);
        Assert.Equal((false, true), (action.CanRun, action.HasEffect));
        await _desk.RunAsync(action);
        Assert.Equal(asked, _service.Asked.Count);
        // A question that couldn't be sent takes the action along to its own turn, where it is still the other account's.
        var tools = _service.ToolDefinitions;
        _service.ToolDefinitions = null;
        await _desk.AskAsync("Anything else?");
        _service.ToolDefinitions = tools;
        var next = Desk();
        await next.LoadAsync();
        foreach (var desk in new[] { _desk, next }) {
            await desk.UseAsync(new(ChatProvider.ChatGpt, Account: "b"));
            action = Assert.Single(desk.Chats[0].Turns[^1].Actions);
            Assert.Equal((2, false), (desk.Chats[0].Turns.Count, action.CanRun));
        }
        // A server on this PC may see the whole chat, but nobody agreed to anything it said.
        _service.Models = [Model("m")];
        await _desk.UseAsync(new(ChatProvider.Local, "http://127.0.0.1:1234/v1"));
        Assert.True(_desk.Knows(_desk.Chats[0].Turns[0]));
        Assert.False(_desk.Chats[0].Turns[^1].Actions[0].CanRun);
        _service.Models = [];
        _service.Account = "a";
        await _desk.UseAsync(new(ChatProvider.ChatGpt, Account: "a"));
        Assert.True(_desk.Chats[0].Turns[^1].Actions[0].CanRun);
    }

    [Fact]
    public async Task A_decision_comes_before_the_questions_that_wait() {
        var first = Pending(Approval.Replace("MUTATING", "mutating: true\ntools: ad_reset\n"));
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("Fix it");
        await _desk.AskAsync("And then?");
        first.SetResult();
        await asking;
        Assert.Single(_service.Asked);
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "Fine"));
        _desk.Dismiss(_desk.Current!.Turns[0]);
        Assert.Equal("And then?", _service.Asked[1].Text);
        // What waited was never agreed to, so nothing that changes things is on for it.
        Assert.Equal(["ad_reset"], _service.Asked[1].Options!.DisabledTools!);
    }

    [Fact]
    public async Task Another_provider_does_not_get_waiting_questions_by_itself() {
        var first = Pending();
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("One");
        await _desk.AskAsync("Two");
        _desk.Stop.Execute(null);
        await asking;
        _desk.Current!.IsHeld = false;
        var asked = _service.Asked.Count;
        _service.Models = [Model("m")];
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "ready"));
        await _desk.UseAsync(new(ChatProvider.Copilot));
        Assert.True(_desk.IsReady);
        Assert.DoesNotContain("Two", _service.Asked.Skip(asked).Select(request => request.Text));
    }

    [Fact]
    public async Task Stopping_waits_until_the_service_has_ended_the_answer() {
        Pending();
        var tool = new TaskCompletionSource();
        _service.Tool = tool.Task;
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("One");
        _desk.Stop.Execute(null);
        Assert.NotNull(_service.Canceled);
        await _desk.AskAsync("Two");
        Assert.Equal((true, "Stopping"), (_desk.IsRunning, _desk.Current!.Turns[0].StepLine));
        tool.SetResult();
        await asking;
        Assert.False(_desk.IsRunning);
        Assert.Single(_service.Asked);
        Assert.True(_desk.Current.CanSendWaiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopped_or_failed_answer_holds_what_waits_in_other_chats_too(bool stopped) {
        var first = Pending();
        await _desk.ConnectAsync();
        var asking = _desk.AskAsync("One");
        _desk.Open(null);
        await _desk.AskAsync("Elsewhere");
        if (stopped) _desk.Stop.Execute(null); else first.SetException(new IOException("Lost"));
        await asking;
        Assert.Single(_service.Asked);
        Assert.True(_desk.Current!.CanSendWaiting);
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "Done"));
        _desk.SendWaiting.Execute(null);
        Assert.Equal(["One", "Elsewhere"], _service.Asked.Select(request => request.Text));
    }

    [Fact]
    public async Task What_is_saved_while_a_question_is_asked_again_keeps_the_old_answers() {
        await _desk.ConnectAsync();
        for (var number = 1; number <= Conversation.Step + 1; number++) await _desk.AskAsync("Question " + number);
        var chat = _desk.Current!;
        var answer = Pending("New");
        var asking = _desk.ResendAsync(chat.Turns[0], "Changed");
        await _desk.AskAsync("Later");
        _desk.Rename(chat, "Renamed");
        await _stores[^1].SettleAsync();
        var saved = Assert.Single(await new ChatStore(_folder).LoadAsync());
        Assert.Equal((Conversation.Step + 1, "Question 1", "t", "Renamed", "Later"), (saved.Turns.Length, saved.Turns[0].Question, saved.ThreadId, saved.Title, Assert.Single(saved.Waiting!)));
        answer.SetException(new IOException("Lost"));
        await asking;
        // What comes back is as long on screen as before.
        Assert.Equal((Conversation.Step + 1, Conversation.Step), (chat.Turns.Count, chat.Shown.Count));
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "New"));
        await _desk.ResendAsync(chat.Turns[0], "Changed");
        Assert.Equal("Changed", Assert.Single(Assert.Single(await new ChatStore(_folder).LoadAsync()).Turns).Question);
    }

    [Fact]
    public async Task An_edited_question_replaces_what_followed_in_a_thread_of_its_own() {
        await _desk.ConnectAsync();
        foreach (var question in new[] { "One", "Two", "Three" }) await _desk.AskAsync(question);
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "New", "t2"));
        await _desk.ResendAsync(_desk.Current!.Turns[1], "Two, but better");
        Assert.Equal(["One", "Two, but better"], _desk.Current.Turns.Select(turn => turn.Question));
        Assert.Null(_service.Asked[^1].ThreadId);
        Assert.Equal([new ChatEarlierTurn("One", "Answer")], _service.Asked[^1].EarlierTurns!);
        Assert.Equal("t2", _desk.Current.ThreadId);
    }

    [Fact]
    public async Task The_old_answer_comes_back_when_there_is_no_new_one() {
        await _desk.ConnectAsync();
        await _desk.AskAsync("One");
        await _desk.AskAsync("Two");
        _service.Turn = (_, _, _) => throw new IOException("Lost");
        await _desk.ResendAsync(_desk.Current!.Turns[0], "Changed");
        Assert.Equal(["One", "Two"], _desk.Current.Turns.Select(turn => turn.Question));
        Assert.Equal("t", _desk.Current.ThreadId);
        Assert.Contains("Lost", _desk.Notice);
        Assert.True(_desk.Current.Turns[1].CanRetry);
        Assert.Equal(["One", "Two"], Assert.Single(await new ChatStore(_folder).LoadAsync()).Turns.Select(turn => turn.Question));
    }

    [Fact]
    public async Task An_approved_change_is_never_sent_twice() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, request.Text == "/act sync" ? "Done" : Approval.Replace("MUTATING", "mutating: true\ntools: ad_reset\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        await _desk.RunAsync(_desk.Current!.Turns[0].Actions[0]);
        foreach (var chat in new[] { _desk.Current, Conversation.From(_desk.Current.Save()) }) Assert.False(chat.Turns[1].CanRetry || chat.Turns[1].CanEdit);
        await _desk.ResendAsync(_desk.Current.Turns[1], "Again");
        Assert.Equal(2, _service.Asked.Count);
    }

    [Fact]
    public async Task Editing_a_question_says_when_actions_that_ran_leave_the_chat() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, request.Text == "Fix it" ? Approval.Replace("MUTATING", "mutating: true\ntools: ad_reset\n") : "Done"));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        var turns = _desk.Current!.Turns;
        _desk.Edit(turns[0]);
        Assert.DoesNotContain("actions you ran", _desk.AskAgainNote);
        // The question stays open while the action runs.
        await _desk.RunAsync(turns[0].Actions[0]);
        Assert.Contains("actions you ran", _desk.AskAgainNote);
        await _desk.AskAsync("Thanks");
        _desk.Edit(turns[2]);
        Assert.Equal([false, false, true], turns.Select(turn => turn.IsEditing));
        Assert.DoesNotContain("actions you ran", _desk.AskAgainNote);
    }

    [Fact]
    public async Task Search_pins_and_names_shape_the_list_and_survive_a_restart() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, request.Text == "Old" ? "The certificate on DC04 has expired" : "Fine"));
        await _desk.ConnectAsync();
        foreach (var question in new[] { "Old", "Middle", "New" }) { _desk.Open(null); await _desk.AskAsync(question); }
        var old = _desk.Chats[2];
        _desk.Pin(old, true);
        Assert.Equal(["Old", "New", "Middle"], _desk.Found.Select(chat => chat.Title));
        // A question that waits counts as the latest there is.
        var answer = Pending();
        _desk.Open(_desk.Chats[0]);
        var asking = _desk.AskAsync("Busy");
        _desk.Open(_desk.Chats.Single(chat => chat.Title == "Middle"));
        await _desk.AskAsync("Waits");
        Assert.Equal(["Old", "Middle", "New"], _desk.Found.Select(chat => chat.Title));
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, "Fine"));
        answer.SetResult();
        await asking;
        _desk.Search = "dc04 CERTIFICATE";
        Assert.Equal("…on DC04 has expired", Assert.Single(_desk.Found).Hit);
        _desk.Search = "nowhere";
        Assert.True(_desk.FindsNothing);
        _desk.Search = "";
        _desk.Rename(old, "Branch office");
        _desk.Open(old);
        await _desk.AskAsync("More");
        Assert.Equal("Branch office", old.Title);
        var next = Desk();
        await next.LoadAsync();
        Assert.Equal(("Branch office", true), (next.Found[0].Title, next.Found[0].IsPinned));
        await next.DeleteAsync(next.Found[0]);
        Assert.Equal(2, next.Found.Count);
    }

    [Fact]
    public void A_long_chat_shows_its_end_and_brings_in_the_rest_on_request() {
        SavedTurn Turn(int number) => new("Question " + number, "Answer", AnswerState.Done, null, [], [], 1);
        var chat = Conversation.From(new("a", "Long", null, DateTimeOffset.UtcNow, Enumerable.Range(0, 100).Select(Turn).ToArray()));
        Assert.Equal((Conversation.Step, "Question 99"), (chat.Shown.Count, chat.Shown[^1].Question));
        chat.ShowEarlier();
        Assert.Equal(chat.Turns.Skip(100 - 2 * Conversation.Step), chat.Shown);
        chat.Ask("Next");
        Assert.Same(chat.Turns[^1], chat.Shown[^1]);
        chat.ShowLatest();
        Assert.Equal(Conversation.Step, chat.Shown.Count);
        chat.CutFrom(chat.Shown[0]);
        Assert.Equal(chat.Turns.TakeLast(Conversation.Step), chat.Shown);
    }

    [Fact]
    public async Task Thinking_time_is_offered_and_sent_only_when_the_model_takes_it() {
        _service.Models = [Model("deep") with { SupportedReasoningEfforts = [new() { ReasoningEffort = "low" }, new() { ReasoningEffort = "xhigh" }] }, Model("plain")];
        var desk = Desk(new(ChatProvider.Copilot, null, "deep"));
        await desk.ConnectAsync();
        Assert.Equal(["Automatic", "Low", "Extra high"], desk.Efforts.Select(row => row.Name));
        await desk.AskAsync("One");
        desk.Efforts[2].Pick.Execute(null);
        Assert.Equal("xhigh", _kept[^1].Effort);
        await desk.AskAsync("Two");
        desk.Models[1].Pick.Execute(null);
        Assert.False(desk.HasEfforts);
        await desk.AskAsync("Three");
        Assert.Equal([null, "xhigh", null], _service.Asked.Select(request => request.Options!.ReasoningEffort));
    }

    [Fact]
    public async Task A_key_goes_to_the_service_and_not_into_the_settings() {
        _service.Models = [Model("one")];
        var desk = Desk(null);
        desk.Setup.Address = "https://models.example.com/v1";
        desk.Setup.Key = " made-up-key ";
        desk.Setup.UseAddress.Execute(null);
        Assert.True(desk.IsReady);
        Assert.Equal(["made-up-key"], _service.Keys);
        Assert.Equal("", desk.Setup.Key);
        Assert.True(desk.Setup.HasKey);
        var settings = new DeskSettings().With(_kept[^1]);
        Assert.True(settings.Choice()!.HasKey);
        Assert.DoesNotContain("made-up-key", System.Text.Json.JsonSerializer.Serialize(settings));
        await desk.ForgetKeyAsync();
        Assert.Null(_service.Keys[^1]);
        Assert.False(settings.With(_kept[^1]).Choice()!.HasKey);
    }

    [Fact]
    public async Task A_key_that_was_not_confirmed_is_not_used_and_can_be_removed() {
        _service.KeyError = new IOException("raw");
        var desk = Desk(null);
        await desk.UseAsync(new(ChatProvider.Local, "https://models.example.com/v1"), "made-up-key");
        Assert.True(desk.HasFailed);
        Assert.Empty(_service.Asked);
        // The service may have kept it all the same.
        _service.KeyError = null;
        await desk.ForgetKeyAsync();
        Assert.Equal([null], _service.Keys);
        Assert.False(desk.Choice!.HasKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_provider_picked_while_a_key_is_on_its_way_stays(bool forget) {
        _service.Models = [Model("one")];
        var desk = Desk(null);
        ChatChoice first = new(ChatProvider.Local, "https://models.example.com/v1");
        if (forget) await desk.UseAsync(first, "made-up-key");
        _service.KeyWork = new();
        var work = forget ? desk.ForgetKeyAsync() : desk.UseAsync(first, "made-up-key");
        await desk.UseAsync(new(ChatProvider.Copilot));
        await work;
        Assert.Equal((ChatProvider.Copilot, true), (desk.Choice!.Provider, desk.IsReady));
        Assert.Equal(ChatProvider.Copilot, _kept[^1].Provider);
    }

    [Theory]
    [InlineData("https://MODELS.example.com/Tenant/v1", true)]
    [InlineData("https://models.example.com/tenant/v1", false)]
    public async Task Only_the_address_with_the_key_says_that_one_is_saved(string typed, bool has) {
        _service.Models = [Model("one")];
        var desk = Desk(null);
        await desk.UseAsync(new(ChatProvider.Local, "https://models.example.com/Tenant/v1"), "made-up-key");
        desk.Setup.Address = typed;
        Assert.Equal(has, desk.Setup.HasKey);
    }

    [Fact]
    public async Task The_account_that_is_left_can_be_picked_when_the_one_in_use_is_gone() {
        _service.Account = "gone";
        await _desk.ConnectAsync();
        await _desk.Setup.LookAsync();
        var row = _desk.Setup.Accounts[0];
        Assert.Equal(("ada@example.com", false, true), (row.Text, row.IsCurrent, row.CanUse));
        _service.Account = "a";
        row.Use.Execute(null);
        Assert.Equal(("a", true), (_desk.Choice!.Account, _desk.Setup.Accounts[0].IsCurrent));
    }

    [Fact]
    public async Task A_chat_that_names_no_account_is_not_passed_on_to_one() {
        await new ChatStore(_folder).SaveAsync(new("old", "Old", "t", DateTimeOffset.UtcNow, [new("Before", "Answer", AnswerState.Done, null, [], [], 1, nameof(ChatProvider.ChatGpt))]));
        _service.Account = "a";
        await _desk.LoadAsync();
        await _desk.ConnectAsync();
        _desk.Open(_desk.Chats[0]);
        Assert.True(_desk.HasUnseen);
        // Asking it again would tell this account something new, so the button says who gets it.
        Assert.Equal((false, "Ask ChatGPT"), (_desk.Knows(_desk.Current!.Turns[0]), _desk.AskAgain));
        Assert.EndsWith("goes to ada@example.com.", _desk.AskAgainNote);
        await _desk.AskAsync("Now");
        Assert.Null(_service.Asked[^1].EarlierTurns);
        Assert.True(_desk.Knows(_desk.Current.Turns[1]));
    }

    [Fact]
    public async Task Chat_stays_with_its_account_and_another_one_does_not_see_earlier_messages() {
        _service.Account = "a";
        _accounts.Add(new("b", "bob@example.com"));
        await _desk.ConnectAsync();
        Assert.Equal("a", _desk.Choice!.Account);
        await _desk.AskAsync("For Ada");
        await _desk.Setup.LookAsync();
        Assert.Equal(["ada@example.com", "bob@example.com"], _desk.Setup.Accounts.Take(2).Select(row => row.Text));
        Assert.Equal([true, false], _desk.Setup.Accounts.Take(2).Select(row => row.IsCurrent));
        _service.Account = "b";
        _desk.Setup.Accounts[1].Use.Execute(null);
        Assert.Equal("b", _desk.Choice.Account);
        _desk.Open(_desk.Chats[0]);
        Assert.True(_desk.HasUnseen);
        await _desk.AskAsync("For Bob");
        Assert.Null(_service.Asked[^1].EarlierTurns);
        // The service's thread holds what the first account said.
        Assert.Null(_service.Asked[^1].ThreadId);
    }

    [Fact]
    public async Task Canceling_another_sign_in_goes_back_to_the_account_that_was_in_use() {
        _service.Account = "a";
        await _desk.ConnectAsync();
        _service.Login = (_, _) => Task.FromResult(new ChatLoginResult(false, null, IsCanceled: true));
        await _desk.AddAccountAsync();
        Assert.Equal(("a", true), (_desk.Choice!.Account, _desk.IsReady));
        Assert.Equal(2, _service.Restarts);
    }

    /// <summary>An answer that comes when the test says so.</summary>
    private TaskCompletionSource Pending(string text = "Answer") {
        var ready = new TaskCompletionSource();
        _service.Turn = async (request, _, stop) => { await ready.Task.WaitAsync(stop); return Answer(request, text); };
        return ready;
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
        public string? Canceled, Code, Account;
        public int Logins, Restarts;
        /// <summary>Set when a tool goes on after the service was asked to stop.</summary>
        public Task Tool = Task.CompletedTask;
        private CancellationTokenSource? _ending;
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
            return Broken is { } error ? Task.FromException<ChatLoginResult>(error) : Task.FromResult(new ChatLoginResult(SignedIn, SignedIn ? Account : null));
        }
        public Task<IReadOnlyList<ModelInfoDto>> ListModelsAsync(CancellationToken cancellationToken) => ModelsError is { } error ? Task.FromException<IReadOnlyList<ModelInfoDto>>(error) : Task.FromResult(Models);
        public List<string?> Keys { get; } = [];
        public Exception? KeyError;
        public TaskCompletionSource? KeyWork;
        public async Task SaveKeyAsync(string? key, CancellationToken cancellationToken) {
            if (KeyWork is { } work) await work.Task.WaitAsync(cancellationToken);
            if (KeyError is { } error) throw error;
            Keys.Add(key);
        }
        public Task RestartAsync(CancellationToken cancellationToken) { Restarts++; return Task.CompletedTask; }
        public async Task<ChatLoginResult> StartLoginAsync(ChatLoginCallbacks callbacks, CancellationToken cancellationToken) {
            if (Login is { } login) return await login(callbacks, cancellationToken);
            if (Code is not null) await callbacks.ShowCode!(Code, new("https://github.com/login/device"));
            return new(SignedIn = true, null);
        }
        public Task CancelTurnAsync(string requestId, CancellationToken cancellationToken) { Canceled = requestId; _ending?.Cancel(); return Task.CompletedTask; }
        public async Task<ChatTurnRunResult> RunTurnAsync(ChatRequest request, Func<ChatTurnUpdate, CancellationToken, ValueTask>? onUpdate, CancellationToken cancellationToken) {
            Asked.Add(request);
            using var ending = _ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try { return await Turn(request, update => onUpdate!(update, cancellationToken), ending.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { await Tool; throw new ChatServiceRequestException("Chat canceled by client.", "chat_canceled"); }
            finally { _ending = null; }
        }
    }
}
