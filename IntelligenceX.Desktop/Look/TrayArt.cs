using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Win32;

namespace IntelligenceX.Desktop.Look;

/// <summary>The tray icon: the open ring from the app's own mark, with a yellow dot while something waits on the person.</summary>
internal static class TrayArt {
    public static WindowIcon Draw(bool needs, bool darkBar) {
        using var bitmap = new RenderTargetBitmap(new PixelSize(64, 64), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext()) {
            var ink = new SolidColorBrush(Color.Parse(darkBar ? "#A58BFF" : "#6A50D8"));
            var arc = new StreamGeometry();
            using (var path = arc.Open()) {
                path.BeginFigure(new Point(32, 10), false);
                path.ArcTo(new Point(12.95, 43), new Size(22, 22), 0, true, SweepDirection.Clockwise);
                path.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(ink, 10, lineCap: PenLineCap.Round), arc);
            if (needs) context.DrawEllipse(new SolidColorBrush(Color.Parse(darkBar ? "#FFC94D" : "#C98A12")), null, new Point(49, 15), 13, 13);
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, new PngBitmapEncoderOptions());
        stream.Position = 0;
        return new WindowIcon(stream);
    }

    /// <summary>Whether the taskbar or menu bar is dark. Windows keeps that apart from the apps' setting.</summary>
    public static bool DarkBar(Application application) => OperatingSystem.IsWindows() ? WindowsTaskbarDark()
        : application.PlatformSettings?.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark;

    [SupportedOSPlatform("windows")]
    private static bool WindowsTaskbarDark() {
        try {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is not 1;
        } catch (System.Security.SecurityException) { return true; }
    }
}
