using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>The chats in the sidebar: search, and rename, pin, save or delete each one.</summary>
internal sealed partial class ChatListView : UserControl {
    private ChatDesk? _chat;
    private bool _following, _active = true;

    /// <summary>A chat was picked, so its page has to show.</summary>
    public event Action? Opened;

    public ChatListView() {
        InitializeComponent();
        List.SelectionChanged += (_, _) => {
            if (_following || _chat is null || List.SelectedItem is not Conversation chat) return;
            _chat.Open(chat);
            Opened?.Invoke();
        };
        List.ContextRequested += (_, e) => {
            if ((e.Source as StyledElement)?.DataContext is not Conversation chat || _chat is null) return;
            e.Handled = true;
            ChatMenu.Show(List.ContainerFromItem(chat) ?? List, _chat, chat);
        };
        List.KeyDown += (_, key) => {
            if (_chat is null || List.SelectedItem is not Conversation chat || key.Key is not (Key.F2 or Key.Delete)) return;
            key.Handled = true;
            var row = List.ContainerFromItem(chat) ?? List;
            if (key.Key is Key.F2) ChatMenu.Rename(row, _chat, chat); else ChatMenu.Delete(row, _chat, chat);
        };
    }

    /// <summary>Whether the chat page is on screen. The open chat is only highlighted then.</summary>
    public bool IsActive { get => _active; set { _active = value; Follow(null, new(null)); } }

    protected override void OnDataContextChanged(EventArgs e) {
        base.OnDataContextChanged(e);
        if (_chat is not null) _chat.PropertyChanged -= Follow;
        _chat = DataContext as ChatDesk;
        if (_chat is not null) _chat.PropertyChanged += Follow;
        Follow(null, new(null));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnDetachedFromVisualTree(e);
        if (_chat is not null) _chat.PropertyChanged -= Follow;
        _chat = null;
    }

    private void Follow(object? sender, PropertyChangedEventArgs change) {
        if (!string.IsNullOrEmpty(change.PropertyName) && change.PropertyName != nameof(ChatDesk.Search)) return;
        _following = true;
        try { List.SelectedItem = _active && _chat?.Current is { } open && _chat.Found.Contains(open) ? open : null; }
        finally { _following = false; }
    }

    private void OnMore(object? sender, RoutedEventArgs e) {
        if (sender is Control { DataContext: Conversation chat } button && _chat is not null) ChatMenu.Show(button, _chat, chat);
    }
}
