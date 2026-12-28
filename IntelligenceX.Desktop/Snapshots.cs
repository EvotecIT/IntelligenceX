using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DesktopForgeX;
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
    }

    private static IEnumerable<Task> Day(string folder, string day) {
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light }) {
            var agents = new MainWindow(Desk(day, new()), UseCase.All) { RequestedThemeVariant = theme };
            agents.OpenNeeds();
            yield return Draw(agents, Path.Combine(folder, "agents-" + day + "-" + theme + ".png"));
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

    private static async Task Chat(string folder, ThemeVariant theme) {
        // LM Studio runs and Ollama doesn't; ChatGPT was used before.
        var around = new ChatSurroundings(server => Task.FromResult(server == LocalModelServers.LmStudioBaseUrl), provider => Task.FromResult(provider is ChatProvider.ChatGpt));
        async Task Page(string name, ChatProvider? provider, SampleChat service, Func<ChatDesk, Task>? then = null, Action<MainWindow>? show = null) {
            var chat = new ChatDesk(service, new ChatStore(null), run => Dispatcher.UIThread.Post(run), _ => { }, provider is { } known ? new(known) : null, null, around);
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
            Page("answer", ChatProvider.ChatGpt, new(), chat => chat.AskAsync("Is replication healthy on contoso.com?")));
    }

    // Nothing here is saved: the pictures only open pages.
    private static readonly Preferences Samples = new(new DeskPaths(Path.Combine(Path.GetTempPath(), "ix-pictures")));

    private static DeskViewModel Desk(string day, DeskSettings settings, ChatDesk? chat = null) {
        var now = DateTimeOffset.UtcNow;
        var desk = new DeskViewModel(settings, (_, _) => Task.FromResult(true), _ => { }) { Chat = chat, Preferences = Samples };
        desk.Apply(DeskMerge.Merge([SampleSource.Build(day, now)], now, TimeSpan.FromDays(settings.FreshDays)));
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
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)(window.ClientSize.Width * scale), (int)(window.ClientSize.Height * scale)), new Vector(96 * scale, 96 * scale));
        bitmap.Render(window);
        bitmap.Save(path, new PngBitmapEncoderOptions());
        window.Close();
    }
}
