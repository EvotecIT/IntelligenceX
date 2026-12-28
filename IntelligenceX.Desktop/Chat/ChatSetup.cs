using System.Windows.Input;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Views;

namespace IntelligenceX.Desktop.Chat;

/// <summary>One thing to pick: an account, or a model server on this PC.</summary>
internal sealed record ProviderRow(string Name, string Text, string State, bool IsGood, bool IsCurrent, string Button, ICommand Use) {
    public bool CanUse { get; init; } = true;
    /// <summary>Where to get it, for a server that isn't running.</summary>
    public ICommand? Get { get; init; }
    public bool CanGet => Get is not null;
}

/// <summary>An account that signed in on this PC before.</summary>
internal sealed record ChatAccount(string? Id, string Email = "", string Plan = "");

/// <summary>What the provider list needs to know about this PC.</summary>
internal sealed record ChatSurroundings(Func<string, Task<bool>> Answers, Func<ChatProvider, Task<IReadOnlyList<ChatAccount>>> SignIns, Func<string, bool>? HasKey = null) {
    /// <summary>Knows nothing, for tests and pictures.</summary>
    public static readonly ChatSurroundings None = new(_ => Task.FromResult(false), _ => Task.FromResult<IReadOnlyList<ChatAccount>>([]));

    /// <summary>Keys are kept with Windows data protection, so elsewhere there is no place for one.</summary>
    public static bool TakesKeys => OperatingSystem.IsWindows();
}

/// <summary>The list of providers, shown at the first start and in Settings.</summary>
internal sealed class ChatSetup : Bindable {
    private readonly ChatDesk _chat;
    private readonly ChatSurroundings _around;
    private readonly Action<string> _openLink;
    private readonly HashSet<string> _running = [];
    private readonly Dictionary<ChatProvider, IReadOnlyList<ChatAccount>> _signedIn = [];
    private string _address = "", _key = "", _problem = "";
    private bool _looking;

    public ChatSetup(ChatDesk chat, ChatSurroundings around, Action<string> openLink) {
        (_chat, _around, _openLink) = (chat, around, openLink);
        Look = new Command(() => _ = LookAsync());
        UseAddress = new Command(() => {
            var (address, problem) = ChatChoice.ReadAddress(Address);
            _problem = problem;
            if (address is null) { Notify(); return; }
            var key = Key.Trim();
            Key = "";
            Pick(Server(address), key.Length > 0 ? key : null);
        });
        Add = new Command(() => { Picked?.Invoke(); _ = _chat.AddAccountAsync(); });
        ForgetKey = new Command(() => _ = _chat.ForgetKeyAsync());
        Fill();
    }

    /// <summary>Something was picked. The chat page shows what happens next.</summary>
    public event Action? Picked;

    public IReadOnlyList<ProviderRow> Accounts { get; private set; } = [];
    public IReadOnlyList<ProviderRow> Servers { get; private set; } = [];
    public ICommand Look { get; }
    public ICommand UseAddress { get; }
    public ICommand ForgetKey { get; }
    /// <summary>Signs in with one more ChatGPT account.</summary>
    public ICommand Add { get; }
    public bool CanAdd => _chat.Choice?.Provider is ChatProvider.ChatGpt && _signedIn.GetValueOrDefault(ChatProvider.ChatGpt) is { Count: > 0 };
    /// <summary>What was typed as a key. It is cleared as soon as it is used, and never written down here.</summary>
    public string Key { get => _key; set { _key = value ?? ""; Notify(nameof(Key)); } }
    public bool TakesKeys => ChatSurroundings.TakesKeys;
    public string KeyHint => HasKey ? "A key is saved. Type another one to replace it" : "Key, if the server asks for one";
    /// <summary>The address in the box is the server in use, and a key is saved for it.</summary>
    public bool HasKey => _chat.Choice is { IsLocal: true, HasKey: true } choice && ChatChoice.ReadAddress(Address).Address is { } address && choice.SameServer(address);
    public string Address { get => _address; set { _address = value ?? ""; Notify(nameof(Address)); Notify(nameof(HasKey)); Notify(nameof(KeyHint)); } }
    public string Problem => _problem;
    public bool HasProblem => _problem.Length > 0;
    public bool IsLooking => _looking;
    /// <summary>An answer that is coming in has to finish before the provider can change.</summary>
    public bool IsFree => !_chat.IsRunning;

