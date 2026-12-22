using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace IntelligenceX.Desktop.Views;

/// <summary>The glance panel above the tray icon. It closes as soon as something else is used.</summary>
internal sealed class TrayFlyout : Window {
    private const double Shadow = 24, Gap = 12;
    private DateTime _closedAt;

    public TrayFlyout(DeskViewModel desk, Action open) {
        DataContext = desk;
        Title = "IntelligenceX at a glance";
        WindowDecorations = WindowDecorations.None;
        CanResize = ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var glance = new GlanceView();
        glance.OpenRequested += () => { Hide(); open(); };
        Content = Box(glance, Shadow);
        Deactivated += (_, _) => Hide();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
        SizeChanged += (_, _) => Place();
        IsVisibleProperty.Changed.AddClassHandler<TrayFlyout>((flyout, _) => { if (!flyout.IsVisible) flyout._closedAt = DateTime.UtcNow; });
    }

    /// <summary>The panel's own frame; the notch draws its own.</summary>
    internal static Border Box(Control glance, double margin) => new() {
        Margin = new(margin), CornerRadius = new(18), BorderThickness = new(1), ClipToBounds = false,
        BoxShadow = BoxShadows.Parse("0 8 20 0 #40000000"), Child = glance,
        [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Surface"),
        [!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("HairlineStrong")
    };

    public void Toggle() {
        // Clicking the icon while the panel is open first takes focus away, which already closed it.
        if (IsVisible || DateTime.UtcNow - _closedAt < TimeSpan.FromMilliseconds(300)) { Hide(); return; }
        Show();
        Place();
        Activate();
    }

    private void Place() {
        if (Screens.Primary is not { } screen) return;
        var area = screen.WorkingArea;
        var inset = (Gap - Shadow) * screen.Scaling;
        // The menu bar is at the top on a Mac and the taskbar is usually at the bottom on Windows.
        var top = OperatingSystem.IsMacOS();
        Position = new((int)(area.Right - Bounds.Width * screen.Scaling - inset), top ? (int)(area.Y + inset) : (int)(area.Bottom - Bounds.Height * screen.Scaling - inset));
    }
}
