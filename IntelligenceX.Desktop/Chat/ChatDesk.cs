using System.Collections.ObjectModel;
using System.Windows.Input;
using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Views;
using IntelligenceX.OpenAI;

namespace IntelligenceX.Desktop.Chat;

internal enum ChatLink { Off, Choose, Connecting, Checking, Ready, SignIn, SigningIn, Failed }

/// <summary>One model in the list next to the question box.</summary>
internal sealed record ModelRow(string Name, string Note, bool IsCurrent, ICommand Pick) { public bool HasNote => Note.Length > 0; }

/// <summary>How long the model thinks before it answers. <paramref name="Name"/> is what a person reads.</summary>
internal sealed record EffortRow(string Name, string Note, bool IsCurrent, ICommand Pick) { public bool HasNote => Note.Length > 0; }

internal sealed record StarterRow(string Text, ICommand Ask);

/// <summary>One use on the start page: its name, its tool packs and questions to start with.</summary>
internal sealed record StarterGroup(string Name, string Packs, bool Available, IReadOnlyList<StarterRow> Questions);

/// <summary>Everything chat: the open conversation, the list of them, the connection to the chat service and signing in.</summary>
internal sealed partial class ChatDesk : Bindable {
    private readonly IChatServiceRuntime _runtime;
    private readonly ChatStore _store;
    private readonly Action<Action> _ui;
    private readonly Action<string> _openLink;
    private readonly Action<ChatChoice> _keep;
    private readonly ChatSurroundings _around;
    private IReadOnlyList<ModelInfoDto> _models = [];
    private CancellationTokenSource? _connect;
    private Task? _signingIn, _keying;
    private CancellationTokenSource? _keyStop;
    private int _switch;
    private bool _check, _picking, _denied;
    private Uri? _codePage;
    private IReadOnlyList<UseCase> _uses = [];
    private CancellationTokenSource? _stop;
    private Conversation? _running;
    private TaskCompletionSource<string?>? _prompt;
    private Task? _connecting;
    private string _draft = "", _input = "", _problem = "";
    private ChatLink _link;

    public ChatDesk(IChatServiceRuntime runtime, ChatStore store, Action<Action> ui, Action<string> openLink, ChatChoice? choice = null, Action<ChatChoice>? keep = null, ChatSurroundings? around = null) {
        (_runtime, _store, _ui, _openLink, Choice, _keep, _around) = (runtime, store, ui, openLink, choice, keep ?? (_ => { }), around ?? ChatSurroundings.None);
        Send = new Command(() => _ = AskAsync(Draft, fromDraft: true));
        Stop = new Command(StopTurn);
        New = new Command(() => Open(null));
        Connect = new Command(() => _ = ConnectAsync());
        SignIn = new Command(() => _signingIn = SignInAsync());
        Change = new Command(() => ShowProviders(true));
        Back = new Command(() => ShowProviders(false));
        OpenCodePage = new Command(() => { if (_codePage is { } page) _openLink(page.AbsoluteUri); });
        Answer = new Command(() => _prompt?.TrySetResult(Input));
        SendWaiting = new Command(ReleaseWaiting);
        HideNotice = new Command(() => Say(""));
        ClearSearch = new Command(() => Search = "");
        Setup = new ChatSetup(this, _around, openLink);
    }

    public ObservableCollection<Conversation> Chats { get; } = [];
    public Conversation? Current { get; private set; }
    public IReadOnlyList<StarterGroup> Starters { get; private set; } = [];
    /// <summary>Where the answers come from, or null before the first pick.</summary>
    public ChatChoice? Choice { get; private set; }
    public ChatSetup Setup { get; }
    public IReadOnlyList<ModelRow> Models { get; private set; } = [];

