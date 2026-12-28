using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using DesktopForgeX;
using DesktopForgeX.Shell;
using DesktopForgeX.Theming;
using IntelligenceX.Desktop.Look;
using IntelligenceX.Desktop.Model;
using IntelligenceX.Chat.Client;
using IntelligenceX.Copilot.Native;
using IntelligenceX.Desktop.Chat;
using IntelligenceX.OpenAI.Auth;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;

namespace IntelligenceX.Desktop;

/// <summary>What the command line asked for.</summary>
internal sealed record StartOptions(DeskPaths Paths, string? Sample = null, ThemeMode? Theme = null, bool Background = false, string? RenderTo = null);

/// <summary>Holds the one view model and the surfaces that show it: the notch, the tray icon and the window.</summary>
internal sealed partial class App : Application {
    public static StartOptions Options { get; set; } = new(DeskPaths.Default());

    /// <summary>This copy's place as the only one with its data folder.</summary>
    public static SingleInstance? Only { get; set; }

    private readonly Notifications _system = new("Evotec.IntelligenceX.Desktop", "IntelligenceX", Path.Combine(AppContext.BaseDirectory, "Assets", "intelligencex.ico") is var icon && File.Exists(icon) ? icon : null);
    private Preferences _preferences = null!;
    private DeskViewModel _desk = null!;
    private DeskHub? _hub;
    private NotchWindow? _notch;
    private MainWindow? _window;
    private TrayPanel? _glance;
    private TrayIcon? _tray;
    private DispatcherTimer? _clock;
    private ChatDesk? _chat;
    private ChatServiceRuntime? _service;

    private DeskSettings Settings => _preferences.Value;

