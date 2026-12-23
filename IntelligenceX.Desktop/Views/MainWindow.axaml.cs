using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>One entry in the sidebar. The view is made when the page is first opened.</summary>
internal sealed class Page(PageInfo info, Geometry icon, Func<Control> create) : INotifyPropertyChanged {
    private Control? _view;
    private string _count = "";

    public event PropertyChangedEventHandler? PropertyChanged;
    public PageInfo Info => info;
    public string Name => info.Name;
    public Geometry Icon => icon;
    public Control View => _view ??= create();
    public string Count {
        get => _count;
        set { if (_count == value) return; _count = value; PropertyChanged?.Invoke(this, new(nameof(Count))); }
    }
}

/// <summary>The app window: a sidebar of pages and the page itself.</summary>
internal sealed partial class MainWindow : Window {
    private readonly DeskViewModel _desk;
    private Page[] _pages = [];

    public MainWindow() : this(new DeskViewModel(new(), (_, _) => Task.FromResult(false), _ => { }), []) { }

    public MainWindow(DeskViewModel desk, IEnumerable<UseCase> uses) {
        InitializeComponent();
        DataContext = _desk = desk;
        desk.PropertyChanged += Count;
        Closed += (_, _) => desk.PropertyChanged -= Count;
        Pages.SelectionChanged += (_, _) => Pick();
        Chats.SelectionChanged += (_, _) => {
            if (_following || Chats.SelectedItem is not Conversation chat) return;
            Body.Content = _pages[0].View;
            desk.Chat?.Open(chat);
        };
        if (desk.Chat is { } chats) {
            chats.PropertyChanged += Follow;
            chats.Setup.Picked += ShowChat;
            Closed += (_, _) => { chats.PropertyChanged -= Follow; chats.Setup.Picked -= ShowChat; };
        }
        Show(uses);
    }

    /// <summary>The chat page is one page for every chat: "New chat" clears it, and a chat in the list fills it.</summary>
    private void Pick() {
        if (_following || Pages.SelectedItem is not Page page) return;
        if (page == _pages[0]) _desk.Chat?.Open(null);
        Body.Content = page.View;
        Follow(null, new(null));
    }

    /// <summary>A provider was picked in Settings: the chat page shows signing in and the check.</summary>
    private void ShowChat() => Pages.SelectedItem = _pages[0];

    private bool _following;
    private Conversation? _open;

    /// <summary>Keeps one entry highlighted: the open chat, or the page.</summary>
    private void Follow(object? sender, PropertyChangedEventArgs change) {
        if (_following || !string.IsNullOrEmpty(change.PropertyName) || _pages.Length == 0) return;
        _following = true;
        try {
            var open = _desk.Chat?.Current;
            // Another chat was opened or started. News about the one that was open leaves the page on screen alone.
            if (open is not null && sender is not null && open != _open) Body.Content = _pages[0].View;
            _open = open;
            var chatting = Body.Content == _pages[0].View;
            Chats.SelectedItem = chatting ? open : null;
            if (chatting) Pages.SelectedItem = open is null ? _pages[0] : null;
        } finally { _following = false; }
    }

    /// <summary>Opens the page that lists what waits for the person.</summary>
    public void OpenNeeds() { if (_pages.FirstOrDefault(page => page.Info.CountsNeeds) is { } page) Pages.SelectedItem = page; }

    public void OpenSettings() => Pages.SelectedItem = _pages[^1];

    /// <summary>Rebuilds the sidebar for the uses that are on. It opens on chat.</summary>
    public void Show(IEnumerable<UseCase> uses) {
        _pages = UseCase.Sidebar(uses).Select(info => new Page(info, Drawing(info.Icon), info.Create ?? (() => Planned(info.Name)))).ToArray();
        Count(null, new(null));
        _following = true;
        Pages.ItemsSource = _pages;
        Pages.SelectedIndex = 0;
        _following = false;
        Body.Content = _pages[0].View;
        // A chat that is open stays open.
        Follow(null, new(null));
    }

    private void Count(object? sender, PropertyChangedEventArgs change) {
        foreach (var page in _pages) if (page.Info.CountsNeeds) page.Count = _desk.HasNeeds ? _desk.NeedCount : "";
    }

    private static Geometry Drawing(string key) => (Geometry)Application.Current!.FindResource(key)!;

    /// <summary>A page that is designed but not built. It says so instead of looking broken.</summary>
    private static StackPanel Planned(string name) => new() {
        Margin = new(40, 4, 40, 32), Spacing = 4,
        Children = {
            new TextBlock { Text = name, Classes = { "headline" } },
            new TextBlock { Text = "This page isn't built yet.", Classes = { "secondary" }, FontSize = 15 }
        }
    };
}