    public ICommand Send { get; }
    public ICommand Stop { get; }
    public ICommand New { get; }
    public ICommand Connect { get; }
    public ICommand SignIn { get; }
    public ICommand Change { get; }
    public ICommand Back { get; }
    public ICommand OpenCodePage { get; }
    public ICommand Answer { get; }
    /// <summary>Sends what was held back after an answer was stopped or failed.</summary>
    public ICommand SendWaiting { get; }
    public ICommand HideNotice { get; }
    public ICommand ClearSearch { get; }

    public string Draft { get => _draft; set { if (_draft == value) return; _draft = value ?? ""; Notify(nameof(Draft)); Notify(nameof(CanSend)); Notify(nameof(ShowsSend)); } }
    /// <summary>What the person types when signing in needs more than the browser.</summary>
    public string Input { get => _input; set { _input = value ?? ""; Notify(nameof(Input)); } }

    public bool IsStart => Current is null;
    public bool IsOpen => Current is not null;
    public bool HasChats => Chats.Count > 0;
    public bool IsRunning => _running is not null;
    public bool RunsHere => _running is not null && _running == Current;
    public bool CanSend => _link is ChatLink.Ready && Draft.Trim().Length > 0 && (!IsRunning || Current is not { Waiting.Count: >= MostWaiting });
    /// <summary>While an answer comes in, the button is there only to add the next question.</summary>
    public bool ShowsSend => !IsRunning || Draft.Trim().Length > 0;
    public string SendTip => IsRunning ? "Ask this next (Enter)" : "Send (Enter)";
    public string Placeholder => IsRunning ? "Write the next question. It goes out after this answer" : "Ask a question or describe a problem";
    public bool CanResend => !IsRunning && _link is ChatLink.Ready;
    public bool NeedsSignIn => _link is ChatLink.SignIn;
    public bool IsSigningIn => _link is ChatLink.SigningIn;
    public bool HasFailed => _link is ChatLink.Failed;
    public bool IsReady => _link is ChatLink.Ready;
    /// <summary>The provider list takes the place of the start page: at the first start, or when someone wants another provider.</summary>
    public bool IsPicking => IsStart && (_picking || _link is ChatLink.Choose);
    public bool IsAsking => !IsPicking;
    /// <summary>Signing in, the check or a problem needs the person, on the start page and in an open chat alike.</summary>
    public bool ShowsCard => !IsPicking && _link is ChatLink.SignIn or ChatLink.SigningIn or ChatLink.Checking or ChatLink.Failed;
    public bool ShowsStart => IsStart && !IsPicking;
    public bool CanGoBack => _picking && Choice is not null;
    public bool IsChecking => _link is ChatLink.Checking;
    public bool HasModels => Models.Count > 0;
    /// <summary>Empty when the model doesn't say that it can think for longer or shorter.</summary>
    public IReadOnlyList<EffortRow> Efforts { get; private set; } = [];
    public bool HasEfforts => Efforts.Count > 0;
    public string Effort => EffortToSend() is { } effort ? ChatWords.Effort(effort) : "";
    public bool HasEffort => Effort.Length > 0;
    public string Provider => Choice?.Name ?? "";
    /// <summary>Says when the provider doesn't get a part of the open chat, because another one was asked.</summary>
    public string Unseen => Choice is { } choice && Current is { } chat && chat.Turns.Any(turn => !choice.MaySee(turn.Source)) ? choice.Name + " doesn't get the messages you sent to another provider or account." : "";
    public bool HasUnseen => Unseen.Length > 0;
    public string SignInText => Choice?.Provider is ChatProvider.Copilot
        ? "Chat uses your own GitHub account and its Copilot plan. You get a short code to type on GitHub's page."
        : "Chat uses your own ChatGPT account. Your browser opens and you sign in there.";
    public string SignInButton => Choice?.Provider is ChatProvider.Copilot ? "Sign in with GitHub" : "Sign in with ChatGPT";
    public string CheckText => Choice is { IsLocal: true } ? "It gets one short question. The first answer can take a minute while the model loads." : "It gets one short question. This happens once.";
    /// <summary>The code to type on the sign-in page, when the provider uses one.</summary>
    public string Code { get; private set; } = "";
    public bool HasCode => Code.Length > 0;
    /// <summary>The provider turned this account down, so another account may help.</summary>
    public bool CanSignInAgain => HasFailed && _denied && Choice is { IsLocal: false };
    public string FailedTitle => Choice is null ? "Chat didn't start" : Provider + " can't be used right now";
    public bool AsksForInput => _prompt is not null;
    public string Prompt { get; private set; } = "";
    public string Problem => _problem;
    public bool HasProblem => _problem.Length > 0;
    public string Model => Selected() is { } model ? NameOf(model) : Choice?.Model ?? (IsReady ? _runtime.SessionPolicy?.RuntimeIdentity?.Model : null) ?? "";