    /// <summary>The theme, which the settings page changes at once.</summary>
    public static DfxTheme Look => Current!.Styles.OfType<DfxTheme>().Single();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted() {
        base.OnFrameworkInitializationCompleted();
        if (Options.RenderTo is { } folder) {
            Dispatcher.UIThread.Post(async () => {
                try { await Snapshots.SaveAsync(folder); }
                catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
                finally { Quit(); }
            });
            return;
        }
        _preferences = new(Options.Paths);
        _preferences.Changed += (before, after) => _ = FollowAsync(before, after);
        _preferences.Failed += (what, why) => _window?.Notices.Show(new Notice(what) { Text = why, Tone = Tone.Danger, Key = what });
        (Look.Mode, Look.Density) = (Options.Theme ?? Settings.Theme, Settings.Size);
        _chat = CreateChat();
        _desk = new DeskViewModel(Settings, (need, answer) => _hub?.AnswerAsync(need, answer) ?? Task.FromResult(false), OpenLink) { Chat = _chat, Preferences = _preferences };
        StartHub();
        _tray = new TrayIcon { ToolTipText = "IntelligenceX", IsVisible = true };
        _tray.Clicked += (_, _) => { if (!Reports) ShowWindow(); else (_glance ??= Glance()).Toggle(); };
        _tray.Menu = [];
        TrayIcon.SetIcons(this, [_tray]);
        _desk.PropertyChanged += (_, _) => DrawTray();
        DrawTray();
        ShowNotch();
        BuildMenu();
        // Ages ("6 min ago") move even when nothing else does.
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => _hub?.Refresh());
        _clock.Start();
        if (!Options.Background) ShowWindow();
        if (Only is { } only) only.Asked += (_, _) => Dispatcher.UIThread.Post(ShowWindow);
    }

    private IReadOnlyList<IDeskSource> Sources() => Options.Sample is { } day && Reports
        ? [new SampleSource(day, DateTimeOffset.UtcNow)]
        : UseCase.On(Settings).SelectMany(use => use.Sources(Settings, Options.Paths)).ToArray();

    private void StartHub() {
        var hub = new DeskHub(Sources(), TimeSpan.FromDays(Settings.FreshDays));
        // A hub that was replaced may still deliver one late snapshot.
        hub.Changed += snapshot => Dispatcher.UIThread.Post(() => { if (_hub == hub) _desk.Apply(snapshot); });
        _hub = hub;
        hub.Start();
    }

    private bool Reports => UseCase.On(Settings).Any(use => use.Reports);

    /// <summary>Chat has a service of its own: its pipe and its state are apart from the older chat app's, so both can run.</summary>
    private ChatDesk CreateChat() {
        void Ui(Action run) => Dispatcher.UIThread.Post(run);
        ChatDesk chat;
        if (Options.Sample is not null) chat = new ChatDesk(new SampleChat(), new ChatStore(null), Ui, OpenLink, new(ChatProvider.ChatGpt));
        else {
            _service = new ChatServiceRuntime("intelligencex.desktop." + Environment.ProcessId, () => Settings.Choice()?.Launch(), DeskLog.Write) { StateFolder = Options.Paths.ServiceState };
            chat = new ChatDesk(_service, new ChatStore(Options.Paths.Chats), Ui, OpenLink, Settings.Choice(), Keep, new(ServerAnswers, HasSignIn));
            _service.MetadataInvalidated += chat.Lost;
        }
        chat.Apply(UseCase.On(Settings));
        _ = chat.LoadAsync();
        return chat;
    }

    /// <summary>Saves the provider or model someone picked. Nothing else has to follow it.</summary>
    private void Keep(ChatChoice choice) => _preferences.Keep(settings => settings.With(choice));

    private static async Task<bool> ServerAnswers(string address) => LocalModelServers.Answers(await LocalModelServers.ProbeAsync(address));

    /// <summary>Whether a sign-in was saved on this PC. Only the service finds out if it still works.</summary>
    private static async Task<bool> HasSignIn(ChatProvider provider) {
        try { return await new FileAuthBundleStore().GetAsync(provider is ChatProvider.Copilot ? CopilotNativeAuthentication.Provider : OpenAICodexDefaults.Provider) is not null; }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Saved sign-ins not read: " + error.Message); return false; }
    }

    /// <summary>Stops the sources and the chat service, and lets them finish writing.</summary>
    public Task StopAsync() => Task.WhenAll(_hub is { } hub ? hub.DisposeAsync().AsTask() : Task.CompletedTask, _service is { } service ? service.DisposeAsync().AsTask() : Task.CompletedTask);

    /// <summary>Brings everything on screen in line with settings somebody just changed.</summary>
    private async Task FollowAsync(DeskSettings before, DeskSettings now) {
        var uses = !now.Off.SequenceEqual(before.Off);
        if (now.Theme != before.Theme) Look.Mode = now.Theme;
        if (now.Size != before.Size) Look.Density = now.Size;
        // Shows at once what they look like, and whether the system lets them through.
        if (now.Notify && !before.Notify) Send("Notifications are on", "IX tells you here when something needs you.", ShowWindow);
        _desk.Apply(now);
        if (uses || now.Edge != before.Edge || now.Style != before.Style) _notch?.Apply(now);
        ShowNotch();
        BuildMenu();
        if (uses) { _window?.Show(UseCase.On(now)); _chat?.Apply(UseCase.On(now)); }
        if (uses || now.ReadProviderLimits != before.ReadProviderLimits) await (_replacing = ReplaceHubAsync(_replacing, uses));
    }

    private Task _replacing = Task.CompletedTask;
    private bool _stopping;

    /// <summary>One change at a time: a second one waits, so no replaced hub keeps running unseen.</summary>
    private async Task ReplaceHubAsync(Task before, bool clear) {
        await before.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        var old = _hub;
        _hub = null;
        // Whatever goes wrong with the old one, the new one still starts.
        try { if (old is not null) await old.DisposeAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Sources not stopped cleanly: " + error); }
        // Nothing from a use that was switched off stays on screen.
        if (clear) _desk.Apply(DeskSnapshot.Starting);
        if (!_stopping) StartHub();
    }

    private void ShowNotch() {
        // With no use that reports anything the notch would be an empty bar.
        if (!Settings.ShowNotch || !Reports) { _notch?.Close(); _notch = null; return; }
        if (_notch is not null) return;
        _notch = new NotchWindow(_desk, Settings);
        _notch.OpenRequested += ShowNeeds;
        _notch.Show();
    }

    private void ShowWindow() {
        if (_window is null) {
            _window = new MainWindow(_desk, UseCase.On(Settings), Commands) { Recent = Settings.Recent };
            WindowPlacement.Keep(_window, Settings.Window, Remember);
            _window.Closed += (_, _) => _window = null;
            if (!_saidUnreadable && _preferences.WasUnreadable) {
                _saidUnreadable = true;
                _window.Notices.Show(new Notice("Your settings could not be read") {
                    Text = "The defaults are used. The old file is kept as settings.json.damaged.", Tone = Tone.Warning,
                    Action = "Open the folder", Run = () => OpenFile(Options.Paths.Directory), Duration = Timeout.InfiniteTimeSpan
                });
            }
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>
    /// Tells the person something, and is the only place that does: in the corner of the window when that is in front, otherwise as a
    /// system notification unless those are off. A click opens the window and then runs <paramref name="open"/>.
    /// </summary>
    public void Tell(string title, string text, Action? open = null) {
        if (_window is { IsActive: true } window) window.Notices.Show(open is null ? new Notice(title) { Text = text } : new Notice(title) { Text = text, Action = "Show", Run = open });
        else if (Settings.Notify) Send(title, text, () => { ShowWindow(); open?.Invoke(); });
    }

    private void Send(string title, string text, Action clicked) {
        if (_system.Show(title, text, () => Dispatcher.UIThread.Post(clicked))) return;
        DeskLog.Write("Notification not shown: " + _system.Problem?.Message);
        _window?.Notices.Show(new Notice("The system did not show a notification") { Text = _system.Problem?.Message, Tone = Tone.Warning, Key = "system" });
    }

    private bool _saidUnreadable;

    private void Remember(WindowPlacement place) {
        var recent = _window?.Recent ?? Settings.Recent;
        _preferences.Keep(settings => settings with { Window = place, Recent = [.. recent] });
    }

    private void ShowNeeds() { ShowWindow(); _window?.OpenNeeds(); }

    /// <summary>The glance panel above the tray icon. Opening the app from it closes it.</summary>
    private TrayPanel Glance() {
        var view = new GlanceView();
        var panel = new TrayPanel { DataContext = _desk, Title = "IntelligenceX at a glance", Panel = view };
        view.OpenRequested += () => { panel.Hide(); ShowNeeds(); };
        return panel;
    }

    private (bool Needs, bool Dark)? _drawn;

    private void DrawTray() {
        if (_tray is null) return;
        _tray.ToolTipText = "IntelligenceX · " + _desk.NotchLabel is { Length: > 120 } text ? text[..119] + "…" : "IntelligenceX · " + _desk.NotchLabel;
        var look = (_desk.HasNeeds, TrayArt.DarkBar(this));
        if (_drawn == look) return;
        _drawn = look;
        _tray.Icon = TrayArt.Draw(look.HasNeeds, look.Item2);
    }

    /// <summary>What can be done from anywhere: the window has the keys and the palette, and the tray menu shows some of it.</summary>
    private IEnumerable<AppCommand?> Commands() => [
        NotchCommand,
        new AppCommand("Dark theme", () => { var dark = IsDark; _preferences.Change(settings => settings with { Theme = dark ? ThemeMode.Light : ThemeMode.Dark }); }) {
            Icon = Icon.Named("moon"), Keys = AppCommand.With(Key.D, KeyModifiers.Shift), IsOn = () => IsDark, Keywords = "light appearance"
        },
        new AppCommand("Open the log", () => OpenFile(Options.Paths.Log)) { Icon = Icon.Named("file-text"), Keywords = "errors problems" },
        QuitCommand
    ];

    private AppCommand NotchCommand => new("Show the notch", () => _preferences.Change(settings => settings with { ShowNotch = !settings.ShowNotch })) {
        Icon = Icon.Named("layout-sidebar"), IsOn = () => Settings.ShowNotch, When = () => Reports
    };

    private AppCommand QuitCommand => new("Quit IntelligenceX", Quit) { Icon = Icon.Named("power"), Keys = AppCommand.With(Key.Q) };

    // What is on screen and not the setting, which can also be to follow the system.
    private bool IsDark => ActualThemeVariant == ThemeVariant.Dark;

    /// <summary>Only what is wanted without the window; everything else is in Settings.</summary>
    private void BuildMenu() {
        if (_tray?.Menu is not { } menu) return;
        CommandMenu.Fill(menu, [
            new AppCommand("Open IntelligenceX", ShowWindow),
            new AppCommand("New chat", () => { ShowWindow(); _window!.Open(null); }),
            AppCommand.Line,
            NotchCommand,
            new AppCommand("Settings", () => { ShowWindow(); _window!.OpenSettings(); }),
            AppCommand.Line,
            new AppCommand("Quit IntelligenceX", Quit)
        ]);
    }

    private void Quit() {
        _stopping = true;
        _clock?.Stop();
        if (_tray is not null) _tray.IsVisible = false;
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(Environment.ExitCode);
    }

    /// <summary>Opens a web page. Links come from sources, so nothing but http and https is ever started.</summary>
    private static void OpenLink(string url) {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme is not ("https" or "http")) return;
        try { Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { DeskLog.Write("Link not opened: " + error.Message); }
    }

    /// <summary>Opens a file or folder of the app with whatever Windows or macOS has for it.</summary>
    public static void OpenFile(string path) {
        // Without a log there was nothing to write down yet; the folder shows that.
        if (!File.Exists(path) && !Directory.Exists(path)) path = Path.GetDirectoryName(path)!;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { DeskLog.Write("Not opened: " + path + ": " + error.Message); }
    }
}
