using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopForgeX;
using DesktopForgeX.Diagrams;
using DesktopForgeX.Shell;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Chat;
using IntelligenceX.Desktop.Model;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;

namespace IntelligenceX.Desktop;

/// <summary>Draws every surface with the made-up days to PNG files. The windows open beyond the edge of the screen and
/// never take focus. Started with --render.</summary>
internal static class Snapshots {
    public static async Task SaveAsync(string folder) {
        Directory.CreateDirectory(folder);
        await Task.WhenAll(new[] { ThemeVariant.Dark, ThemeVariant.Light }.Select(theme => Chat(folder, theme)));
        foreach (var day in SampleSource.Days) await Task.WhenAll(Day(folder, day));
        await Task.WhenAll(Waits(folder));
    }

    private static IEnumerable<Task> Day(string folder, string day) {
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light }) {
            yield return Page(folder, "Agents", day, theme, Desk(day, new()));
            yield return Page(folder, "GitHub", day, theme, Desk(day, new()));
            yield return Page(folder, "Usage", day, theme, Desk(day, new()));
            yield return Draw(new Window {
                RequestedThemeVariant = theme, DataContext = Desk(day, new()), Content = Framed(new GlanceView()), SizeToContent = SizeToContent.WidthAndHeight
            }, Path.Combine(folder, "glance-" + day + "-" + theme + ".png"));
        }
        foreach (var edge in Enum.GetValues<NotchEdge>()) {
            foreach (var style in Enum.GetValues<NotchStyle>()) {
                var settings = new DeskSettings { Edge = edge, Style = style };
                yield return Draw(new NotchWindow(Desk(day, settings), settings) { KeepsPosition = true }, Path.Combine(folder, "notch-" + day + "-" + edge + "-" + style + ".png"));
            }
            var open = new DeskSettings { Edge = edge };
            var notch = new NotchWindow(Desk(day, open), open) { KeepsPosition = true };
            notch.Opened += (_, _) => notch.SetOpen(true);
            yield return Draw(notch, Path.Combine(folder, "notch-" + day + "-" + edge + "-open.png"));
        }
    }

    /// <summary>What the pages say while they have nothing to show.</summary>
    private static IEnumerable<Task> Waits(string folder) {
        foreach (var (name, part) in new (string, DeskPart)[] {
            ("first", new() { Usage = new([]) { Reading = "Reading Claude logs, 120 of 900" }, GitHub = new(GitHubState.SignedOut) }),
            ("failed", new() { Usage = new([]) { Problem = "The logs couldn't be read." }, GitHub = new(GitHubState.Reading) { Problem = "GitHub couldn't be read." } })
        }) {
            yield return Page(folder, "GitHub", name, ThemeVariant.Dark, Desk(part, new()));
            yield return Page(folder, "Usage", name, ThemeVariant.Dark, Desk(part, new()));
        }
    }

    /// <summary>One page in a window tall enough for all of it.</summary>
    private static Task Page(string folder, string page, string name, ThemeVariant theme, DeskViewModel desk) {
        var window = new MainWindow(desk, UseCase.All) { RequestedThemeVariant = theme, Height = 1400 };
        window.OpenPage(page);
        return Draw(window, Path.Combine(folder, page.ToLowerInvariant() + "-" + name + "-" + theme + ".png"));
    }

    private static async Task Chat(string folder, ThemeVariant theme) {
        // LM Studio runs and Ollama doesn't; ChatGPT was used before.
        ChatSurroundings Around(ChatAccount[]? accounts = null) => new ChatSurroundings(server => Task.FromResult(server == LocalModelServers.LmStudioBaseUrl), provider => Task.FromResult<IReadOnlyList<ChatAccount>>(provider is ChatProvider.ChatGpt ? accounts ?? [new("one", "ada@example.com", "plus")] : []));
        async Task Page(string name, ChatProvider? provider, SampleChat service, Func<ChatDesk, Task>? then = null, Action<MainWindow>? show = null, ChatAccount[]? accounts = null) {
            var chat = new ChatDesk(service, new ChatStore(null), run => Dispatcher.UIThread.Post(run), _ => { }, provider is { } known ? new(known) : null, null, Around(accounts));
            chat.Apply(UseCase.All);
            await chat.ConnectAsync();
            if (then is not null) await then(chat);
            var window = new MainWindow(Desk("typical", new(), chat), UseCase.All) { RequestedThemeVariant = theme };
            if (show is not null) window.Opened += (_, _) => show(window);
            await Draw(window, Path.Combine(folder, "chat-" + name + "-" + theme + ".png"));
        }
        await Task.WhenAll(
            Page("choose", null, new()),
            Page("start", ChatProvider.ChatGpt, new()),
            Page("sign-in", ChatProvider.ChatGpt, new(false)),
            Page("code", ChatProvider.Copilot, new(false, "WDJB-MJHT"), chat => { chat.SignIn.Execute(null); return Task.CompletedTask; }),
            Page("expired", ChatProvider.ChatGpt, new(expires: true), async chat => { await chat.AskAsync("Is replication healthy on contoso.com?"); await chat.AskAsync("And in the branch office?"); }),
            Page("settings", ChatProvider.ChatGpt, new(), null, window => window.OpenSettings()),
            Page("settings-more", ChatProvider.ChatGpt, new(), null, window => { window.OpenSettings(); DispatcherTimer.RunOnce(() => window.GetVisualDescendants().OfType<SettingsPage>().First().ScrollToEnd(), TimeSpan.FromMilliseconds(250)); }),
            Page("narrow", ChatProvider.ChatGpt, new(), chat => chat.AskAsync("Is replication healthy on contoso.com?"), window => (window.Width, window.Height) = (window.MinWidth, window.MinHeight)),
            Page("commands", ChatProvider.ChatGpt, new(), chat => chat.AskAsync("Is replication healthy on contoso.com?"), window => window.Shell.Palette!.Open()),
            Page("notices", ChatProvider.ChatGpt, new(), chat => chat.AskAsync("Is replication healthy on contoso.com?"), window => window.Notices.Show(new Notice("Your settings could not be saved") { Text = "The disk is full.", Tone = Tone.Danger })),
            Page("answer", ChatProvider.ChatGpt, new(), chat => chat.AskAsync("Is replication healthy on contoso.com?")),
            Page("accounts", ChatProvider.ChatGpt, new(), async chat => { chat.Change.Execute(null); await chat.Setup.LookAsync(); }, null, [new("one", "ada@example.com", "plus"), new("two", "ada@contoso.com", "business")]),
            Page("waiting", ChatProvider.ChatGpt, new(), async chat => {
                _ = chat.AskAsync("Is replication healthy on contoso.com?");
                await chat.AskAsync("Which firewall rules does the branch office have?");
                await chat.AskAsync("Write a short summary for the change request.");
                chat.Draft = "And who changed them last?";
            }),
            Page("editing", ChatProvider.ChatGpt, new(), chat => {
                var saved = Long("Which servers need a restart?", 3);
                Open(chat, saved with { Turns = [.. saved.Turns[..2], saved.Turns[2] with { Question = "Restart SRV02?", Answer = "`SRV02` restarted.", Approval = true }] });
                chat.Edit(chat.Current!.Turns[1]);
                return Task.CompletedTask;
            }),
            Page("search", ChatProvider.ChatGpt, new(), async chat => {
                await chat.AskAsync("Is replication healthy on contoso.com?");
                chat.Rename(chat.Current!, "Branch office replication");
                chat.Pin(chat.Current!, true);
                foreach (var question in new[] { "Who was locked out today?", "Which certificates expire this month?", "Check DNS for contoso.com" }) chat.Chats.Add(Conversation.From(Long(question, 1)));
                chat.Search = "contoso";
            }),
            Page("diagrams", ChatProvider.ChatGpt, new(), chat => { Open(chat, Diagrams); return Task.CompletedTask; }, window => window.Height = 1350),
            Page("long", ChatProvider.ChatGpt, new(), chat => { Open(chat, Long("Which servers need a restart?", 40)); return Task.CompletedTask; }));

        static void Open(ChatDesk chat, SavedChat saved) { chat.Chats.Add(Conversation.From(saved)); chat.Apply(UseCase.All); chat.Open(chat.Chats[^1]); }
    }

    // Nothing here is saved: the pictures only open pages.
    private static readonly Preferences Samples = new(new DeskPaths(Path.Combine(Path.GetTempPath(), "ix-pictures")));

    /// <summary>Drawings of both kinds, one with a mistake in it and a table.</summary>
    private static readonly SavedChat Diagrams = new("diagrams", "How does mail get in?", null, DateTimeOffset.UtcNow, [new("How does mail get in?", """
        Every message passes the filter first:

        ```mermaid
        flowchart LR
          user([Sender]) --> edge[Edge server]
          edge --> filter{Clean?}
          filter -- yes --> mailbox[(Mailbox)]
          filter -- no --> hold[Quarantine]
        ```

        ```chartforgex chart v1
        title "Messages held"
        labels Mon Tue Wed Thu Fri
        series Held type bar values 12 30 18 9 14
        ```

        ```chartforgex nonsense v1
        this can't be drawn
        ```

        | Reason | Messages |
        | --- | ---: |
        | Spam | 61 |
        | Malware | 22 |
        """, AnswerState.Done, null, [], [], 3, new ChatChoice(ChatProvider.ChatGpt, Account: "one").Source)]);

    private static SavedChat Long(string title, int turns) => new(Guid.NewGuid().ToString("N"), title, null, DateTimeOffset.UtcNow, Enumerable.Range(1, turns).Select(number =>
        new SavedTurn(number == 1 ? title : "What about server " + number + "?", "`SRV" + number.ToString("00") + "` is up to date and doesn't need a restart.", AnswerState.Done, null, [], [], 3, new ChatChoice(ChatProvider.ChatGpt, Account: "one").Source)).ToArray());

    private static DeskViewModel Desk(string day, DeskSettings settings, ChatDesk? chat = null) => Desk(SampleSource.Build(day, DateTimeOffset.UtcNow), settings, chat);

    private static DeskViewModel Desk(DeskPart part, DeskSettings settings, ChatDesk? chat = null) {
        var now = DateTimeOffset.UtcNow;
        var desk = new DeskViewModel(settings, (_, _) => Task.FromResult(true), _ => { }) { Chat = chat, Preferences = Samples };
        desk.Apply(DeskMerge.Merge([part], now, TimeSpan.FromDays(settings.FreshDays)));
        return desk;
    }

    /// <summary>
    /// The glance panel in the tray panel's frame. The shadow is left out: drawn to a bitmap at 1.5 times, a shadowed
    /// border scales its content a second time, so the panel came out too large for its own frame.
    /// </summary>
    private static Border Framed(Control glance) {
        var frame = TrayPanel.Frame(glance);
        frame.BoxShadow = default;
        frame.Margin = new(24);
        return frame;
    }

    private static async Task Draw(Window window, string path) {
        const double scale = 1.5;
        // A picture shows where the gauges end up, not the way there.
        Motion.SetIsCalm(window, true);
        // Drawn to a bitmap at 1.5 times, a shadowed border scales its content a second time.
        window.Resources["Dfx.ShadowOverlay"] = default(BoxShadows);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Opened += (_, _) => window.Position = new(-20_000, -20_000);
        window.Position = new(-20_000, -20_000);
        window.Show();
        await Task.Delay(450);
        // Diagrams are drawn in the background. One that takes this long shows as its text.
        for (var wait = 0; wait < 100 && window.GetVisualDescendants().OfType<DiagramView>().Any(view => view.IsDrawing); wait++) await Task.Delay(100);
        await Task.Delay(50);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)(window.ClientSize.Width * scale), (int)(window.ClientSize.Height * scale)), new Vector(96 * scale, 96 * scale));
        bitmap.Render(window);
        bitmap.Save(path, new PngBitmapEncoderOptions());
        window.Close();
    }
}