    private ModelInfoDto? Selected() => (Choice?.Model ?? _runtime.SessionPolicy?.RuntimeIdentity?.Model) is { } id ? _models.FirstOrDefault(model => model.Model == id) : null;

    private static string NameOf(ModelInfoDto model) => string.IsNullOrWhiteSpace(model.DisplayName) ? model.Model : model.DisplayName;

    /// <summary>False only when the server lists what the model can do and tools aren't on that list.</summary>
    private static bool TakesTools(ModelInfoDto? model) => model is not { Capabilities.Length: > 0 } || model.Capabilities.Any(name => name.Contains("tool", StringComparison.OrdinalIgnoreCase));

    private static bool CanChat(ModelInfoDto model) => model.ModelType is not { } type || !type.StartsWith("embedding", StringComparison.OrdinalIgnoreCase);

    private IReadOnlyList<ToolPackInfoDto> Packs => _runtime.SessionPolicy?.Packs ?? [];

    /// <summary>What was picked, as long as this model takes it.</summary>
    private string? EffortToSend() => Choice?.Effort is { } effort && Selected()?.SupportedReasoningEfforts.Any(known => known.ReasoningEffort == effort) == true ? effort : null;

    private EffortRow[] ReadEfforts() {
        if (Selected() is not { SupportedReasoningEfforts: { Length: > 0 } known } model) return [];
        var picked = EffortToSend();
        EffortRow Row(string name, string note, string? effort) => new(name, note, picked == effort, new Command(() => PickEffort(effort)));
        return [Row("Automatic", string.IsNullOrWhiteSpace(model.DefaultReasoningEffort) ? "The model decides" : ChatWords.Effort(model.DefaultReasoningEffort), null), .. known.Select(effort => Row(ChatWords.Effort(effort.ReasoningEffort), "", effort.ReasoningEffort))];
    }

    private void PickEffort(string? effort) {
        if (Choice is null || IsRunning) return;
        Keep(Choice with { Effort = effort });
        Refresh();
    }

    /// <summary>The line in the question box: what chat can use, or why it can't start yet.</summary>
    public string Line => _link switch {
        ChatLink.Ready when IsRunning && !RunsHere => "Answering in “" + _running!.Title + "”",
        ChatLink.Ready when !TakesTools(Selected()) => "This model can't use tools, so it can only talk",
        ChatLink.Ready => Packs.Count(Usable) switch { 0 => "No tool packs", 1 => "1 tool pack ready", var count => count + " tool packs ready" },
        ChatLink.SignIn => "Not signed in",
        ChatLink.SigningIn => "Waiting for the browser",
        ChatLink.Checking => "Checking " + Provider,
        ChatLink.Failed => Provider.Length > 0 ? Provider + " isn't available" : "Chat isn't running",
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
        Models = _models.Select(model => new ModelRow(NameOf(model), TakesTools(model) ? "" : "Can't use tools", model == Selected(), new Command(() => PickModel(model)))).ToArray();
        Efforts = ReadEfforts();
        CheckActions();
        Arrange();
        Setup.Fill();
        Notify();
    }

    private void PickModel(ModelInfoDto model) {
        if (Choice is null || IsRunning) return;
        Keep(Choice with { Model = model.Model });
        Refresh();
        if (_link is ChatLink.Failed) _ = ConnectAsync();
    }

