using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Place new helpers first without waking a thread or replaying a creation call.</summary>
internal static class CodexHelperSection {
    private const string Section = "Auto-routed";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static async Task RouteAsync(Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> call,
        bool live, string threadId, string title, CancellationToken token) {
        try {
            await call("thread/name/set", new JsonObject { ["threadId"] = threadId, ["name"] = "Auto: " + title }, Timeout, token)
                .ConfigureAwait(false);
            await Gate.WaitAsync(token).ConfigureAwait(false);
            try {
                var section = await FindOrCreateAsync(call, token).ConfigureAwait(false);
                var move = new JsonObject { ["threadId"] = threadId, ["sectionId"] = section };
                try {
                    var first = await call("thread/list", new JsonObject {
                        ["archived"] = false, ["sectionId"] = section, ["useStateDbOnly"] = true, ["modelProviders"] = new JsonArray(),
                        ["limit"] = 1, ["sortKey"] = "section_position", ["sortDirection"] = "asc"
                    }, Timeout, token).ConfigureAwait(false);
                    if (first.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 &&
                        DeferredCodexArchive.Field(data[0], "id") is { Length: > 0 } id && id != threadId)
                        move["beforeThreadId"] = id;
                } catch (Exception error) when (error is CodexRpcException or TimeoutException) {
                    // This lookup is read-only. Placement can proceed without a position.
                }
                try {
                    await call("thread/section/move", move, Timeout, token).ConfigureAwait(false);
                } catch (CodexRpcException error) when (error.Code == -32602 && move.ContainsKey("beforeThreadId")) {
                    // The previous first thread could have left the section. Only retry a rejected position.
                    move.Remove("beforeThreadId");
                    await call("thread/section/move", move, Timeout, token).ConfigureAwait(false);
                }
                AgentService.Log(live ? "codex-helper-section-live" : "codex-helper-section-persisted", threadId);
            } finally { Gate.Release(); }
        } catch (Exception error) when (error is IOException or TimeoutException or KeyNotFoundException or
            InvalidOperationException or JsonException or InvalidDataException or OperationCanceledException or
            System.Net.WebSockets.WebSocketException) {
            // Metadata is optional. Do not lose the ID of an existing thread if the sidebar isn't ready.
            AgentService.Log("codex-helper-section-unconfirmed", threadId);
        }
    }

    private static async Task<string> FindOrCreateAsync(Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> call,
        CancellationToken token) {
        var args = new JsonObject { ["limit"] = 200 };
        var cursors = new HashSet<string>();
        while (true) {
            var result = await call("threadSection/list", args, Timeout, token).ConfigureAwait(false);
            var sections = result.TryGetProperty("data", out var data) ? data : result.GetProperty("sections");
            foreach (var section in sections.EnumerateArray())
                if (DeferredCodexArchive.Field(section, "name") == Section)
                    return DeferredCodexArchive.Field(section, "id") ?? throw new InvalidDataException("Section has no identity.");
            if (!result.TryGetProperty("nextCursor", out var next) || next.ValueKind == JsonValueKind.Null) break;
            if (next.GetString() is not { Length: > 0 } cursor || !cursors.Add(cursor) || cursors.Count >= 12)
                throw new InvalidDataException("Section inventory is incomplete.");
            args["cursor"] = cursor;
        }
        var created = await call("threadSection/create", new JsonObject { ["name"] = Section }, Timeout, token).ConfigureAwait(false);
        return DeferredCodexArchive.Field(created.TryGetProperty("section", out var named) ? named : created, "id")
            ?? throw new InvalidDataException("Created section has no identity.");
    }
}
