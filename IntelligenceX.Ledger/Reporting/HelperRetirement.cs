using System.Text.Json;
using DBAClientX;
using IntelligenceX.OpenAI.Auth;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>Local operator attestation, pinned to one helper's accepted result. A title never grants archive authority.</summary>
internal sealed record HelperRetirement(Guid Thread, Guid Turn, Guid Requester, string AcceptedResult) {
    internal bool ValidFor(Guid thread, string turn) =>
        thread != Guid.Empty && Thread == thread && Requester != Guid.Empty && Requester != Thread &&
        Turn != Guid.Empty && Guid.TryParseExact(turn, "D", out var completed) && completed == Turn &&
        AcceptedResult is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(AcceptedResult[0]) &&
        AcceptedResult.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');

    // Older bridge threads have no native parent. Require the bridge's persisted creation record
    // in addition to the launcher's identity. An old title or an operator assertion alone is insufficient.
    internal bool Matches(string? threadSource, string? source, string? originator, string? parent) {
        if (parent is not null && (!Guid.TryParse(parent, out var attached) || attached != Requester)) return false;
        if (threadSource is null) return source == "vscode" && originator == "codex-bridge-metadata";
        if (threadSource != "subagent" || source is not { Length: > 0 and <= 4096 }) return false;
        using var native = JsonDocument.Parse(source);
        return native.RootElement is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("subagent", out var child) && child.ValueKind == JsonValueKind.Object &&
            child.TryGetProperty("thread_spawn", out var spawn) && spawn.ValueKind == JsonValueKind.Object &&
            spawn.TryGetProperty("parent_thread_id", out var id) && id.ValueKind == JsonValueKind.String &&
            id.TryGetGuid(out var actual) && actual == Requester;
    }

    internal async Task<bool> ConfirmAsync(string cwd, CancellationToken token, string? home = null, bool archived = false) {
        home ??= CodexAuthStore.ResolveCodexHome();
        var db = Path.Combine(home, "state_5.sqlite");
        try {
            using var sqlite = new SQLite { CommandTimeout = 5, BusyTimeoutMs = 5000, MaxRetryAttempts = 1 };
            var matches = await sqlite.QueryReadOnlyAsListAsync(db, """
                SELECT thread_source, source, originator, attached_thread_parent_id, cwd
                FROM threads WHERE id = @thread AND archived = @archived
                """, row => {
                    string? Text(int index) => row.IsDBNull(index) ? null : row.GetString(index);
                    return ArchiveCheckout.SamePath(Text(4), cwd) && Matches(Text(0), Text(1), Text(2), Text(3)) &&
                        (Text(0) == "subagent" || HasCreationRecord(home));
                }, new Dictionary<string, object?> { ["thread"] = Thread.ToString("D"), ["archived"] = archived ? 1 : 0 },
                cancellationToken: token).ConfigureAwait(false);
            return matches is [true];
        } catch (Exception error) when (error is System.Data.Common.DbException or JsonException or InvalidCastException) {
            throw new InvalidDataException("Local Codex helper creation evidence is unavailable.", error);
        }
    }

    private bool HasCreationRecord(string home) {
        var directory = Path.Combine(home, ".ix-helper-bindings");
        if (ArchiveCleanupStore.PathState(directory) != "directory-present") return false;
        var file = new FileInfo(Path.Combine(directory, Thread.ToString("D") + ".json"));
        if (!file.Exists || file.Length is <= 0 or > 4096 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        using var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("thread", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var thread) && thread == Thread &&
            root.TryGetProperty("requester", out var caller) && caller.ValueKind == JsonValueKind.String && caller.TryGetGuid(out var requester) &&
            requester == Requester;
    }
}
