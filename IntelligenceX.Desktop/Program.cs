using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using DesktopForgeX;
using IntelligenceX.Desktop.Sources;

namespace IntelligenceX.Desktop;

/// <summary>
/// Starts the app and opens its window. <c>--background</c> starts it without the window, with the tray icon and the notch if that is on, <c>--data</c> keeps settings and cache in another folder,
/// <c>--sample</c> shows a made-up day, <c>--theme</c> forces light or dark and <c>--render</c> draws every surface with
/// the made-up days to PNG files and exits. A second start leaves the first in charge.
/// </summary>
internal static partial class Program {
    private const string Usage = "IntelligenceX.Desktop [--background] [--data <folder>] [--sample typical|quiet|busy|one-pc] [--theme light|dark] [--render <folder>]";

    [STAThread]
    public static int Main(string[] args) {
        if (Parse(args) is not { } options) {
            if (OperatingSystem.IsWindows()) AttachConsole(-1);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        App.Options = options;
        if (options.RenderTo is not null) return Start();
        DeskLog.FilePath = options.Paths.Log;
        DeskLog.WatchForErrors();
        Directory.CreateDirectory(options.Paths.Directory);
        FileStream only;
        try { only = new FileStream(options.Paths.Lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return 0; }
        using (only) return Start();
    }

    private static int Start() {
        var code = BuildAvaloniaApp().StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
        if (Application.Current is App app) Task.Run(app.StopAsync).Wait(TimeSpan.FromSeconds(3));
        return code;
    }

    internal static StartOptions? Parse(string[] args) {
        var options = new StartOptions(DeskPaths.Default());
        for (var index = 0; index < args.Length; index++) {
            var value = index + 1 < args.Length ? args[index + 1] : null;
            switch (args[index], value) {
                case ("--background", _): options = options with { Background = true }; continue;
                case ("--data", { } folder): options = options with { Paths = new(Path.GetFullPath(folder)) }; break;
                case ("--render", { } folder): options = options with { RenderTo = Path.GetFullPath(folder) }; break;
                case ("--sample", { } day) when SampleSource.Days.Contains(day): options = options with { Sample = day }; break;
                case ("--theme", "light" or "dark"): options = options with { Theme = value == "dark" ? ThemeMode.Dark : ThemeMode.Light }; break;
                default: return null;
            }
            index++;
        }
        return options;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect()
        .With(new MacOSPlatformOptions { ShowInDock = false }).LogToTrace();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);
}
