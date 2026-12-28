using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopForgeX;
using DesktopForgeX.Controls;
using DesktopForgeX.Shell;
using IntelligenceX.Desktop.Chat;
// A window has an Icon of its own.
using Glyph = DesktopForgeX.Icon;

namespace IntelligenceX.Desktop.Views;

/// <summary>Room for what stands under the pages in the sidebar. It takes what they leave, and its own list scrolls.</summary>
internal sealed class RailRest : Decorator {
    /// <summary>How many pages stand above it.</summary>
    public int Pages { get; set { field = value; InvalidateMeasure(); } }

    protected override Size MeasureOverride(Size availableSize) {
        var item = this.TryFindResource("Dfx.NavItemHeight", out var height) && height is double known ? known : 36;
        // Every page has a gap of 2 under it.
        var room = Math.Max(0, availableSize.Height - Pages * (item + 2) - 8);
        var wanted = base.MeasureOverride(availableSize.WithHeight(room));
        return double.IsFinite(room) ? wanted.WithHeight(room) : wanted;
    }
}

/// <summary>The chat page with the chat that is open in it, so going back returns to that chat and not only to the page.</summary>
internal sealed class ChatPlace : Decorator, IKeepsPlace, IHasCommands {
    private sealed record Shown(Conversation? Chat);
    private readonly ChatDesk _desk;

    public ChatPlace(ChatDesk desk, Control view) { _desk = desk; Child = view; }

    public IEnumerable<AppCommand?> Commands => (Child as IHasCommands)?.Commands ?? [];

    public object? Place {
        get => new Shown(_desk.Current);
        // A chat that was deleted since then leaves the start page.
        set { if (value is Shown shown) _desk.Open(shown.Chat is { } chat && _desk.Chats.Contains(chat) ? chat : null); }
    }
}

/// <summary>The app window: the pages, the chats under them, the command palette and notices.</summary>
internal sealed partial class MainWindow : Window {
    private readonly DeskViewModel _desk;
    private readonly Func<IEnumerable<AppCommand?>> _commands;
    private readonly Dictionary<PageInfo, ShellItem> _pages = [];
    private Conversation? _open;

    public MainWindow() : this(new DeskViewModel(new(), (_, _) => Task.FromResult(false), _ => { }), []) { }

    /// <param name="desk">What the pages show.</param>
    /// <param name="uses">The uses that are on.</param>
    /// <param name="commands">What the app can do besides what the window can.</param>
    public MainWindow(DeskViewModel desk, IEnumerable<UseCase> uses, Func<IEnumerable<AppCommand?>>? commands = null) {
        InitializeComponent();
        DataContext = _desk = desk;
        _commands = commands ?? (() => []);
        Steps.Shell = Frame;
        Frame.Palette = new CommandPalette { Find = FindChats };
        Frame.Commands = Commands;
        FindKeys.Text = new AppCommand("", () => { }) { Keys = AppCommand.With(Key.K) }.KeysText;
        Find.Click += (_, _) => Frame.Palette.Open();
        New.Click += (_, _) => Open(null);
        ToolTip.SetTip(New, new AppCommand("", () => { }) { Keys = AppCommand.With(Key.N) }.KeysText);
        // The buttons that close and resize the window are drawn over the end of the bar. A Mac has them on the left.
        if (!OperatingSystem.IsMacOS()) Top.Margin = new(0, 0, 124, 0);

        desk.PropertyChanged += Count;
        Closed += (_, _) => desk.PropertyChanged -= Count;
        Chats.OpenRequested += Open;
        Frame.PropertyChanged += (_, change) => { if (change.Property == AppShell.SelectedKeyProperty) Highlight(); };
        if (desk.Chat is { } chats) {
            // A window that opens again finds the chat that was open; only another one brings its page up.
            _open = chats.Current;
            chats.PropertyChanged += Follow;
            chats.Setup.Picked += ShowChat;
            Closed += (_, _) => { chats.PropertyChanged -= Follow; chats.Setup.Picked -= ShowChat; };
        }
        Show(uses);
    }

    /// <summary>Says that something happened, in the corner of the window.</summary>
    public NoticeStack Notices => Frame.Notices;

    /// <summary>The commands the palette was used for last.</summary>
    public IReadOnlyList<string> Recent { get => Frame.Palette!.Recent; set => Frame.Palette!.Recent = value; }

    internal AppShell Shell => Frame;

    /// <summary>Opens the page that lists what waits for the person.</summary>
    public void OpenNeeds() { if (_pages.Keys.FirstOrDefault(page => page.CountsNeeds) is { } page) Frame.SelectedKey = page.Name; }

    public void OpenSettings() => OpenPage(UseCase.SettingsPage);

