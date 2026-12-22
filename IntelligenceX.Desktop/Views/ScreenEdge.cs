using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;

namespace IntelligenceX.Desktop.Views;

/// <summary>What a strip at the edge of the screen needs from Windows. Elsewhere these do nothing.</summary>
internal static partial class ScreenEdge {
    private const uint ToolWindow = 0x80, NoActivate = 0x08000000;
    private const int Style = -16;
    private const long Caption = 0x00C00000;

    /// <summary>Keeps the window out of Alt+Tab and stops a click on it from taking focus from the app in use.</summary>
    public static void KeepOutOfTheWay(Window window) {
        if (OperatingSystem.IsWindows()) Win32Properties.AddWindowStylesCallback(window, (style, extended) => (style, extended | ToolWindow | NoActivate));
    }

    /// <summary>Limits the window to one area, in its own units; everything outside belongs to the windows below. Null lifts the limit.</summary>
    public static void SetRegion(Window window, Rect? area) {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { Handle: var handle } || handle == 0) return;
        var region = area is { } rect && PixelRect.FromRect(rect, window.RenderScaling) is var pixels
            ? CreateRectRgn(pixels.X, pixels.Y, pixels.Right, pixels.Bottom) : 0;
        // Windows owns the region once the call succeeds.
        if (SetWindowRgn(handle, region, true) == 0 && region != 0) DeleteObject(region);
    }

    /// <summary>Whether another app fills the screen this window is on: a video, a game, a presentation.</summary>
    public static bool IsCoveredByFullScreen(Window window) {
        if (!OperatingSystem.IsWindows() || window.Screens.Primary is not { } screen) return false;
        var front = GetForegroundWindow();
        if (front == 0 || front == GetShellWindow() || !GetWindowRect(front, out var area)) return false;
        // The desktop itself covers the screen too, and a maximized window keeps its caption.
        if (IsDesktop(front) || (GetWindowLongPtr(front, Style) & Caption) == Caption) return false;
        var bounds = screen.Bounds;
        return area.Left <= bounds.X && area.Top <= bounds.Y && area.Right >= bounds.Right && area.Bottom >= bounds.Bottom;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe bool IsDesktop(nint window) {
        var name = stackalloc char[32];
        var length = GetClassName(window, name, 32);
        return new string(name, 0, length) is "WorkerW" or "Progman";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Area { public int Left, Top, Right, Bottom; }

    [LibraryImport("gdi32.dll")] private static partial nint CreateRectRgn(int left, int top, int right, int bottom);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint item);
    [LibraryImport("user32.dll")] private static partial int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] private static partial nint GetShellWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint window, out Area area);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")] private static unsafe partial int GetClassName(nint window, char* name, int size);
}
