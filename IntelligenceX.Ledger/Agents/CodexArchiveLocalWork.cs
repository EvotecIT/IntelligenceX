using System.Text;
using System.Text.Json;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Read-only protection for work that was registered before Ledger wakes.</summary>
internal static class CodexArchiveLocalWork {
    internal static async Task<string?> HoldAsync(string home, Guid thread, CancellationToken token) {
        var automations = Path.Combine(home, "automations");
        var directory = ArchiveCleanupStore.PathState(automations);
        if (directory == "directory-present") {
            foreach (var registration in Directory.EnumerateDirectories(automations).Take(513).Select((path, i) => (path, i))) {
                token.ThrowIfCancellationRequested();
                if (registration.i >= 512 || ArchiveCleanupStore.PathState(registration.path) != "directory-present")
                    return "local-automation-status-unavailable";
                var text = await ReadAsync(Path.Combine(registration.path, "automation.toml"), 128 * 1024, token).ConfigureAwait(false);
                // Codex writes target IDs as literal UUIDs. Err toward preserving a schedule that mentions the chat.
                if (text?.Contains(thread.ToString("D"), StringComparison.OrdinalIgnoreCase) == true)
                    return "waiting-for-automation";
            }
        } else if (directory != "absent") return "local-automation-status-unavailable";

        var queue = Path.Combine(home, "codex-bridge", "wakes");
        var wakeDirectory = ArchiveCleanupStore.PathState(queue);
        if (wakeDirectory == "absent") return null;
        if (wakeDirectory != "directory-present") return "local-wake-status-unavailable";
        var json = await ReadAsync(Path.Combine(queue, "queue.json"), 8 * 1024 * 1024, token).ConfigureAwait(false);
        if (json is null) return null;
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(json); }
        catch (JsonException) { return "local-wake-status-unavailable"; }
        using var document = parsed;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1 ||
            !root.TryGetProperty("requests", out var requests) || requests.ValueKind != JsonValueKind.Array ||
            requests.GetArrayLength() > 512) return "local-wake-status-unavailable";
        foreach (var request in requests.EnumerateArray()) {
            if (!TryThread(request, out var exact) || !request.TryGetProperty("state", out var state) ||
                state.ValueKind != JsonValueKind.String) return "local-wake-status-unavailable";
            if (exact == thread && state.GetString() is not ("delivered" or "expired" or "superseded" or "cancelled"))
                return "waiting-for-local-wake";
        }
        if (!root.TryGetProperty("archiveHolds", out var holds)) return null;
        if (holds.ValueKind != JsonValueKind.Array || holds.GetArrayLength() > 512) return "local-wake-status-unavailable";
        foreach (var hold in holds.EnumerateArray()) {
            if (!TryThread(hold, out var exact)) return "local-wake-status-unavailable";
            if (exact == thread) return "waiting-for-local-wake";
        }
        return null;
    }

    private static bool TryThread(JsonElement record, out Guid id) {
        id = default;
        return record.ValueKind == JsonValueKind.Object && record.TryGetProperty("threadId", out var thread) &&
            thread.ValueKind == JsonValueKind.String && thread.TryGetGuid(out id) && id != Guid.Empty;
    }

    private static async Task<string?> ReadAsync(string path, int maximumBytes, CancellationToken token) {
        try {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("A local Codex registration path is not a regular file.");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > maximumBytes) throw new InvalidDataException("Local Codex registration exceeds the observation bound.");
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Local Codex registration changed during observation.");
            return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return null;
        }
    }
}
