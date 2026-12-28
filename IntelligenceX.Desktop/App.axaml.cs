using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using DesktopForgeX.Shell;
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
internal sealed record StartOptions(DeskPaths Paths, string? Sample = null, ThemeVariant? Theme = null, bool Background = false, string? RenderTo = null);

/// <summary>Holds the one view model and the surfaces that show it: the notch, the tray icon and the window.</summary>
internal sealed partial class App : Application {
    public static StartOptions Options { get; set; } = new(DeskPaths.Default());

    private DeskSettings _settings = new();
    private DeskViewModel _desk = null!;
    private DeskHub? _hub;
    private NotchWindow? _notch;
    private MainWindow? _window;
    private TrayPanel? _glance;
    private TrayIcon? _tray;
    private DispatcherTimer? _clock;
    private ChatDesk? _chat;
    private ChatServiceRuntime? _service;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted() {
        if (Options.Theme is { } theme) RequestedThemeVariant = theme;
        base.OnFrameworkInitializationCompleted();
        if (Options.RenderTo is { } folder) {
            Dispatcher.UIThread.Post(async () => {
                try { await Snapshots.SaveAsync(folder); }
                catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
                finally { Quit(); }
            });
            return;
        }
        _settings = DeskSettings.Load(Options.Paths.Settings);
        _chat = CreateChat();
        _desk = new DeskViewModel(_settings, (need, answer) => _hub?.AnswerAsync(need, answer) ?? Task.FromResult(false), OpenLink) { Chat = _chat };
        StartHub();
        _tray = new TrayIcon { ToolTipText = "IntelligenceX", IsVisible = true };
        _tray.Clicked += (_, _) => { if (!Reports) ShowWindow(); else (_glance ??= Glance()).Toggle(); };
        TrayIcon.SetIcons(this, [_tray]);
        _desk.PropertyChanged += (_, _) => DrawTray();
        DrawTray();
        ShowNotch();
        BuildMenu();
        // Ages ("6 min ago") move even when nothing else does.
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => _hub?.Refresh());
        _clock.Start();
        if (!Options.Background) ShowWindow();
    }

    private IReadOnlyList<IDeskSource> Sources() => Options.Sample is { } day && Reports
        ? [new SampleSource(day, DateTimeOffset.UtcNow)]
        : UseCase.On(_settings).SelectMany(use => use.Sources(_settings, Options.Paths)).ToArray();

    private void StartHub() {
        var hub = new DeskHub(Sources(), TimeSpan.FromDays(_settings.FreshDays));
        // A hub that was replaced may still deliver one late snapshot.
        hub.Changed += snapshot => Dispatcher.UIThread.Post(() => { if (_hub == hub) _desk.Apply(snapshot); });
        _hub = hub;
        hub.Start();
    }

    private bool Reports => UseCase.On(_settings).Any(use => use.Reports);

    /// <summary>Chat has a service of its own: its pipe and its state are apart from the older chat app's, so both can run.</summary>
    private ChatDesk CreateChat() {
        void Ui(Action run) => Dispatcher.UIThread.Post(run);
        ChatDesk chat;
        if (Options.Sample is not null) chat = new ChatDesk(new SampleChat(), new ChatStore(null), Ui, OpenLink, new(ChatProvider.ChatGpt));
        else {
            _service = new ChatServiceRuntime("intelligencex.desktop." + Environment.ProcessId, () => _settings.Choice()?.Launch(), DeskLog.Write) { StateFolder = Options.Paths.ServiceState };
            chat = new ChatDesk(_service, new ChatStore(Options.Paths.Chats), Ui, OpenLink, _settings.Choice(), Keep, new(ServerAnswers, HasSignIn));
            _service.MetadataInvalidated += chat.Lost;
        }
        chat.Apply(UseCase.On(_settings));
        _ = chat.LoadAsync();
        return chat;
    }

    /// <summary>Saves the provider or model someone picked. Nothing else has to follow it.</summary>
    private void Keep(ChatChoice choice) { _settings = _settings.With(choice); _settings.Save(Options.Paths.Settings); }

    private static async Task<bool> ServerAnswers(string address) => LocalModelServers.Answers(await LocalModelServers.ProbeAsync(address));

    /// <summary>Whether a sign-in was saved on this PC. Only the service finds out if it still works.</summary>
    private static async Task<bool> HasSignIn(ChatProvider provider) {
        try { return await new FileAuthBundleStore().GetAsync(provider is ChatProvider.Copilot ? CopilotNativeAuthentication.Provider : OpenAICodexDefaults.Provider) is not null; }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Saved sign-ins not read: " + error.Message); return false; }
    }

    /// <summary>Stops the sources and the chat service, and lets them finish writing.</summary>
    public Task StopAsync() => Task.WhenAll(_hub is { } hub ? hub.DisposeAsync().AsTask() : Task.CompletedTask, _service is { } service ? service.DisposeAsync().AsTask() : Task.CompletedTask);

    private async Task ChangeAsync(DeskSettings next) {
        var uses = !next.Off.SequenceEqual(_settings.Off);
        var sources = uses || next.ReadProviderLimits != _settings.ReadProviderLimits;
        _settings = next;
        next.Save(Options.Paths.Settings);
        _desk.Apply(next);
        _notch?.Apply(next);
        ShowNotch();
        BuildMenu();
        if (uses) { _window?.Show(UseCase.On(next)); _chat?.Apply(UseCase.On(next)); }
        if (!sources) return;
        await (_replacing = ReplaceHubAsync(_replacing, uses));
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
        if (!_settings.ShowNotch || !Reports) { _notch?.Close(); _notch = null; return; }
        if (_notch is not null) return;
        _notch = new NotchWindow(_desk, _settings);
        _notch.OpenRequested += ShowNeeds;
        _notch.Show();
    }

    private void ShowWindow() {
        if (_window is null) {
            _window = new MainWindow(_desk, UseCase.On(_settings));
            _window.Closed += (_, _) => _window = null;
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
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

    private void BuildMenu() {
        if (_tray is null) return;
        NativeMenuItem Item(string text, Action run, bool? on = null) {
            var item = new NativeMenuItem(text);
            if (on is { } value) { item.ToggleType = MenuItemToggleType.CheckBox; item.IsChecked = value; }
            item.Click += (_, _) => run();
            return item;
        }
        NativeMenuItem Choice(string text, bool enabled, params NativeMenuItem[] items) {
            var menu = new NativeMenu();
            foreach (var item in items) menu.Items.Add(item);
            return new NativeMenuItem(text) { Menu = menu, IsEnabled = enabled };
        }
        NativeMenuItem Edge(string text, NotchEdge edge) => Item(text, () => _ = ChangeAsync(_settings with { Edge = edge }), _settings.Edge == edge);
        NativeMenuItem Look(string text, NotchStyle style) => Item(text, () => _ = ChangeAsync(_settings with { Style = style }), _settings.Style == style);
        NativeMenuItem Use(UseCase use) {
            var on = !_settings.Off.Contains(use.Id, StringComparer.OrdinalIgnoreCase);
            return Item(use.Name, () => _ = ChangeAsync(_settings with { Off = on ? [.. _settings.Off, use.Id] : _settings.Off.Where(id => !string.Equals(id, use.Id, StringComparison.OrdinalIgnoreCase)).ToArray() }), on);
        }
        var main = new NativeMenu();
        main.Items.Add(Item("Open IntelligenceX", ShowWindow));
        main.Items.Add(new NativeMenuItemSeparator());
        main.Items.Add(Choice("What you use IX for", true, UseCase.All.Select(Use).ToArray()));
        main.Items.Add(Item("Show the notch", () => _ = ChangeAsync(_settings with { ShowNotch = !_settings.ShowNotch }), _settings.ShowNotch));
        main.Items.Add(Choice("Notch position", _settings.ShowNotch, Edge("Top", NotchEdge.Top), Edge("Left", NotchEdge.Left), Edge("Right", NotchEdge.Right)));
        main.Items.Add(Choice("Notch shows", _settings.ShowNotch, Look("What matters now", NotchStyle.Summary), Look("Limits only", NotchStyle.Rings)));
        main.Items.Add(new NativeMenuItemSeparator());
        main.Items.Add(Item("Read limits with my sign-ins", () => _ = ChangeAsync(_settings with { ReadProviderLimits = !_settings.ReadProviderLimits }), _settings.ReadProviderLimits));
        main.Items.Add(new NativeMenuItemSeparator());
        main.Items.Add(Item("Quit IntelligenceX", Quit));
        _tray.Menu = main;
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
}
