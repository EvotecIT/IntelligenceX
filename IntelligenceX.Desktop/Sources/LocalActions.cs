using System.ComponentModel;
using System.Diagnostics;

namespace IntelligenceX.Desktop.Sources;

/// <summary>What the app can start on this PC for a request: the session itself, or a provider's own sign-in.</summary>
internal interface ILocalActions {
    /// <summary>Opens a session in the provider's own app. False when it didn't open.</summary>
    Task<bool> OpenSessionAsync(string provider, string id, string? folder, CancellationToken token);
    /// <summary>Shows a folder on this PC.</summary>
    bool OpenFolder(string folder);
    /// <summary>Opens a terminal with the provider's own sign-in. The person completes it there.</summary>
    bool SignIn(string provider);
}

internal sealed class LocalActions : ILocalActions {
    public static readonly LocalActions Instance = new();

    /// <summary>Whether the provider has a documented way to open one session, and the id has the form it needs.</summary>
    public static bool CanOpen(string provider, string? id) => provider is "claude" or "codex" && Guid.TryParse(id, out _);

    /// <summary>The provider's own sign-in command, or null when there is none to start.</summary>
    public static string? SignInCommand(string provider) => provider switch {
        "claude" => "claude auth login", "codex" => "codex login", "github" => "gh auth login", _ => null
    };

    public async Task<bool> OpenSessionAsync(string provider, string id, string? folder, CancellationToken token) {
        // The id ends up in a command line, so nothing but a real one gets there.
        if (!CanOpen(provider, id) || !Guid.TryParse(id, out var session)) return false;
        if (provider == "codex") return Start(new ProcessStartInfo("codex://threads/" + session) { UseShellExecute = true });
        var command = "claude --desktop --resume " + session;
        var start = Shell(command);
        (start.UseShellExecute, start.CreateNoWindow) = (false, true);
        start.RedirectStandardOutput = start.RedirectStandardError = start.RedirectStandardInput = true;
        start.WorkingDirectory = Directory.Exists(folder) ? folder : Home;
        // cmd would otherwise look for a "claude" in the project's folder first.
        start.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        try {
            using var process = Process.Start(start);
            if (process is null) return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var errors = process.StandardError.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                // It says so when it opened one. Anything else, such as an older version, didn't.
                if (process.ExitCode == 0 && (await output.ConfigureAwait(false) + await errors.ConfigureAwait(false)).Contains("Opening session", StringComparison.OrdinalIgnoreCase)) return true;
                DeskLog.Write("Session not opened: claude ended with code " + process.ExitCode);
            } catch (OperationCanceledException) {
                process.Kill(entireProcessTree: true);
                token.ThrowIfCancellationRequested();
                DeskLog.Write("Session not opened: claude didn't answer in time");
            }
        } catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException) { DeskLog.Write("Session not opened: " + error.Message); }
        return false;
    }

    /// <summary>Whether a path from a log is a folder on this PC. A network path isn't, and is never touched.</summary>
    public static bool IsFolder(string? path) => path is not null && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.StartsWith("//", StringComparison.Ordinal) && Directory.Exists(path);

    // The separator at the end keeps Windows from starting a program of the same name beside the folder.
    public bool OpenFolder(string folder) => IsFolder(folder) && Start(OperatingSystem.IsWindows() ? new ProcessStartInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar) { UseShellExecute = true }
        : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xdg-open") { ArgumentList = { folder } });

    public bool SignIn(string provider) {
        if (SignInCommand(provider) is not { } command) return false;
        // A window that stays open, so the result can be read.
        if (OperatingSystem.IsWindows()) return Start(new ProcessStartInfo("cmd.exe", "/k " + command) { UseShellExecute = true, WorkingDirectory = Home });
        return OperatingSystem.IsMacOS() && Start(new ProcessStartInfo("/usr/bin/osascript") {
            ArgumentList = { "-e", "tell application \"Terminal\" to do script \"" + command + "\"", "-e", "tell application \"Terminal\" to activate" }
        });
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // A login shell elsewhere: an app started from the desktop doesn't have the terminal's search path.
    private static ProcessStartInfo Shell(string command) => OperatingSystem.IsWindows() ? new("cmd.exe", "/d /c " + command)
        : new(OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/sh") { ArgumentList = { "-lc", command } };

    private static bool Start(ProcessStartInfo start) {
        try { using var process = Process.Start(start); return true; }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { DeskLog.Write("Not started: " + error.Message); return false; }
    }
}
