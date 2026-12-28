using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using DesktopForgeX;
using DesktopForgeX.Controls;
using DesktopForgeX.Shell;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>Everything a person can change. It looks for model servers every time it opens.</summary>
internal sealed class SettingsView : UserControl {
    private readonly SettingsPage _page = new() { Title = "Settings" };
    // Kept, because it holds what somebody is typing and what was found.
    private readonly StackPanel _chat = Ui.Down(12, Ui.Down(2, Ui.Text("What answers in chat", "heading"), Wrapped("Pick a provider. IX asks it one short question to check that it works.")), new ProviderView());
    private Preferences? _preferences;
    private bool _mine;

    public SettingsView() => Content = _page;

    protected override void OnDataContextChanged(EventArgs e) {
        base.OnDataContextChanged(e);
        if (DataContext is not DeskViewModel { Preferences: { } preferences } desk || _preferences == preferences) return;
        if (_preferences is not null) _preferences.Changed -= Follow;
        _preferences = preferences;
        _chat.DataContext = desk.Chat?.Setup;
        Fill();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        if (_preferences is { } preferences) { preferences.Changed += Follow; Fill(); }
        _ = (DataContext as DeskViewModel)?.Chat?.Setup.LookAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnDetachedFromVisualTree(e);
        if (_preferences is { } preferences) preferences.Changed -= Follow;
    }

    /// <summary>A change from the tray menu or a shortcut shows here too. One made here already does.</summary>
    private void Follow(DeskSettings before, DeskSettings after) { if (!_mine) Fill(); }

    private void Change(Func<DeskSettings, DeskSettings> change) {
        _mine = true;
        try { _preferences!.Change(change); }
        finally { _mine = false; }
    }

    private void Fill() {
        var (preferences, now) = (_preferences!, _preferences!.Value);
        var theme = App.Look;
        var shown = theme.Mode;
        SettingsRow edge = SettingsRow.ForChoice("Where it sits", [(NotchEdge.Top, "Top of the screen"), (NotchEdge.Left, "Left edge"), (NotchEdge.Right, "Right edge")], now.Edge, value => Change(old => old with { Edge = value })),
            style = SettingsRow.ForChoice("What it shows", [(NotchStyle.Summary, "What matters now"), (NotchStyle.Rings, "Limits only")], now.Style, value => Change(old => old with { Style = value }));
        void Allow(bool on) => edge.IsEnabled = style.IsEnabled = on;
        Allow(now.ShowNotch);
        _page.Sections = [
            SettingsSection.ForAppearance(theme, () => {
                // A theme forced on the command line is only for this start.
                var mode = theme.Mode == shown ? (ThemeMode?)null : theme.Mode;
                shown = theme.Mode;
                Change(old => old with { Theme = mode ?? old.Theme, Size = theme.Density });
            }),
            new SettingsSection("What you use IX for") {
                Description = "Each one brings its own pages, tools and first questions. One that is off runs nothing.",
                Rows = [.. UseCase.All.Select(use => SettingsRow.ForSwitch(use.Name, now.Uses(use), on => Change(old => old.With(use, on)), use.About))]
            },
            _chat,
            new SettingsSection("In the background") {
                Description = "IX keeps running when you close the window. Quit it from the tray icon.",
                Rows = [
                    .. LoginItem.IsSupported ? [SettingsRow.ForSwitch("Start when I sign in", preferences.StartsAtSignIn, on => { if (!preferences.StartAtSignIn(on)) Dispatcher.UIThread.Post(Fill); }, "Starts without the window. The tray icon and the notch show as usual.")] : Array.Empty<Control>(),
                    SettingsRow.ForSwitch("Notifications", now.Notify, on => Change(old => old with { Notify = on }), "Tells you through the system when something needs you and the window isn't in front.")
                ]
            },
            new SettingsSection("Notch") {
                Description = "A small strip at the edge of the screen that says what waits for you.",
                Rows = [SettingsRow.ForSwitch("Show the notch", now.ShowNotch, on => { Allow(on); Change(old => old with { ShowNotch = on }); }, "It needs a use that reports something, such as coding agents."), edge, style]
            },
            new SettingsSection("Limits") {
                Rows = [SettingsRow.ForSwitch("Read limits with my sign-ins", now.ReadProviderLimits, on => Change(old => old with { ReadProviderLimits = on }), "Asks Codex, Claude and GitHub Copilot how much is left, with the sign-ins saved on this PC.")]
            },
            new SettingsSection("About") {
                Rows = [
                    new SettingsRow { Title = "Version", Editor = Ui.Prose(typeof(App).Assembly.GetName().Version?.ToString(3), "secondary") },
                    SettingsRow.ForAction("Log", "Open the log", () => App.OpenFile(preferences.Paths.Log), "What went wrong, and when. It stays on this PC."),
                    SettingsRow.ForAction("Files", "Open the folder", () => App.OpenFile(preferences.Paths.Directory), "Your settings and chats.")
                ]
            }
        ];
    }

    private static TextBlock Wrapped(string text) => new() { Text = text, Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap };
}
