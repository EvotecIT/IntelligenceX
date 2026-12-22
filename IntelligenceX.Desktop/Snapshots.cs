using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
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
                RequestedThemeVariant = theme, DataContext = Desk(day, new()), Content = TrayFlyout.Box(new GlanceView(), 24), SizeToContent = SizeToContent.WidthAndHeight
            }, Path.Combine(folder, "glance-" + day + "-" + theme + ".png"));
        }
        foreach (var edge in Enum.GetValues<NotchEdge>()) {
            foreach (var style in Enum.GetValues<NotchStyle>()) {
                var settings = new DeskSettings { Edge = edge, Style = style };
                yield return Draw(new NotchWindow(Desk(day, settings), settings), Path.Combine(folder, "notch-" + day + "-" + edge + "-" + style + ".png"));
            }
            var open = new DeskSettings { Edge = edge };
            var notch = new NotchWindow(Desk(day, open), open);
            notch.Opened += (_, _) => notch.SetOpen(true);
            yield return Draw(notch, Path.Combine(folder, "notch-" + day + "-" + edge + "-open.png"));
        }
    }

    private static async Task Chat(string folder, ThemeVariant theme) {
        async Task Page(string name, bool signedIn, string? question) {
            var chat = new ChatDesk(new SampleChat(signedIn), new ChatStore(null), run => Dispatcher.UIThread.Post(run), _ => { });
            chat.Apply(UseCase.All);
            await chat.ConnectAsync();
            if (question is not null) await chat.AskAsync(question);
            await Draw(new MainWindow(Desk("typical", new(), chat), UseCase.All) { RequestedThemeVariant = theme }, Path.Combine(folder, "chat-" + name + "-" + theme + ".png"));
        }
        await Task.WhenAll(Page("start", true, null), Page("sign-in", false, null), Page("answer", true, "Is replication healthy on contoso.com?"));
    }

    private static DeskViewModel Desk(string day, DeskSettings settings, ChatDesk? chat = null) {
        var now = DateTimeOffset.UtcNow;
        var desk = new DeskViewModel(settings, (_, _) => Task.FromResult(true), _ => { }) { Chat = chat };
        desk.Apply(DeskMerge.Merge([SampleSource.Build(day, now)], now, TimeSpan.FromDays(settings.FreshDays)));
        return desk;
    }

    private static async Task Draw(Window window, string path) {
        const double scale = 1.5;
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
