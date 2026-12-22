using System.Collections.ObjectModel;
using System.Windows.Input;
using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Views;

namespace IntelligenceX.Desktop.Chat;

internal enum ChatLink { Off, Connecting, Ready, SignIn, SigningIn, Failed }

internal sealed record StarterRow(string Text, ICommand Ask);

/// <summary>One use on the start page: its name, its tool packs and questions to start with.</summary>
internal sealed record StarterGroup(string Name, string Packs, bool Available, IReadOnlyList<StarterRow> Questions);

/// <summary>Everything chat: the open conversation, the list of them, the connection to the chat service and signing in.</summary>
internal sealed class ChatDesk : Bindable {
    private readonly IChatServiceRuntime _runtime;
    private readonly ChatStore _store;
    private readonly Action<Action> _ui;
    private readonly Action<string> _openLink;
    private readonly string? _model;
    private IReadOnlyList<UseCase> _uses = [];
    private CancellationTokenSource? _stop;
    private Conversation? _running;
    private TaskCompletionSource<string?>? _prompt;
    private Task? _connecting;
    private string _draft = "", _input = "", _problem = "";
    private ChatLink _link;

    public ChatDesk(IChatServiceRuntime runtime, ChatStore store, Action<Action> ui, Action<string> openLink, string? model = null) {
        (_runtime, _store, _ui, _openLink, _model) = (runtime, store, ui, openLink, model);
        Send = new Command(() => _ = AskAsync(Draft, fromDraft: true));
        Stop = new Command(StopTurn);
        New = new Command(() => Open(null));
        Connect = new Command(() => _ = ConnectAsync());
        SignIn = new Command(() => _ = SignInAsync());
        Answer = new Command(() => _prompt?.TrySetResult(Input));
        Delete = new Command(() => _ = DeleteAsync());
    }

    public ObservableCollection<Conversation> Chats { get; } = [];
    public Conversation? Current { get; private set; }
    public IReadOnlyList<StarterGroup> Starters { get; private set; } = [];

    public ICommand Send { get; }
    public ICommand Stop { get; }
    public ICommand New { get; }
    public ICommand Connect { get; }
    public ICommand SignIn { get; }
    public ICommand Answer { get; }
    public ICommand Delete { get; }

    public string Draft { get => _draft; set { if (_draft == value) return; _draft = value ?? ""; Notify(nameof(Draft)); Notify(nameof(CanSend)); } }
    /// <summary>What the person types when signing in needs more than the browser.</summary>
    public string Input { get => _input; set { _input = value ?? ""; Notify(nameof(Input)); } }

    public bool IsStart => Current is null;
    public bool IsOpen => Current is not null;
    public bool HasChats => Chats.Count > 0;
    public bool IsRunning => _running is not null;
    public bool RunsHere => _running is not null && _running == Current;
    public bool CanSend => !IsRunning && _link is ChatLink.Ready && Draft.Trim().Length > 0;
    public bool NeedsSignIn => _link is ChatLink.SignIn;
    public bool IsSigningIn => _link is ChatLink.SigningIn;
    public bool HasFailed => _link is ChatLink.Failed;
    public bool IsReady => _link is ChatLink.Ready;
    public bool AsksForInput => _prompt is not null;
    public string Prompt { get; private set; } = "";
    public string Problem => _problem;
    public bool HasProblem => _problem.Length > 0;
    public string Model => _runtime.SessionPolicy?.RuntimeIdentity?.Model ?? _model ?? "";

    private IReadOnlyList<ToolPackInfoDto> Packs => _runtime.SessionPolicy?.Packs ?? [];

    /// <summary>The line in the question box: what chat can use, or why it can't start yet.</summary>
    public string Line => _link switch {
        ChatLink.Ready when IsRunning && !RunsHere => "Answering in “" + _running!.Title + "”",
        ChatLink.Ready => Packs.Count(Usable) switch { 0 => "No tool packs", 1 => "1 tool pack ready", var count => count + " tool packs ready" },
        ChatLink.SignIn => "Not signed in",
        ChatLink.SigningIn => "Waiting for the browser",
        ChatLink.Failed => "Chat isn't running",
        _ => "Starting chat"
    };