    private void Keep(ChatChoice choice) { Choice = choice; _keep(choice); }

    private void ShowProviders(bool show) {
        if (IsRunning) return;
        _picking = show;
        if (show) { Current = null; _ = Setup.LookAsync(); }
        Notify();
    }

    /// <summary>Switches to another provider: the service starts again with it, and one short question shows that it works.</summary>
    /// <param name="key">A key for a server that needs one. It goes to the chat service, which keeps it encrypted, and nowhere else.</param>
    public async Task UseAsync(ChatChoice choice, string? key = null) {
        if (IsRunning) return;
        HoldWaiting();
        if (key is not null) choice = choice with { HasKey = true };
        var mine = ++_switch;
        StopTurn();
        _connect?.Cancel();
        // A key that is on its way belongs to the server before this one, so it can't arrive after the switch.
        _keyStop?.Cancel();
        foreach (var busy in new[] { _signingIn, _connecting, _keying }) if (busy is not null) await busy;
        if (mine != _switch) return;
        Keep(choice);
        (_models, _check, _picking, Current) = ([], true, false, null);
        Link(ChatLink.Connecting);
        try {
            await _runtime.RestartAsync(CancellationToken.None);
            if (key is not null && mine == _switch && !await SaveKeyAsync(key) && mine == _switch)
                throw new InvalidOperationException("The chat service didn't confirm the key, so nothing was asked. Type it again, or remove it with Forget the key.");
        } catch (Exception error) when (error is not OutOfMemoryException) { if (mine == _switch) await FailAsync(error); return; }
        if (mine != _switch) return;
        _link = ChatLink.Off;
        await ConnectAsync();
    }

    /// <summary>
    /// Saves or removes the key of the server in use. False means the service didn't confirm it. The key may be there all the same,
    /// so the server stays marked as having one and the person can still remove it.
    /// </summary>
    private async Task<bool> SaveKeyAsync(string? key) {
        using var limit = _keyStop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var saving = Save();
        _keying = saving;
        return await saving;

        async Task<bool> Save() {
            try { await _runtime.SaveKeyAsync(key, limit.Token); return true; }
            catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Key not changed: " + error.Message); return false; }
            finally { _keyStop = null; }
        }
    }

    /// <summary>Removes the key of the server that is in use, and goes on without one.</summary>
    public async Task ForgetKeyAsync() {
        if (IsRunning || Choice is not { HasKey: true } choice || _keying is { IsCompleted: false }) return;
        var mine = _switch;
        var removed = await SaveKeyAsync(null);
        // Another provider was picked meanwhile, and that one stays.
        if (mine != _switch) return;
        if (removed) await UseAsync(choice with { HasKey = false }); else Setup.Say("The key couldn't be removed. Try again.");
    }

    /// <summary>Reads the stored chats once, at start.</summary>
    public async Task LoadAsync() {
        foreach (var chat in await _store.LoadAsync()) if (Chats.All(known => known.Id != chat.Id)) Chats.Add(Conversation.From(chat));
        Arrange();
        Notify();
    }

    public void AccountsRead() => Notify(nameof(AskAgainNote));

    public void OpenLink(string url) => _openLink(url);

    public void Open(Conversation? chat) {
        if (chat is not null && chat != Current) chat.ShowLatest();
        (Current, _picking, _notice) = (chat, false, "");
        Notify();
    }

