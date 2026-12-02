using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntelligenceX.Ledger.Contracts;

public static partial class LedgerInbox {
    private const string WakeTrigger = "Ledger wake signal: use the due wake from the Ledger inbox for this turn. If the inbox is empty, stop.";

    /// <summary>Resolves the host's local, content-free signal for one native Claude session.</summary>
    public static string? WakeSignalPath(string stateDirectory, string session) =>
        Guid.TryParseExact(session, "D", out var id) && id != Guid.Empty
            ? Path.Combine(Path.GetFullPath(stateDirectory), "claude-wakes", id.ToString("D") + ".signal")
            : null;

    private static async Task WatchWakesAsync(string stateDirectory, string session, string eventName, TextWriter output, CancellationToken token) {
        if (WakeSignalPath(stateDirectory, session) is not { } path) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) {
            try { using var created = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read); }
            catch (IOException) when (File.Exists(path)) { }
        }
        var settings = new JsonObject {
            ["hookSpecificOutput"] = new JsonObject {
                ["hookEventName"] = eventName,
                ["watchPaths"] = new JsonArray(path)
            }
        };
        await output.WriteLineAsync(settings.ToJsonString().AsMemory(), token).ConfigureAwait(false);
    }

    private static bool IsWakeSignal(string stateDirectory, string session, JsonElement hook) =>
        WakeSignalPath(stateDirectory, session) is { } expected && hook.TryGetProperty("file_path", out var file) &&
        file.ValueKind == JsonValueKind.String && file.GetString() is { } actual && Path.IsPathFullyQualified(actual) &&
        string.Equals(Path.GetFullPath(actual), expected,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static async Task<int> RequestWakeTurnAsync(string machine, string coordination, string state, string session,
        TextWriter output, CancellationToken token) {
        // A notification to a closing client can be lost. Keep the wake due until Claude enters UserPromptSubmit.
        using var lookups = CancellationTokenSource.CreateLinkedTokenSource(token);
        lookups.CancelAfter(CollectBudget - WakeReserve);
        var shared = HasWakeAsync(() => CoordinationClientSettings.Load(coordination), machine, session, lookups.Token);
        var local = HasWakeAsync(() => LocalHostSettings(coordination, state, machine), machine, session, lookups.Token);
        var first = await Task.WhenAny(shared, local).ConfigureAwait(false);
        if (!await first.ConfigureAwait(false) && !await (first == shared ? local : shared).ConfigureAwait(false)) return 0;
        await lookups.CancelAsync().ConfigureAwait(false);
        await output.WriteLineAsync(WakeTrigger.AsMemory(), token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
        return 2;
    }

    private static async Task<bool> HasWakeAsync(Func<CoordinationClientSettings?> load, string machine, string session, CancellationToken token) {
        try {
            if (load() is not { } config) return false;
            using var ledger = LedgerReadClient.ForCoordination(config);
            long after = 0;
            for (var page = 0; page < 8; page++) {
                var due = await ledger.WakesAsync(token, after, session).ConfigureAwait(false);
                if (due.Items.Any(item => item.MachineId == machine && item.Provider == "claude" && item.MatchesSession(session))) return true;
                if (due.NextOrder is not { } next) break;
                after = next;
            }
        } catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidDataException or
            CoordinationCommandRejectedException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
        return false;
    }
}
