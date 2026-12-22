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

/// <summary>What the provider list needs to know about this PC.</summary>
internal sealed record ChatSurroundings(Func<string, Task<bool>> Answers, Func<ChatProvider, Task<bool>> HasSignIn) {
    /// <summary>Knows nothing, for tests and pictures.</summary>
    public static readonly ChatSurroundings None = new(_ => Task.FromResult(false), _ => Task.FromResult(false));
}

/// <summary>The list of providers, shown at the first start and in Settings.</summary>
internal sealed class ChatSetup : Bindable {
    private readonly ChatDesk _chat;
    private readonly ChatSurroundings _around;
    private readonly Action<string> _openLink;
    private readonly HashSet<string> _running = [];
    private readonly HashSet<ChatProvider> _signedIn = [];
    private string _address = "", _problem = "";
    private bool _looking;

    public ChatSetup(ChatDesk chat, ChatSurroundings around, Action<string> openLink) {
        (_chat, _around, _openLink) = (chat, around, openLink);
        Look = new Command(() => _ = LookAsync());
        UseAddress = new Command(() => {
            var (address, problem) = ChatChoice.ReadAddress(Address);
            _problem = problem;
            if (address is not null) Pick(new(ChatProvider.Local, address)); else Notify();
        });
        Fill();
    }

    /// <summary>Something was picked. The chat page shows what happens next.</summary>
    public event Action? Picked;

    public IReadOnlyList<ProviderRow> Accounts { get; private set; } = [];
    public IReadOnlyList<ProviderRow> Servers { get; private set; } = [];
    public ICommand Look { get; }
    public ICommand UseAddress { get; }
    public string Address { get => _address; set { _address = value ?? ""; Notify(nameof(Address)); } }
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
        var accounts = new[] { ChatProvider.ChatGpt, ChatProvider.Copilot }.Select(async provider => (Provider: provider, Saved: await _around.HasSignIn(provider))).ToArray();
        var (found, signedIn) = (await Task.WhenAll(servers), await Task.WhenAll(accounts));
        _running.Clear();
        _signedIn.Clear();
        foreach (var (address, answers) in found) if (answers) _running.Add(address);
        foreach (var (provider, saved) in signedIn) if (saved) _signedIn.Add(provider);
        _looking = false;
        Fill();
    }

    /// <summary>Brings the rows in line with the choice that is in use.</summary>
    public void Fill() {
        Accounts = [
            Account(ChatProvider.ChatGpt, "Uses your ChatGPT account and its limits. You sign in with your browser."),
            Account(ChatProvider.Copilot, "Uses your GitHub account and its Copilot plan. You type a short code on GitHub's page.")
        ];
        Servers = LocalModelServers.All.Select(server => {
            var (running, current) = (_running.Contains(server.BaseUrl), _chat.Choice is { IsLocal: true } choice && choice.SameServer(server.BaseUrl));
            return new ProviderRow(server.Name, running ? "Its server answers, so you can use it now." : _looking ? "Checking whether its server runs." : "Start its server, then choose Look again.", running ? "Running" : _looking ? "Looking" : "Not running", running, current, "Use " + server.Name, new Command(() => Pick(new(ChatProvider.Local, server.BaseUrl)))) {
                CanUse = running && !current, Get = running || current || _looking ? null : new Command(() => _openLink(server.Site))
            };
        }).ToArray();
        if (_address.Length == 0 && _chat.Choice is { IsLocal: true, Server: { } own } && LocalModelServers.All.All(server => !_chat.Choice.SameServer(server.BaseUrl))) _address = own;
        Notify();
    }

    private ProviderRow Account(ChatProvider provider, string text) {
        var choice = new ChatChoice(provider);
        var saved = _signedIn.Contains(provider);
        return new(choice.Name, text, saved ? "Sign-in saved on this PC" : _looking ? "Looking" : "Not signed in", saved, _chat.Choice?.Provider == provider, "Use " + choice.Name, new Command(() => Pick(choice))) { CanUse = _chat.Choice?.Provider != provider };
    }

    private void Pick(ChatChoice choice) {
        _problem = "";
        _ = _chat.UseAsync(choice);
        Fill();
        Picked?.Invoke();
    }
}