    private bool Usable(ToolPackInfoDto pack) => pack.Enabled && !Hidden().Contains(pack.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Packs that only belong to uses that are switched off. Any other pack, such as one a person added, stays.</summary>
    private string[] Hidden() {
        var on = _uses.SelectMany(use => use.Chat?.Packs ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return UseCase.All.SelectMany(use => use.Chat?.Packs ?? []).Where(id => !on.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Follows the uses that are on.</summary>
    public void Apply(IReadOnlyList<UseCase> uses) { _uses = uses; Refresh(); }

    private void Refresh() {
        Starters = _uses.Where(use => use.Chat is not null).Select(use => {
            var known = Packs.Where(pack => pack.Enabled && use.Chat!.Packs.Contains(pack.Id, StringComparer.OrdinalIgnoreCase)).Select(pack => pack.Name).ToArray();
            var ready = _link is ChatLink.Ready;
            return new StarterGroup(use.Name, known.Length > 0 ? string.Join(", ", known) : ready ? "Its tool packs aren't installed" : "", !ready || known.Length > 0,
                use.Chat!.Starters.Select(text => new StarterRow(text, new Command(() => Draft = text))).ToArray());
        }).ToArray();
        Notify();
    }

    /// <summary>Reads the stored chats once, at start.</summary>
    public async Task LoadAsync() {
        foreach (var chat in await _store.LoadAsync()) if (Chats.All(known => known.Id != chat.Id)) Chats.Add(Conversation.From(chat));
        Notify();
    }

    public void OpenLink(string url) => _openLink(url);

    public void Open(Conversation? chat) { Current = chat; Notify(); }

    private async Task DeleteAsync() {
        if (Current is not { } chat || chat == _running) return;
        Chats.Remove(chat);
        Open(null);
        await _store.DeleteAsync(chat.Id);
    }

    /// <summary>Starts the service, looks whether someone is signed in and asks which packs there are. Safe to call again.</summary>
    public Task ConnectAsync() {
        if (_link is ChatLink.Ready or ChatLink.SigningIn || _connecting is { IsCompleted: false }) return _connecting ?? Task.CompletedTask;
        return _connecting = Go();

        async Task Go() {
            Link(ChatLink.Connecting);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try {
                var login = await _runtime.EnsureLoginAsync(_ => Task.CompletedTask, limit.Token);
                await _runtime.EnsureRequestMetadataAsync(limit.Token);
                Link(login.IsAuthenticated ? ChatLink.Ready : ChatLink.SignIn);
            } catch (Exception error) when (error is not OutOfMemoryException) { Fail(error); }
        }
    }

    private void Fail(Exception error) {
        DeskLog.Write("Chat not started: " + error);
        Link(ChatLink.Failed, error is OperationCanceledException ? "The chat service took too long to start." : error.Message);
    }

    private void Link(ChatLink link, string problem = "") { _link = link; _problem = problem; Refresh(); }

    /// <summary>The service went away. The next question starts it again.</summary>
    public void Lost() => _ui(() => { if (_link is ChatLink.Ready && !IsRunning) { _link = ChatLink.Off; _ = ConnectAsync(); } });

    private async Task SignInAsync() {
        if (_link is ChatLink.SigningIn || IsRunning) return;
        Link(ChatLink.SigningIn);
        using var limit = _stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try {
            var result = await _runtime.StartLoginAsync(new() {
                OpenUrl = url => { _ui(() => _openLink(url.AbsoluteUri)); return Task.CompletedTask; },
                PromptForInput = AskForInput
            }, limit.Token);
            if (result.IsAuthenticated) { Link(ChatLink.Off); await ConnectAsync(); }
            else Link(ChatLink.SignIn, result.IsCanceled ? "" : result.Error ?? "Signing in didn't work.");
        } catch (OperationCanceledException) { Link(ChatLink.SignIn); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Sign-in failed: " + error.Message); Link(ChatLink.SignIn, error.Message); }
        finally { _stop = null; _prompt = null; Notify(); }
    }

    private Task<string?> AskForInput(ChatLoginPrompt prompt) {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui(() => { _prompt = answer; Prompt = prompt.PromptText; Input = ""; Notify(); });
        return answer.Task;
    }

    /// <summary>Stops the answer that is coming in, or signing in.</summary>
    private void StopTurn() { _prompt?.TrySetResult(null); _stop?.Cancel(); }

    /// <summary>Sends what the person agreed to. Tools that can change something are only on for this one answer.</summary>
    public Task RunAsync(ChatAction action) => AskAsync(action.Title, action.Reply, action.Changes);

    public void Dismiss(ChatTurn turn) {
        turn.ClearActions();
        if (Current is not { } chat) return;
        chat.Changed();
        _ = _store.SaveAsync(chat.Save());
    }

    public async Task AskAsync(string question, string? send = null, bool changes = false, bool fromDraft = false) {
        question = question.Trim();
        if (question.Length == 0 || IsRunning || _link is not ChatLink.Ready) return;
        if (fromDraft) Draft = "";
        var chat = Current ?? new Conversation();
        var turn = chat.Ask(question);
        Chats.Remove(chat);
        Chats.Insert(0, chat);
        (_running, Current) = (chat, chat);
        using var stop = _stop = new CancellationTokenSource();
        Notify();
        var saving = _store.SaveAsync(chat.Save());
        var id = "desktop-" + Guid.NewGuid().ToString("N");
        try {
            await _runtime.EnsureRequestMetadataAsync(stop.Token);
            // Without the list there is no way to tell which tools can change something, so nothing is sent.
            var tools = _runtime.ToolDefinitions ?? throw new InvalidOperationException("The chat service didn't say which tools it has.");
            var hidden = Hidden();
            var held = changes ? [] : tools.Where(tool => tool.IsWriteCapable).Select(tool => tool.Name).ToArray();
            var names = tools.GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First().DisplayName ?? group.Key, StringComparer.OrdinalIgnoreCase);
            string Name(string tool) => names.GetValueOrDefault(tool, tool);
            var request = new ChatRequest {
                RequestId = id, ThreadId = chat.ThreadId, Text = send ?? question,
                Options = new() { Model = _model, DisabledPackIds = hidden.Length > 0 ? hidden : null, DisabledTools = held.Length > 0 ? held : null }
            };
            ValueTask Update(ChatTurnUpdate update, CancellationToken _) { _ui(() => turn.Apply(update, Name)); return ValueTask.CompletedTask; }
            ChatTurnRunResult result;
            try { result = await _runtime.RunTurnAsync(request, Update, stop.Token); }
            catch (Exception error) when (!stop.IsCancellationRequested && chat.ThreadId is not null && ChatThreadRecoveryHeuristics.IsMissingTransportThreadError(error)) {
                chat.ThreadId = null;
                turn.Restart();
                result = await _runtime.RunTurnAsync(request with { ThreadId = null }, Update, stop.Token);
            }
            if (!string.IsNullOrWhiteSpace(result.Response.ThreadId)) chat.ThreadId = result.Response.ThreadId;
            turn.Finish(result.Response, Name);
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
            turn.End(AnswerState.Stopped);
            _ = CancelAsync(id);
        } catch (ChatServiceRequestException error) when (error.Code == "not_authenticated") {
            turn.End(AnswerState.Failed, "You need to sign in first.");
            _link = ChatLink.SignIn;
        } catch (Exception error) when (error is not OutOfMemoryException) {
            DeskLog.Write("Answer failed: " + error);
            turn.End(AnswerState.Failed, error.Message);
        }
        (_running, _stop) = (null, null);
        chat.Changed();
        Refresh();
        await saving;
        await _store.SaveAsync(chat.Save());
    }

    private async Task CancelAsync(string id) {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await _runtime.CancelTurnAsync(id, limit.Token); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("The service didn't confirm the stop: " + error.Message); }
    }
}