    /// <summary>Opens a page by its name. One that belongs to a use that is off stays closed.</summary>
    public void OpenPage(string name) { if (Frame.Items.Any(item => item.Key == name)) Frame.SelectedKey = name; }

    /// <summary>Whether somebody has this page in front of them.</summary>
    public bool IsShowing(string page) => IsActive && Frame.SelectedKey == page;

    /// <summary>Opens a chat, or the start page for a new one.</summary>
    public void Open(Conversation? chat) {
        if (_desk.Chat is { } chats) {
            // From one chat to another the page stays the same, so the shell doesn't see that something was left.
            if (chats.Current != chat && Frame.SelectedKey == UseCase.ChatPage) Frame.RememberPlace();
            chats.Open(chat);
        }
        ShowChat();
        // On the start page nothing else would change, and the button took the focus.
        Dispatcher.UIThread.Post(() => this.GetVisualDescendants().OfType<ChatView>().FirstOrDefault()?.Question.Focus(), DispatcherPriority.Loaded);
    }

    private void ShowChat() => Frame.SelectedKey = UseCase.ChatPage;

    /// <summary>Fills the sidebar for the uses that are on. A page that stays is kept as it is.</summary>
    public void Show(IEnumerable<UseCase> uses) {
        var pages = UseCase.Sidebar(uses);
        foreach (var gone in _pages.Keys.Where(known => pages.All(page => page.Name != known.Name)).ToArray()) _pages.Remove(gone);
        foreach (var page in pages) if (_pages.Keys.All(known => known.Name != page.Name)) _pages[page] = Item(page);
        Rest.Pages = pages.Count;
        Frame.Items = [.. pages.Select(page => _pages.First(known => known.Key.Name == page.Name).Value)];
        if (Frame.Items.All(item => item.Key != Frame.SelectedKey)) ShowChat();
        Count(null, new(null));
        Highlight();
    }

    private ShellItem Item(PageInfo page) => new(page.Name, page.Name, Glyph.Named(page.Icon), () => {
        var view = page.Create();
        // Settings scroll under the bar; the other pages start with their own title.
        if (page.Name != UseCase.SettingsPage) view.Margin = new(0, 20, 0, 0);
        return page.Name == UseCase.ChatPage && _desk.Chat is { } chats ? new ChatPlace(chats, view) : view;
    });

    private void Count(object? sender, PropertyChangedEventArgs change) {
        foreach (var page in _pages.Keys) if (page.CountsNeeds) Frame.SetBadge(page.Name, _desk.HasNeeds ? _desk.NeedCount : null);
    }

    private void Follow(object? sender, PropertyChangedEventArgs change) {
        if (!string.IsNullOrEmpty(change.PropertyName)) return;
        var open = _desk.Chat?.Current;
        // Another chat was opened or started. News about the one that was open leaves the page on screen alone.
        var other = open is not null && open != _open;
        _open = open;
        if (other) ShowChat();
        Highlight();
    }

    /// <summary>Until a provider is picked the chat page asks for one, and there is no new chat to go to from there.</summary>
    private bool CanStartChat => Frame.SelectedKey != UseCase.ChatPage || _desk.Chat is { Choice: not null };

    /// <summary>Marks the open chat in the list, while the chat page shows it.</summary>
    private void Highlight() {
        New.IsEnabled = CanStartChat;
        Chats.IsActive = Frame.SelectedKey == UseCase.ChatPage;
    }

    private IEnumerable<AppCommand?> Commands() => [
        new AppCommand("New chat", () => Open(null)) { Icon = Glyph.Named("plus"), Keys = AppCommand.With(Key.N), When = () => CanStartChat },
        new AppCommand("Find a chat", FindChat) { Icon = Glyph.Named("search"), Keys = AppCommand.With(Key.F), When = () => _desk.Chat is { HasChats: true } && !Frame.Palette!.IsOpen },
        new AppCommand("Open settings", OpenSettings) { Icon = Glyph.Named("settings"), Keys = AppCommand.With(Key.OemComma), Keywords = "preferences options" },
        .. _commands(),
        new AppCommand("Close the window", Close) { Icon = Glyph.Named("x"), Keys = AppCommand.With(Key.W) },
    ];

    /// <summary>The list has its own search, which also looks inside the chats. The narrow sidebar has no list, so the palette helps there.</summary>
    private void FindChat() { if (Chats.IsEffectivelyVisible) Chats.FocusSearch(); else Frame.Palette!.Open(); }

    private IEnumerable<AppCommand> FindChats(string text) => _desk.Chat is not { } chats ? []
        : chats.Chats.Where(chat => chat.Title.Contains(text, StringComparison.CurrentCultureIgnoreCase)).Take(20)
            .Select(chat => new AppCommand(chat.Title, () => Open(chat)) { Icon = Glyph.Named("message"), Kind = "Chat" });
}
