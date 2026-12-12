using System.Globalization;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>Reads one local transcript on demand. No transcript path, raw record or parser error leaves this boundary.</summary>
internal static class SessionContextSource {
    private const int RecentBytes = 4 * 1024 * 1024;
    private const int FinalBytes = 32 * 1024 * 1024;
    private const int HeaderBytes = 512 * 1024;

    internal static Task<SessionContextResult> ReadAsync(SessionContextQuery query, CancellationToken token) =>
        ReadAsync(query, LocalRoots(query.Provider), token);

    private static IEnumerable<string> LocalRoots(string provider) {
        foreach (var root in LocalAgentWorkStateService.DiscoverNativeRoots(provider))
            if (root.SourceKind == UsageSourceKind.LocalLogs && root.ProviderId == provider)
                yield return root.Path;
    }

    internal static async Task<SessionContextResult> ReadAsync(SessionContextQuery query, IEnumerable<string> roots, CancellationToken token) {
        if (!query.Valid()) return new("invalid", []);
        token.ThrowIfCancellationRequested();
        try {
            var files = Candidates(query, roots, token).Take(2).ToArray();
            if (files.Length != 1) return new(files.Length == 0 ? "unavailable" : "ambiguous", []);
            var file = files[0];
            CheckPath(file);
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous);
            CheckPath(file);
            var length = stream.Length;
            var tailBytes = query.Mode == "final" ? FinalBytes : RecentBytes;
            if (length == 0) return new("empty", []);
            DateTimeOffset? started = null;
            if (query.Provider == "codex") {
                var header = new byte[Math.Min(length, HeaderBytes)];
                await stream.ReadExactlyAsync(header, token);
                var end = Array.IndexOf(header, (byte)'\n');
                if (end < 0 && length > header.Length) return new("unavailable", []);
                using var first = JsonDocument.Parse(header.AsMemory(0, end < 0 ? header.Length : end));
                if (!SessionContextProjection.IsHeader(first.RootElement, query.SessionId)) return new("unavailable", []);
                started = SessionContextProjection.Timestamp(first.RootElement);
                // A clipped prefix can hide replayed parent metadata.
                if (started == null && length > tailBytes) return new("unavailable", [], true);
            }
            var buffer = new byte[Math.Min(length, tailBytes)];
            stream.Position = length - buffer.Length;
            await stream.ReadExactlyAsync(buffer, token);
            return Project(query, buffer, length > buffer.Length, started, token);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or NotSupportedException or InvalidOperationException) {
            return new("unavailable", []);
        }
    }

    private static SessionContextResult Project(SessionContextQuery query, ReadOnlyMemory<byte> tail, bool cut, DateTimeOffset? started, CancellationToken token) {
        var projection = new SessionContextProjection(query, cut, started);
        // Discard the first fragment, even if it happens to contain a valid nested JSON object.
        if (cut) {
            var start = tail.Span.IndexOf((byte)'\n');
            if (start < 0) return new("unavailable", [], true);
            tail = tail[(start + 1)..];
        }
        while (!tail.IsEmpty) {
            token.ThrowIfCancellationRequested();
            var end = tail.Span.IndexOf((byte)'\n');
            var line = end < 0 ? tail : tail[..end];
            tail = end < 0 ? default : tail[(end + 1)..];
            if (line.IsEmpty) continue;
            try {
                using var record = JsonDocument.Parse(line);
                projection.Add(record.RootElement);
            } catch (JsonException) {
                // A concurrent append can leave a partial record. Never expose a raw fallback.
                projection.Truncated = true;
            }
        }
        return projection.Result();
    }

    private static IEnumerable<string> Candidates(SessionContextQuery query, IEnumerable<string> roots, CancellationToken token) {
        // Flat archives can hold many years of sessions. Count every directory entry, including misses.
        var remaining = 65_536;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var candidate in roots) {
            token.ThrowIfCancellationRequested();
            // Normalize extended drive paths before joining dated folders and detecting aliases.
            if (UsageTelemetryRootDiscoverySupport.IsNetworkPath(candidate)) continue;
            if (!ArchiveCleanupStore.TryNormalize(candidate, out var root)) throw new InvalidDataException();
            if (!seen.Add(root)) continue;
            if (--remaining < 0) throw new InvalidDataException();
            if (!Present(root)) continue;
            if (query.Provider == "claude") {
                // Claude stores one file per session under the encoded project, alongside separate subagent trees.
                foreach (var project in Directory.EnumerateFileSystemEntries(root)) {
                    token.ThrowIfCancellationRequested();
                    if (--remaining < 0) throw new InvalidDataException();
                    if ((File.GetAttributes(project) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) continue;
                    var path = Path.Combine(project, query.SessionId + ".jsonl");
                    if (File.Exists(path)) yield return path;
                }
            } else {
                foreach (var folder in CodexFolders(root, Guid.Parse(query.SessionId))) {
                    if (!Present(folder)) continue;
                    foreach (var file in Directory.EnumerateFileSystemEntries(folder)) {
                        token.ThrowIfCancellationRequested();
                        if (--remaining < 0) throw new InvalidDataException();
                        var name = Path.GetFileName(file);
                        if (name.StartsWith("rollout-", StringComparison.Ordinal) &&
                            name.EndsWith("-" + query.SessionId + ".jsonl", StringComparison.Ordinal)) yield return file;
                    }
                }
            }
        }
    }

    private static IEnumerable<string> CodexFolders(string root, Guid id) {
        yield return Path.Combine(root, "archived_sessions");
        // Native UUIDv7 embeds UTC creation time. Rollout directories use the creating machine's local date.
        if (id.Version != 7) yield break;
        var date = DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(id.ToString("N")[..12], 16));
        for (var day = -1; day <= 1; day++)
            yield return Path.Combine(root, "sessions", date.AddDays(day).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture));
    }

    private static bool Present(string folder) => ArchiveCleanupStore.PathState(folder) switch {
        "directory-present" => true,
        "absent" => false,
        _ => throw new InvalidDataException()
    };

    private static void CheckPath(string file) {
        if (!Present(Path.GetDirectoryName(file)!) ||
            (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException();
    }
}
