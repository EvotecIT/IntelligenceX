using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Recovers an already enrolled, local-only Codex daemon when a Mac wake needs it.</summary>
internal static class CodexLocalDaemon {
    private const uint CallerSecuritySession = uint.MaxValue;
    private const uint SessionHasGraphicAccess = 0x0010;
    private const uint SessionIsRemote = 0x1000;

    internal static async Task TryStartAsync(string executable, CancellationToken token) {
        var socket = CodexAppServer.DefaultControlSocket();
        if (CodexAppServer.TryLive(socket, out _)) return;
        var controlDirectory = Path.GetDirectoryName(socket)!;
        var home = Path.GetDirectoryName(controlDirectory)!;
        var daemonDirectory = Path.Combine(home, "app-server-daemon");
        try {
            if (!IsPrivateDirectory(controlDirectory) || !IsPrivateDirectory(daemonDirectory)) return;
            var settingsPath = Path.Combine(daemonDirectory, "settings.json");
            // An empty install or a remotely controlled daemon belongs to the
            // operator. This route neither installs packages nor changes settings.
            if (new FileInfo(settingsPath) is not { Exists: true, Length: <= 65536, LinkTarget: null }) return;
            using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath, token).ConfigureAwait(false));
            if (!settings.RootElement.TryGetProperty("remoteControlEnabled", out var remote) || remote.ValueKind != JsonValueKind.False) return;
            if (!HasInstalledPackage(home)) return;
            // The daemon outlives this process and its helpers inherit our security session.
            if (!HasLocalGraphicalSession()) {
                AgentService.Log("codex-background-start-unavailable", "requires-local-graphical-session");
                return;
            }
            await StartAsync(executable, token).ConfigureAwait(false);
        } catch (Exception error) when (!token.IsCancellationRequested && error is IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) {
            AgentService.Log("codex-background-start-unavailable", error.GetType().Name);
        }
    }

    private static bool HasLocalGraphicalSession() =>
        OperatingSystem.IsMacOS() &&
        SessionGetInfo(CallerSecuritySession, out _, out var attributes) == 0 &&
        (attributes & (SessionHasGraphicAccess | SessionIsRemote)) == SessionHasGraphicAccess;

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SessionGetInfo(uint session, out uint sessionId, out uint attributes);

    private static bool IsPrivateDirectory(string path) {
        var directory = new DirectoryInfo(path);
        const UnixFileMode other = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return !OperatingSystem.IsWindows() && directory.Exists && directory.LinkTarget is null && (File.GetUnixFileMode(path) & other) == 0;
    }

    private static bool HasInstalledPackage(string home) {
        var packages = Path.Combine(home, "packages");
        return File.Exists(Path.Combine(packages, "app-server-daemon", "current", "bin", "codex")) ||
            File.Exists(Path.Combine(packages, "standalone", "current", "bin", "codex")) ||
            File.Exists(Path.Combine(packages, "standalone", "current", "codex"));
    }

    private static async Task StartAsync(string executable, CancellationToken token) {
        var start = new ProcessStartInfo(executable) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "app-server", "daemon", "start" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Codex daemon launcher did not start.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token),
                process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, deadline.Token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0) AgentService.Log("codex-background-start-unavailable", "exit-" + process.ExitCode);
        } finally {
            // The launcher is ours. A detached managed daemon belongs to Codex.
            if (!process.HasExited) {
                try { process.Kill(); } catch (InvalidOperationException) { }
            }
        }
    }
}