    /// <summary>Starts the service, looks whether someone is signed in, and asks for packs and models. Safe to call again.</summary>
    public Task ConnectAsync() {
        if (_link is ChatLink.Ready or ChatLink.SigningIn || _connecting is { IsCompleted: false }) return _connecting ?? Task.CompletedTask;
        if (Choice is null) {
            if (_link is not ChatLink.Choose) { Link(ChatLink.Choose); _ = Setup.LookAsync(); }
            return Task.CompletedTask;
        }
        return _connecting = Go();

        async Task Go() {
            Link(ChatLink.Connecting);
            using var limit = _connect = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try {
                var login = await _runtime.EnsureLoginAsync(_ => Task.CompletedTask, limit.Token);
                await _runtime.EnsureRequestMetadataAsync(limit.Token);
                if (!login.IsAuthenticated) { Link(ChatLink.SignIn); return; }
                // From here on chat stays with this account, also when another one signs in on this PC.
                if (Choice is { Provider: ChatProvider.ChatGpt, Account: null } && !string.IsNullOrWhiteSpace(login.AccountId)) Keep(Choice with { Account = login.AccountId });
                await ReadModelsAsync(limit.Token);
                if (_check) {
                    limit.CancelAfter(TimeSpan.FromMinutes(5));
                    Link(ChatLink.Checking);
                    await CheckAsync(limit.Token);
                    _check = false;
                }
                Link(ChatLink.Ready);
                _ = Setup.ReadAccountsAsync();
                _ = SendNextAsync();
            } catch (ChatServiceRequestException error) when (error.Code == "not_authenticated") { Link(ChatLink.SignIn); }
            catch (Exception error) when (error is not OutOfMemoryException) { await FailAsync(error); }
            finally { _connect = null; }
        }
    }

    /// <summary>Reads the models and settles on one. ChatGPT works without the list, because the service knows its default.</summary>
    private async Task ReadModelsAsync(CancellationToken stop) {
        var local = Choice!.IsLocal;
        try { _models = (await _runtime.ListModelsAsync(stop)).Where(CanChat).ToArray(); }
        catch (Exception error) when (Choice.Provider is ChatProvider.ChatGpt && error is not (OperationCanceledException or ChatServiceRequestException { Code: "not_authenticated" })) {
            DeskLog.Write("Models not listed: " + error.Message);
            return;
        }
        if (Choice.Model is { } kept && _models.Any(known => known.Model == kept)) return;
        if (Choice.Provider is ChatProvider.ChatGpt) { if (Choice.Model is not null && _models.Count > 0) Keep(Choice with { Model = null }); return; }
        var model = (local ? _models.FirstOrDefault(known => string.Equals(known.RuntimeState, "loaded", StringComparison.OrdinalIgnoreCase)) : _models.FirstOrDefault(known => known.Model == OpenAIModelCatalog.DefaultModel))
            ?? _models.FirstOrDefault(known => known.IsDefault == true) ?? _models.FirstOrDefault()
            ?? throw new InvalidOperationException(local ? Provider + " is running, but it has no model for chat. Add one there, then try again." : Provider + " doesn't offer this account any model.");
        Keep(Choice with { Model = model.Model });
    }

    /// <summary>Asks one short question without any tools, so a problem shows up now and not at the first real question.</summary>
    private async Task CheckAsync(CancellationToken stop) {
        var request = new ChatRequest {
            RequestId = "desktop-check-" + Guid.NewGuid().ToString("N"), NewThread = true, Text = "Reply with the word ready.",
            Options = new() { Model = Choice!.Model, DisabledPackIds = Packs.Select(pack => pack.Id).ToArray(), DisabledTools = ToolNames(), PlanExecuteReviewLoop = false, MaxReviewPasses = 0 }
        };
        ChatTurnRunResult result;
        try { result = await _runtime.RunTurnAsync(request, null, stop); }
        catch (OperationCanceledException) { _ = CancelAsync(request.RequestId); throw; }
        if (string.IsNullOrWhiteSpace(result.Response.Text)) throw new InvalidOperationException(Model + " didn't answer. Try another model or provider.");
    }

    private string[] ToolNames() => _runtime.ToolDefinitions?.Select(tool => tool.Name).ToArray() ?? [];

    private async Task FailAsync(Exception error) {
        DeskLog.Write("Chat not started: " + error);
        _denied = error is ChatServiceRequestException { Code: "access_denied" };
        Link(ChatLink.Failed, await ExplainAsync(error, error is OperationCanceledException ? Provider + " took too long to answer." : error.Message));
    }

