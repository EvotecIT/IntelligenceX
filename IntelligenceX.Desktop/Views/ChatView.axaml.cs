using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>Chat: a start page with questions to begin with, and the open conversation.</summary>
internal sealed partial class ChatView : UserControl {
    private ChatDesk? _chat;
    private Conversation? _shown;
    private bool _atEnd = true;

    /// <summary>Opens a link from an answer.</summary>
    public ICommand Links { get; }

    public ChatView() {
        Links = new LinkCommand(url => _chat?.OpenLink(url));
        InitializeComponent();
        Question.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Scroll.ScrollChanged += OnScrolled;
        SendButton.Click += (_, _) => _atEnd = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _chat = (DataContext as DeskViewModel)?.Chat;
        if (_chat is null) return;
        _chat.PropertyChanged += Follow;
        Arrange();
        _ = _chat.ConnectAsync();
        Dispatcher.UIThread.Post(() => Question.Focus(), DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnDetachedFromVisualTree(e);
        if (_chat is not null) _chat.PropertyChanged -= Follow;
    }

    private void Follow(object? sender, PropertyChangedEventArgs change) { if (string.IsNullOrEmpty(change.PropertyName)) Arrange(); }

    /// <summary>On the start page the question box is near the top; in a chat it is at the bottom.</summary>
    private void Arrange() {
        if (_chat is null) return;
        Page.RowDefinitions[1].Height = _chat.IsOpen ? GridLength.Star : new(0);
        Page.RowDefinitions[5].Height = _chat.IsOpen ? new(0) : GridLength.Star;
        // Under the question box on the start page, above it in a chat.
        Grid.SetRow(Cards, _chat.IsOpen ? 2 : 4);
        Cards.Margin = _chat.IsOpen ? new(40, 0, 40, 12) : new(40, 0, 40, 24);
        if (_shown == _chat.Current) return;
        _shown = _chat.Current;
        _atEnd = true;
        Dispatcher.UIThread.Post(() => { Scroll.ScrollToEnd(); Question.Focus(); }, DispatcherPriority.Loaded);
    }

    /// <summary>New text keeps the end in view, unless the person scrolled up to read.</summary>
    private void OnScrolled(object? sender, ScrollChangedEventArgs change) {
        if (change.ExtentDelta.Y != 0) { if (_atEnd) Scroll.ScrollToEnd(); }
        else if (change.OffsetDelta.Y != 0) _atEnd = Scroll.Offset.Y >= Scroll.ScrollBarMaximum.Y - 24;
    }

    private void OnKey(object? sender, KeyEventArgs key) {
        if (key.Key != Key.Enter || key.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        key.Handled = true;
        if (_chat is { CanSend: true }) { _atEnd = true; _chat.Send.Execute(null); }
    }

    private void OnDelete(object? sender, RoutedEventArgs e) { _chat?.Delete.Execute(null); Remove.Flyout?.Hide(); }

    private void OnModel(object? sender, RoutedEventArgs e) { if (sender is Control { DataContext: ModelRow model }) model.Pick.Execute(null); ModelButton.Flyout?.Hide(); }

    private void OnProvider(object? sender, RoutedEventArgs e) { ModelButton.Flyout?.Hide(); _chat?.Change.Execute(null); }

    /// <summary>Puts the code on the clipboard and opens the page that asks for it. The code stays on screen when copying fails.</summary>
    private async void OnCode(object? sender, RoutedEventArgs e) {
        if (_chat is not { HasCode: true } chat) return;
        try { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(chat.Code); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Code not copied: " + error.Message); }
        chat.OpenCodePage.Execute(null);
    }

    private void OnRun(object? sender, RoutedEventArgs e) { if (sender is Control { DataContext: ChatAction action }) _ = _chat?.RunAsync(action); }

    private void OnNotNow(object? sender, RoutedEventArgs e) {
        if (sender is Control { DataContext: ChatAction action } && _chat?.Current?.Turns.FirstOrDefault(turn => turn.Actions.Contains(action)) is { } turn) _chat.Dismiss(turn);
    }
}

internal sealed class LinkCommand(Action<string> open) : ICommand {
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => parameter is string;
    public void Execute(object? parameter) { if (parameter is string url) open(url); }
}
