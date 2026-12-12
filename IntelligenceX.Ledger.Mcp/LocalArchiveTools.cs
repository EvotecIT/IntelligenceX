using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Compact status only. The local queue contains checkout paths and receipts that never leave the machine.</summary>
[McpServerToolType]
public sealed class LocalArchiveTools {
    public sealed record Status(Guid Thread, string State, Guid? RequestId = null, DateTimeOffset? RetryAtUtc = null,
        DateTimeOffset? ArchivedAtUtc = null, bool Helper = false);

    [McpServerTool(Name = "archive_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the local default Ledger spool for one exact deferred Codex archive. This is a queue receipt, not current native archive state. Use the owning machine's CLI for custom spools. No archive or deletion authority.")]
    public Status ArchiveStatus(Guid thread) {
        var root = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntelligenceX", "Ledger")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "intelligencex-ledger");
        return Read(Path.Combine(root, "spool"), thread);
    }

    internal static Status Read(string spool, Guid thread) {
        if (thread == Guid.Empty || !Path.IsPathFullyQualified(spool) || !Directory.Exists(spool)) return new(thread, "unavailable");
        var file = Path.Combine(spool, "deferred-archives", thread.ToString("D") + ".json");
        try {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) return new(thread, "unavailable");
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 256 * 1024) return new(thread, "unavailable");
            using var json = JsonDocument.Parse(stream);
            var job = json.RootElement;
            if (job.GetProperty("target").GetProperty("threadId").GetGuid() != thread ||
                job.GetProperty("state").GetString() is not { Length: > 0 and <= 72 } state ||
                !state.All(c => char.IsAsciiLetterLower(c) || c == '-')) return new(thread, "unavailable");
            DateTimeOffset? Timestamp(string key) => job.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetDateTimeOffset() : null;
            return new(thread, state, job.GetProperty("requestId").GetGuid(), Timestamp("retryAtUtc"), Timestamp("archivedAtUtc"),
                job.TryGetProperty("helper", out var helper) && helper.ValueKind == JsonValueKind.Object);
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            return new(thread, "not-registered");
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException) {
            return new(thread, "unavailable");
        }
    }
}
