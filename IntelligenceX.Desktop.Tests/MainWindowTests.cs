using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopForgeX;
using DesktopForgeX.Diagrams;
using DesktopForgeX.Markdown;
using DesktopForgeX.Shell;
using DesktopForgeX.Theming;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Chat;
using IntelligenceX.Desktop.Views;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

/// <summary>The app's look without its tray icon, notch and sources.</summary>
internal sealed class WindowTestApp : Application {
    public override void Initialize() {
        Styles.Add(new DfxTheme());
        Styles.Add(new StyleInclude((Uri?)null) { Source = new("avares://IntelligenceX.Desktop/Look/Styles.axaml") });
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<WindowTestApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class MainWindowTests : IDisposable {
    // One dispatcher for all tests, as in the app: a drawing still under way when a test ends could not finish otherwise,
    // and would keep one of the two places there are for drawing.
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(WindowTestApp), AvaloniaTestIsolationLevel.PerAssembly);
    private static readonly RawInputModifiers Ctrl = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
    private readonly DeskPaths _paths = new(Path.Combine(Path.GetTempPath(), "ix-window-" + Guid.NewGuid().ToString("N")));

    public void Dispose() { if (Directory.Exists(_paths.Directory)) Directory.Delete(_paths.Directory, recursive: true); }

    private Task On(Func<MainWindow, ChatDesk, Preferences, Task> test) => Session.Dispatch(async () => {
        var chat = new ChatDesk(new SampleChat(), new ChatStore(null), run => run(), _ => { }, new(ChatProvider.ChatGpt));
        chat.Apply(UseCase.All);
        await chat.ConnectAsync();
        var preferences = new Preferences(_paths);
        var window = new MainWindow(new DeskViewModel(new(), (_, _) => Task.FromResult(true), _ => { }) { Chat = chat, Preferences = preferences }, UseCase.All);
        window.Show();
        try { await test(window, chat, preferences); }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None);

    private static void Press(Window window, Key key, PhysicalKey physical, RawInputModifiers held) { window.KeyPress(key, held, physical, null); Dispatcher.UIThread.RunJobs(); }

    [Fact]
    public Task Going_back_returns_to_the_chat_that_was_open() => On((window, chat, _) => {
        Asked(chat, "First question");
        var first = chat.Current;
        window.Open(null);
        Asked(chat, "Second question");
        var second = chat.Current;
        window.Open(first);
        window.OpenSettings();
        window.Shell.GoBack();
        Assert.Equal((UseCase.ChatPage, first), (window.Shell.SelectedKey, chat.Current));
        window.Shell.GoBack();
        Assert.Equal((UseCase.ChatPage, second), (window.Shell.SelectedKey, chat.Current));
        window.Shell.GoForward();
        Assert.Same(first, chat.Current);
        // The one to go back to is gone, so the start page opens instead.
        chat.Chats.Remove(second!);
        window.Shell.GoBack();
        Assert.Null(chat.Current);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_window_that_opens_again_stays_on_settings_when_its_chat_changes() => On((first, chat, _) => {
        Asked(chat, "First question");
        var window = new MainWindow((DeskViewModel)first.DataContext!, UseCase.All);
        window.Show();
        window.OpenSettings();
        chat.Rename(chat.Current!, "Another name");
        Assert.Equal(UseCase.SettingsPage, window.Shell.SelectedKey);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Shortcuts_work_while_somebody_types_a_question() => On((window, chat, _) => {
        Asked(chat, "First question");
        Dispatcher.UIThread.RunJobs();
        Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
        Press(window, Key.N, PhysicalKey.N, Ctrl);
        Assert.Null(chat.Current);
        Press(window, Key.F, PhysicalKey.F, Ctrl);
        Assert.Equal("Search", (window.FocusManager!.GetFocusedElement() as Control)?.Name);
        // The narrow sidebar has no list to search in.
        window.Width = 800;
        Dispatcher.UIThread.RunJobs();
        Press(window, Key.F, PhysicalKey.F, Ctrl);
        Assert.True(window.Shell.Palette!.IsOpen);
        Press(window, Key.Escape, PhysicalKey.Escape, RawInputModifiers.None);
        Press(window, Key.OemComma, PhysicalKey.Comma, Ctrl);
        Assert.Equal(UseCase.SettingsPage, window.Shell.SelectedKey);
        return Task.CompletedTask;
    });

    [Fact]
    public Task New_chat_always_leads_to_the_question_box() => On((window, chat, _) => {
        Dispatcher.UIThread.RunJobs();
        var button = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "New");
        void Click() {
            button.Focus();
            button.RaiseEvent(new(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Question", (window.FocusManager!.GetFocusedElement() as Control)?.Name);
        }
        // Already on the start page, and while another provider could be picked.
        Click();
        chat.Change.Execute(null);
        Assert.True(chat.IsPicking);
        Click();
        Assert.False(chat.IsPicking);
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_palette_finds_a_chat_by_its_title() => On((window, chat, _) => {
        Asked(chat, "Is replication healthy?");
        var asked = chat.Current;
        window.OpenSettings();
        window.Shell.Palette!.Open("replication");
        Press(window, Key.Enter, PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal((UseCase.ChatPage, asked), (window.Shell.SelectedKey, chat.Current));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Switching_a_use_off_in_settings_keeps_the_settings_page_and_leaves_no_page_behind() => On((window, _, preferences) => {
        preferences.Changed += (_, now) => window.Show(UseCase.On(now));
        window.OpenNeeds();
        Assert.Equal("Agents", window.Shell.SelectedKey);
        window.OpenSettings();
        Dispatcher.UIThread.RunJobs();
        var page = window.GetVisualDescendants().OfType<SettingsView>().Single();
        Row<ToggleSwitch>(window, "Coding agents").IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["coding-agents"], preferences.Value.Off);
        Assert.DoesNotContain(window.Shell.Items, item => item.Key == "Agents");
        Assert.Same(page, window.GetVisualDescendants().OfType<SettingsView>().Single());
        // A page that goes while it is open leaves chat.
        preferences.Change(settings => settings with { Off = [] });
        window.OpenNeeds();
        window.Show([]);
        Assert.Equal(UseCase.ChatPage, window.Shell.SelectedKey);
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_settings_page_follows_changes_made_elsewhere() => On((window, _, preferences) => {
        window.OpenSettings();
        Dispatcher.UIThread.RunJobs();
        Assert.True(Row<ComboBox>(window, "Where it sits").IsEffectivelyEnabled);
        preferences.Change(settings => settings with { ShowNotch = false, Edge = NotchEdge.Right });
        Dispatcher.UIThread.RunJobs();
        Assert.False(Row<ToggleSwitch>(window, "Show the notch").IsChecked);
        Assert.Equal((2, false), (Row<ComboBox>(window, "Where it sits").SelectedIndex, Row<ComboBox>(window, "Where it sits").IsEffectivelyEnabled));
        Row<ToggleSwitch>(window, "Show the notch").IsChecked = true;
        Assert.True(preferences.Value.ShowNotch);
        Assert.True(Row<ComboBox>(window, "Where it sits").IsEffectivelyEnabled);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Notifications_can_be_switched_off_and_on() => On((window, _, preferences) => {
        var told = new List<bool>();
        preferences.Changed += (_, now) => told.Add(now.Notify);
        window.OpenSettings();
        Dispatcher.UIThread.RunJobs();
        foreach (var on in new[] { false, true }) {
            Row<ToggleSwitch>(window, "Notifications").IsChecked = on;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(on, Row<ToggleSwitch>(window, "Notifications").IsChecked);
        }
        Assert.Equal([false, true], told);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Many_chats_scroll_inside_a_small_window() => On((window, chat, _) => {
        for (var number = 1; number <= 40; number++) Asked(chat, "Question " + number);
        chat.Apply(UseCase.All);
        window.Height = window.MinHeight;
        Dispatcher.UIThread.RunJobs();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "List");
        Assert.InRange(list.TranslatePoint(new(0, list.Bounds.Height), window)!.Value.Y, 300, window.Height);
        list.ScrollIntoView(39);
        Dispatcher.UIThread.RunJobs();
        var last = list.ContainerFromIndex(39)!;
        Assert.InRange(last.TranslatePoint(new(0, last.Bounds.Height), window)!.Value.Y, 300, window.Height);
        return Task.CompletedTask;
    });

    [Fact]
    public Task News_opens_its_page_and_ignores_one_that_is_gone() => On((window, _, _) => {
        window.OpenPage("Usage");
        Assert.Equal("Usage", window.Shell.SelectedKey);
        window.Show([]);
        window.OpenPage("Agents");
        Assert.Equal("Usage", window.Shell.SelectedKey);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_diagram_is_drawn_once_its_block_is_complete_while_the_answer_goes_on() => On(async (window, chat, _) => {
        Asked(chat, "How does mail get in?");
        var turn = chat.Current!.Turns[0];
        void Write(string text) => turn.Apply(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = "1", ThreadId = "1", Text = text })!, name => name);
        DiagramView[] Diagrams() => window.GetVisualDescendants().OfType<DiagramView>().ToArray();
        bool Shows(string text) => window.GetVisualDescendants().OfType<MarkdownView>().Any(view => view.Text?.Contains(text, StringComparison.Ordinal) == true) && window.GetVisualDescendants().OfType<TextBlock>().Any(block => (block.Text ?? block.Inlines?.Text)?.Contains(text, StringComparison.Ordinal) == true);
        Write("Before\n\n```mermaid\nflowchart LR\n  a --> b\n");
        await Until(() => Shows("a --> b"));
        Assert.Empty(Diagrams());
        Write("```\n\nAfter the drawing");
        await Until(() => Diagrams().Length == 1 && Shows("After the drawing"));
        var drawn = Diagrams()[0];
        Write(" and more\n\n```mermaid\nflowchart LR\n  a --> [\n```\n");
        await Until(() => Diagrams().Length == 2 && Diagrams().All(view => !view.IsDrawing));
        Assert.True(turn.IsWorking);
        Assert.Same(drawn, Diagrams()[0]);
        Assert.NotNull(drawn.ToSvg());
        // The second one has a mistake, so its text is there instead.
        Assert.NotNull(Diagrams()[1].Problem);
        await Until(() => Diagrams()[1].GetVisualDescendants().OfType<DesktopForgeX.Controls.CodeBlock>().Any(code => code.Text?.Contains("a --> [", StringComparison.Ordinal) == true));
    });

    [Fact]
    public Task What_the_chat_is_told_to_write_is_drawn() => On(async (window, chat, _) => {
        var prompt = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "HostSystemPrompt.md")).ReplaceLineEndings("\n");
        var examples = System.Text.RegularExpressions.Regex.Matches(prompt, "^```(?:chartforgex|mermaid).*?^```$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.Equal(2, examples.Count);
        Asked(chat, "How are the domain controllers?");
        chat.Current!.Turns[0].Apply(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = "1", ThreadId = "1", Text = string.Join("\n\n", examples) + "\n" })!, name => name);
        DiagramView[] Diagrams() => window.GetVisualDescendants().OfType<DiagramView>().ToArray();
        await Until(() => Diagrams().Length == 2 && Diagrams().All(view => !view.IsDrawing));
        Assert.All(Diagrams(), view => { Assert.Null(view.Problem); Assert.NotNull(view.ToSvg()); });
    });

    [Fact]
    public Task A_table_in_an_answer_can_be_saved() => On(async (window, chat, _) => {
        Asked(chat, "Which servers?");
        Dispatcher.UIThread.RunJobs();
        var answer = window.GetVisualDescendants().OfType<MarkdownView>().Single();
        Assert.NotNull(answer.TableCommands);
        Assert.Equal(["Save as CSV…", "Save as Excel…"], answer.TableCommands(new(["Server"], [["DC01"]])).OfType<AppCommand>().Select(command => command.Title));
        await chat.SaveTableAsync(() => Task.FromResult<string?>(null));
        Assert.Equal("", chat.Notice);
        await chat.SaveTableAsync(() => Task.FromResult<string?>("servers.csv"));
        Assert.Equal("Saved the table to servers.csv.", chat.Notice);
        await chat.SaveTableAsync(() => throw new IOException("The file is open."));
        Assert.Equal("The table couldn't be saved there. The file is open.", chat.Notice);
    });

    private static async Task Until(Func<bool> done) {
        for (var wait = 0; wait < 200 && !done(); wait++) await Task.Delay(50);
        Assert.True(done());
    }

    /// <summary>Puts a chat into the list and opens it, as asking a question does.</summary>
    private static void Asked(ChatDesk desk, string question) {
        var chat = new Conversation();
        chat.Ask(question, null);
        desk.Chats.Insert(0, chat);
        desk.Open(chat);
    }

    private static T Row<T>(Window window, string title) where T : Control => (T)window.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Title == title).Editor!;
}