    /// <summary>Checks which servers answer and which accounts were used on this PC before.</summary>
    public async Task LookAsync() {
        if (_looking) return;
        _looking = true;
        Fill();
        var servers = LocalModelServers.All.Select(async server => (server.BaseUrl, Answers: await _around.Answers(server.BaseUrl))).ToArray();
        var accounts = new[] { ChatProvider.ChatGpt, ChatProvider.Copilot }.Select(async provider => (Provider: provider, Saved: await _around.SignIns(provider))).ToArray();
        var (found, signedIn) = (await Task.WhenAll(servers), await Task.WhenAll(accounts));
        _running.Clear();
        _signedIn.Clear();
        foreach (var (address, answers) in found) if (answers) _running.Add(address);
        foreach (var (provider, saved) in signedIn) _signedIn[provider] = saved;
        _looking = false;
        Fill();
    }

    /// <summary>The ChatGPT account in use, as a person knows it. Empty for other providers.</summary>
    public string AccountInUse => _chat.Choice is { Provider: ChatProvider.ChatGpt, Account: { } id }
        ? _signedIn.GetValueOrDefault(ChatProvider.ChatGpt)?.FirstOrDefault(account => account.Id == id) is { Email.Length: > 0 } known ? known.Email : "account " + id : "";

    /// <summary>Reads only the ChatGPT accounts, so chat can name the one in use without looking for servers.</summary>
    public async Task ReadAccountsAsync() {
        if (_looking || _chat.Choice?.Provider is not ChatProvider.ChatGpt) return;
        _signedIn[ChatProvider.ChatGpt] = await _around.SignIns(ChatProvider.ChatGpt);
        Fill();
        _chat.AccountsRead();
    }

    /// <summary>Brings the rows in line with the choice that is in use.</summary>
    public void Fill() {
        Accounts = [
            .. ChatGpt("Uses your ChatGPT account and its limits. You sign in with your browser."),
            Account(ChatProvider.Copilot, "Uses your GitHub account and its Copilot plan. You type a short code on GitHub's page.")
        ];
        Servers = LocalModelServers.All.Select(server => {
            var (running, current) = (_running.Contains(server.BaseUrl), _chat.Choice is { IsLocal: true } choice && choice.SameServer(server.BaseUrl));
            return new ProviderRow(server.Name, running ? "Its server answers, so you can use it now." : _looking ? "Checking whether its server runs." : "Start its server, then choose Look again.", running ? "Running" : _looking ? "Looking" : "Not running", running, current, "Use " + server.Name, new Command(() => Pick(Server(server.BaseUrl)))) {
                CanUse = running && !current, Get = running || current || _looking ? null : new Command(() => _openLink(server.Site))
            };
        }).ToArray();
        if (_address.Length == 0 && _chat.Choice is { IsLocal: true, Server: { } own } && (_chat.Choice.HasKey || LocalModelServers.All.All(server => !_chat.Choice.SameServer(server.BaseUrl)))) _address = own;
        Notify();
    }

    private ProviderRow Account(ChatProvider provider, string text) {
        var choice = new ChatChoice(provider);
        var saved = _signedIn.GetValueOrDefault(provider) is { Count: > 0 };
        return new(choice.Name, text, saved ? "Sign-in saved on this PC" : _looking ? "Looking" : "Not signed in", saved, _chat.Choice?.Provider == provider, "Use " + choice.Name, new Command(() => Pick(choice))) { CanUse = _chat.Choice?.Provider != provider };
    }

    /// <summary>One row, or one for each account once there is a choice.</summary>
    private IEnumerable<ProviderRow> ChatGpt(string text) {
        var known = _signedIn.GetValueOrDefault(ChatProvider.ChatGpt) ?? [];
        var used = _chat.Choice is { Provider: ChatProvider.ChatGpt } choice ? choice.Account : null;
        // One account is left, but chat still asks for another that is gone, so the one that is left can be picked.
        if (known.Count == 0 || known.Count == 1 && (used is null || used == known[0].Id)) return [Account(ChatProvider.ChatGpt, text)];
        return known.Select(account => {
            var current = used is not null && account.Id == used;
            var plan = account.Plan.Length > 0 ? ChatWords.Effort(account.Plan) + " plan" : "Sign-in saved on this PC";
            return new ProviderRow("ChatGPT", account.Email.Length > 0 ? account.Email : "Account " + account.Id, plan, true, current, "Use this account", new Command(() => Pick(new(ChatProvider.ChatGpt, Account: account.Id)))) { CanUse = !current };
        });
    }

    private ChatChoice Server(string address) => new(ChatProvider.Local, address, HasKey: _around.HasKey?.Invoke(new ChatChoice(ChatProvider.Local, address).Source) == true);

    public void Say(string problem) { _problem = problem; Notify(); }

    private void Pick(ChatChoice choice, string? key = null) {
        _problem = "";
        _ = _chat.UseAsync(choice, key);
        Fill();
        Picked?.Invoke();
    }
}
