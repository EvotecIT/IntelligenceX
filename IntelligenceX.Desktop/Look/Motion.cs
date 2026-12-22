using System.Runtime.InteropServices;

namespace IntelligenceX.Desktop.Look;

/// <summary>Whether the system lets apps animate. Read once at start.</summary>
internal static partial class Motion {
    private const uint GetClientAreaAnimation = 0x1042;

    public static bool IsAllowed { get; } = !OperatingSystem.IsWindows() || !SystemParametersInfo(GetClientAreaAnimation, 0, out var on, 0) || on != 0;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
}
