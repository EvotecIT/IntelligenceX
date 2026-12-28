using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopForgeX.Diagrams;
using DesktopForgeX.Markdown;
using DesktopForgeX.Shell;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>Chat: a start page with questions to begin with, and the open conversation.</summary>
internal sealed partial class ChatView : UserControl {
    private ChatDesk? _chat;
    private Conversation? _shown;
    private bool _atEnd = true;
    /// <summary>The turn someone reads near and how far below its top, while earlier turns come in above it.</summary>
    private (Control Turn, double Below)? _reading;

    /// <summary>Opens a link from an answer.</summary>
    public ICommand Links { get; }

    /// <summary>Draws Mermaid and ChartForgeX blocks in the background once they are complete. One that can't be drawn shows its text.</summary>
    public static readonly Func<MarkdownCode, Control?> Diagrams = code => MarkdownDiagrams.For(code);

    /// <summary>Saves a table from an answer.</summary>
    public Func<MarkdownTable, IEnumerable<AppCommand?>> Tables { get; }

    public ChatView() {
        Links = new LinkCommand(url => _chat?.OpenLink(url));
        Tables = table => _chat is { } chat ? AnswerTables.Commands(this, chat, table) : [];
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
        (_atEnd, _reading) = (true, null);
        Latest.IsVisible = false;
        Dispatcher.UIThread.Post(() => { Scroll.ScrollToEnd(); Question.Focus(); }, DispatcherPriority.Loaded);
    }

    /// <summary>New text keeps the end in view, unless the person scrolled up to read. Near the top, the turns before come in.</summary>
    private void OnScrolled(object? sender, ScrollChangedEventArgs change) {
        if (change.ExtentDelta.Y != 0) {
            if (_atEnd) Scroll.ScrollToEnd();
            // What came in above pushes the text down, so the place someone reads at moves along with it.
            else if (_reading is { } place && TopOf(place.Turn) is { } top) Scroll.Offset = Scroll.Offset.WithY(top + place.Below);
        } else if (change.OffsetDelta.Y != 0) {
            _atEnd = Scroll.Offset.Y >= Scroll.ScrollBarMaximum.Y - 24;
            if (!_atEnd && _reading is null && change.OffsetDelta.Y < 0 && Scroll.Offset.Y < 300) ShowEarlier();
        }
        Latest.IsVisible = !_atEnd && _chat is { IsOpen: true };
    }

    private void ShowEarlier() {
        if (_chat?.Current is not { HasEarlier: true } chat || _reading is not null || Turns.ContainerFromIndex(0) is not { } first || TopOf(first) is not { } top) return;
        _atEnd = false;
        _reading = (first, Scroll.Offset.Y - top);
        // Answers get their full height a moment after they are added.
        DispatcherTimer.RunOnce(() => _reading = null, TimeSpan.FromMilliseconds(400));
        chat.ShowEarlier();
    }

    /// <summary>Where a turn begins in the whole text. Text that arrives below it doesn't change that.</summary>
    private double? TopOf(Control turn) => Scroll.Content is Visual text ? turn.TranslatePoint(default, text)?.Y : null;

    private void OnEarlier(object? sender, RoutedEventArgs e) => ShowEarlier();

    /// <summary>Goes to the end, and lets go of the earlier turns that were brought in.</summary>
    private void ToLatest() {
        (_atEnd, _reading) = (true, null);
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
        if (TurnOf(sender) is not { } turn || _chat is not { } chat) return;
        // The end moves when the box opens, and the question should stay where it is.
        _atEnd = false;
        chat.Edit(turn);
        Dispatcher.UIThread.Post(() => {
            if (Turns.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(box => box.DataContext == turn) is not { } box) return;
            box.Focus();
            box.CaretIndex = box.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);
    }

    private void OnEditCancel(object? sender, RoutedEventArgs e) => TurnOf(sender)?.Edit(false);
    private void OnEditSend(object? sender, RoutedEventArgs e) { if (TurnOf(sender) is { } turn) Resend(turn, turn.Rewrite); }
    /// <summary>A provider that wasn't asked this before gets it only from the open question, where the button names it.</summary>
    private void OnRetry(object? sender, RoutedEventArgs e) {
        if (TurnOf(sender) is not { } turn) return;
        if (_chat?.Knows(turn) == true) Resend(turn, turn.Question); else OnEdit(sender, e);
    }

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