    /// <summary>Says what a person can do about a problem, when the cause can be told.</summary>
    private async Task<string> ExplainAsync(Exception error, string otherwise) {
        if (error is ChatServiceRequestException { Code: "access_denied" })
            return Choice?.Provider switch {
                ChatProvider.Copilot => "GitHub doesn't let this account use Copilot here. Check that it has a Copilot plan and that your organization allows it.",
                ChatProvider.Local => Choice.HasKey ? Provider + " turned the key down. Choose Change provider and type it again under Another server." : Provider + " asks for a key. Choose Change provider, then type its address and key under Another server.",
                _ => "ChatGPT turned this account down."
            };
        return Choice is { IsLocal: true, Server: { } server } && !await _around.Answers(server) ? Provider + " isn't running. Start its server, then try again." : otherwise;
    }

    private void Link(ChatLink link, string problem = "") { _link = link; _problem = problem; Refresh(); }

    /// <summary>The service went away. The next question starts it again.</summary>
    public void Lost() => _ui(() => { if (_link is ChatLink.Ready && !IsRunning) { _link = ChatLink.Off; _ = ConnectAsync(); } });

    private async Task SignInAsync() {
        if (_link is ChatLink.SigningIn || IsRunning) return;
        Link(ChatLink.SigningIn);
        Code = "";
        // Someone else may sign in now.
        HoldWaiting();
        var (before, mine) = (Choice, _switch);
        using var limit = _stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try {
            // The service stays with one account, so it has to let go of that one before another can sign in.
            if (before?.Account is not null) { Keep(before with { Account = null }); await _runtime.RestartAsync(limit.Token); }
            var result = await _runtime.StartLoginAsync(new() {
                OpenUrl = url => { _ui(() => _openLink(url.AbsoluteUri)); return Task.CompletedTask; },
                ShowCode = (code, page) => { _ui(() => { Code = code; _codePage = page; Notify(); }); return Task.CompletedTask; },
                PromptForInput = prompt => AskForInput(prompt, limit.Token)
            }, limit.Token);
            if (result.IsAuthenticated) { Link(ChatLink.Off); await ConnectAsync(); _ = Setup.LookAsync(); }
            else await Back(result.IsCanceled ? "" : result.Error ?? "Signing in didn't work.");
        } catch (OperationCanceledException) { await Back(""); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Sign-in failed: " + error.Message); await Back(error.Message); }
        finally { _stop = null; _prompt = null; Code = ""; Notify(); }

        async Task Back(string problem) {
            if (before?.Account is null) { Link(ChatLink.SignIn, problem); return; }
            // Another provider was picked meanwhile, and it takes over from here.
            if (mine != _switch) return;
            Keep(before);
            try { await _runtime.RestartAsync(CancellationToken.None); }
            catch (Exception error) when (error is not OutOfMemoryException) { await FailAsync(error); return; }
            Link(ChatLink.Off);
            await ConnectAsync();
            if (problem.Length > 0) Say(problem);
        }
    }

    /// <summary>Signs in with one more ChatGPT account. Canceling goes back to the one that was in use.</summary>
    public Task AddAccountAsync() { if (!IsRunning) Open(null); return _signingIn = SignInAsync(); }

    private Task<string?> AskForInput(ChatLoginPrompt prompt, CancellationToken stop) {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui(() => { _prompt = answer; Prompt = prompt.PromptText; Input = ""; Notify(); });
        // Signing in that is stopped or takes too long doesn't wait for an answer any more.
        stop.Register(() => answer.TrySetResult(null));
        return answer.Task;
    }

    /// <summary>Stops the answer that is coming in, or signing in.</summary>
    private void StopTurn() {
        _prompt?.TrySetResult(null);
        if (_running?.Turns.LastOrDefault() is { IsWorking: true } turn) turn.IsStopping = true;
        _stop?.Cancel();
    }
}
