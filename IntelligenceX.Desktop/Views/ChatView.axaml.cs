using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>Chat: a start page with questions to begin with, and the open conversation.</summary>
internal sealed partial class ChatView : UserControl {
    private ChatDesk? _chat;
    private Conversation? _shown;
    private bool _atEnd = true;
    private double? _toEnd;

    /// <summary>Opens a link from an answer.</summary>
    public ICommand Links { get; }

    public ChatView() {
        Links = new LinkCommand(url => _chat?.OpenLink(url));
        InitializeComponent();
        Question.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Scroll.ScrollChanged += OnScrolled;
        SendButton.Click += (_, _) => ToLatest();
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
        (_atEnd, _toEnd) = (true, null);
        Latest.IsVisible = false;
        Dispatcher.UIThread.Post(() => { Scroll.ScrollToEnd(); Question.Focus(); }, DispatcherPriority.Loaded);
    }

    /// <summary>New text keeps the end in view, unless the person scrolled up to read. Near the top, the turns before come in.</summary>
    private void OnScrolled(object? sender, ScrollChangedEventArgs change) {
        if (change.ExtentDelta.Y != 0) {
            if (_atEnd) Scroll.ScrollToEnd();
            // What came in above pushes the text down, so the place someone reads at moves along with it.
            else if (_toEnd is { } distance) Scroll.Offset = Scroll.Offset.WithY(Scroll.Extent.Height - distance);
        } else if (change.OffsetDelta.Y != 0) {
            _atEnd = Scroll.Offset.Y >= Scroll.ScrollBarMaximum.Y - 24;
            if (!_atEnd && _toEnd is null && change.OffsetDelta.Y < 0 && Scroll.Offset.Y < 300) ShowEarlier();
        }
        Latest.IsVisible = !_atEnd && _chat is { IsOpen: true };
    }

    private void ShowEarlier() {
        if (_chat?.Current is not { HasEarlier: true } chat || _toEnd is not null) return;
        _atEnd = false;
        _toEnd = Scroll.Extent.Height - Scroll.Offset.Y;
        // Answers get their full height a moment after they are added.
        DispatcherTimer.RunOnce(() => _toEnd = null, TimeSpan.FromMilliseconds(400));
        chat.ShowEarlier();
    }

    private void OnEarlier(object? sender, RoutedEventArgs e) => ShowEarlier();

    /// <summary>Goes to the end, and lets go of the earlier turns that were brought in.</summary>
    private void ToLatest() {
        (_atEnd, _toEnd) = (true, null);
        _chat?.Current?.ShowLatest();
        Latest.IsVisible = false;
        Dispatcher.UIThread.Post(Scroll.ScrollToEnd, DispatcherPriority.Loaded);
    }

    private void OnLatest(object? sender, RoutedEventArgs e) => ToLatest();

    private void OnKey(object? sender, KeyEventArgs key) {
        if (key.Key != Key.Enter || key.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        key.Handled = true;
        if (_chat is { CanSend: true }) { ToLatest(); _chat.Send.Execute(null); }
    }

    private void OnMore(object? sender, RoutedEventArgs e) { if (sender is Control button && _chat is { Current: { } chat }) ChatMenu.Show(button, _chat, chat); }

    private static ChatTurn? TurnOf(object? sender) => (sender as Control)?.DataContext as ChatTurn;

    private void OnCopyQuestion(object? sender, RoutedEventArgs e) => _ = CopyAsync(sender, TurnOf(sender)?.Question);
    private void OnCopyAnswer(object? sender, RoutedEventArgs e) => _ = CopyAsync(sender, TurnOf(sender)?.Answer);

    /// <summary>The button shows a check mark for a moment, so it is clear that something happened.</summary>
    private async Task CopyAsync(object? sender, string? text) {
        if (text is not { Length: > 0 } || sender is not Button button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Not copied: " + error.Message); return; }
        button.Classes.Add("done");
        ToolTip.SetTip(button, "Copied");
        await Task.Delay(1500);
        button.Classes.Remove("done");
        ToolTip.SetTip(button, "Copy");
    }

    private void OnEdit(object? sender, RoutedEventArgs e) {
        if (TurnOf(sender) is not { } turn || _chat?.Current is not { } chat) return;
        foreach (var other in chat.Turns) if (other.IsEditing) other.Edit(false);
        // The end moves when the box opens, and the question should stay where it is.
        _atEnd = false;
        turn.Edit(true);
        Dispatcher.UIThread.Post(() => {
            if (Turns.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(box => box.DataContext == turn) is not { } box) return;
            box.Focus();
            box.CaretIndex = box.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);
    }

    private void OnEditCancel(object? sender, RoutedEventArgs e) => TurnOf(sender)?.Edit(false);
    private void OnEditSend(object? sender, RoutedEventArgs e) { if (TurnOf(sender) is { } turn) Resend(turn, turn.Rewrite); }
    private void OnRetry(object? sender, RoutedEventArgs e) { if (TurnOf(sender) is { } turn) Resend(turn, turn.Question); }

    // The box takes Enter for a new line before a normal handler sees it.
    private void OnEditLoaded(object? sender, RoutedEventArgs e) {
        if (sender is not TextBox box) return;
        box.RemoveHandler(KeyDownEvent, OnEditKey);
        box.AddHandler(KeyDownEvent, OnEditKey, RoutingStrategies.Tunnel);
    }

    private void OnEditKey(object? sender, KeyEventArgs key) {
        if (TurnOf(sender) is not { } turn) return;
        if (key.Key is Key.Escape) { key.Handled = true; turn.Edit(false); }
        else if (key.Key is Key.Enter && !key.KeyModifiers.HasFlag(KeyModifiers.Shift)) { key.Handled = true; Resend(turn, turn.Rewrite); }
    }

    private void Resend(ChatTurn turn, string question) {
        if (_chat is not { CanResend: true } || question.Trim().Length == 0) return;
        turn.Edit(false);
        ToLatest();
        _ = _chat.ResendAsync(turn, question);
    }

    private void OnWaitingEdit(object? sender, RoutedEventArgs e) { if (sender is Control { DataContext: WaitingQuestion question }) { _chat?.TakeBack(question, true); Question.Focus(); } }
    private void OnWaitingRemove(object? sender, RoutedEventArgs e) { if (sender is Control { DataContext: WaitingQuestion question }) _chat?.TakeBack(question, false); }

    private void OnEffort(object? sender, RoutedEventArgs e) { if (sender is Control { DataContext: EffortRow effort }) effort.Pick.Execute(null); ModelButton.Flyout?.Hide(); }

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
