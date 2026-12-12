using System.Diagnostics;
using System.Text.Json;

namespace IntelligenceX.Ledger.Mcp;

// A long-lived stdio process can outlive /clear. Require the same live native registration
// for every command, including reads. Never adopt the replacement session's identity.
internal sealed class ClaudeSessionRegistration {
    private readonly Lock _gate = new();
    private (int Pid, long Start)? _bound;

    internal void Verify(string profile, string session) {
        lock (_gate) {
            var directory = Path.Combine(profile, "sessions");
            var registrations = Directory.EnumerateFiles(directory, "*.json").Select(path => Match(path, session))
                .Where(entry => entry.HasValue).Take(2).ToArray();
            if (registrations.Length == 1 && (_bound == null || _bound == registrations[0])) {
                _bound = registrations[0];
                return;
            }
            throw new InvalidOperationException("Claude session registration unavailable or changed.");
        }
    }

    private static (int Pid, long Start)? Match(string path, string session) {
        try {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out var pid) || pid <= 0 ||
                new FileInfo(path).Length > 262144) return null;
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = json.RootElement;
            if (!root.TryGetProperty("pid", out var processId) || !processId.TryGetInt32(out var value) || value != pid ||
                !root.TryGetProperty("sessionId", out var id) ||
                !string.Equals(id.GetString(), session, StringComparison.OrdinalIgnoreCase)) return null;
            using var process = Process.GetProcessById(pid);
            var start = process.StartTime.ToUniversalTime();
            if (start > File.GetLastWriteTimeUtc(path).AddSeconds(2)) return null;
            if (root.TryGetProperty("startedAt", out var timestamp) &&
                (!timestamp.TryGetInt64(out var ms) || start > DateTimeOffset.FromUnixTimeMilliseconds(ms).AddSeconds(2).UtcDateTime))
                return null;
            return (pid, start.Ticks);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) {
            return null;
        }
    }
}
