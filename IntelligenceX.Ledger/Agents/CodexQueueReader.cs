using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

internal static class CodexQueueReader {
    private const int PageSize = 25;
    private const int MaximumPages = CodexQueueStatus.MaximumPending / PageSize;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(4);

    internal static async Task<int> PrintAsync(Guid threadId) {
        var snapshot = await ReadAsync([threadId], CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new { threadId, nativeQueue = snapshot[threadId] }, LedgerJson.Options));
        return 0;
    }

    internal static async Task<Dictionary<Guid, CodexQueueStatus>> ReadAsync(Guid[] ids, CancellationToken token) {
        var snapshot = new Dictionary<Guid, CodexQueueStatus>();
        if (ids.Length == 0) return snapshot;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        var executable = CodexCli.Resolve("codex");
        try {
            await using var server = await CodexAppServer.OpenAsync(executable, null, budget.Token).ConfigureAwait(false);
            await ReadAvailableAsync(server, ids, snapshot, budget.Token).ConfigureAwait(false);
        } catch (CodexRpcException error) when (error.Code == -32601) {
            // The managed daemon can be older than the bundled CLI. The private
            // reader uses the same local queue store and does not resume a chat.
            try {
                await using var local = await CodexAppServer.OpenPrivateAsync(executable, budget.Token).ConfigureAwait(false);
                await ReadAvailableAsync(local, ids, snapshot, budget.Token).ConfigureAwait(false);
            } catch (CodexRpcException unavailable) when (unavailable.Code == -32601) {
                foreach (var id in ids) snapshot.TryAdd(id, Unknown("unsupported"));
            } catch (Exception failure) when (!token.IsCancellationRequested && Unavailable(failure)) { }
        } catch (Exception failure) when (!token.IsCancellationRequested && Unavailable(failure)) { }
        foreach (var id in ids) snapshot.TryAdd(id, Unknown("unavailable"));
        return snapshot;
    }

    private static async Task ReadAvailableAsync(CodexAppServer server, Guid[] ids,
        Dictionary<Guid, CodexQueueStatus> snapshot, CancellationToken token) {
        foreach (var id in ids.Where(id => !snapshot.ContainsKey(id))) {
            token.ThrowIfCancellationRequested();
            try { snapshot[id] = await ReadOneAsync(server.CallAsync, id, token).ConfigureAwait(false); }
            catch (CodexRpcException error) when (error.Code != -32601) { snapshot[id] = Unknown("unavailable"); }
            catch (TimeoutException) { snapshot[id] = Unknown("unavailable"); }
        }
    }

    /// <summary>A scheduled wake may queue only against a complete empty native queue.</summary>
    internal static async Task<string?> WakeHoldAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, Guid id, CancellationToken token) {
        try {
            var queue = await ReadOneAsync(request, id, token).ConfigureAwait(false);
            if (queue.Pending > 0) return "codex-background-queue-busy";
            if (queue is { State: "known", Complete: true, Pending: 0 }) return null;
        } catch (Exception error) when (!token.IsCancellationRequested && Unavailable(error)) { }
        return "codex-background-queue-unavailable";
    }

    private static bool Unavailable(Exception error) => error is IOException or TimeoutException or OperationCanceledException or
        InvalidOperationException or System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException;

    private static CodexQueueStatus Unknown(string state) => new(state, null, false, DateTimeOffset.UtcNow);

    internal static async Task<CodexQueueStatus> ReadOneAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, Guid id, CancellationToken token,
        Action<string>? observeText = null) {
        var observed = DateTimeOffset.UtcNow;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var pending = 0;
        for (var page = 0; page < MaximumPages; page++) {
            var result = await request("thread/queue/list", new JsonObject {
                ["threadId"] = id.ToString("D"), ["limit"] = PageSize, ["cursor"] = cursor
            }, CallTimeout, token).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > PageSize ||
                !result.TryGetProperty("nextCursor", out var next)) return Unknown("unavailable");
            if (next.ValueKind != JsonValueKind.Null && (next.ValueKind != JsonValueKind.String ||
                next.GetString() is not { Length: > 0 } key || !cursors.Add(key) || data.GetArrayLength() == 0))
                return Unknown("unavailable");
            if (observeText is not null) {
                foreach (var item in data.EnumerateArray()) {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("input", out var input) &&
                        input.ValueKind == JsonValueKind.Array && input.GetArrayLength() == 1 &&
                        input[0].ValueKind == JsonValueKind.Object && input[0].TryGetProperty("type", out var kind) &&
                        kind.ValueKind == JsonValueKind.String && kind.GetString() == "text" &&
                        input[0].TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        observeText(text.GetString()!);
                }
            }
            pending += data.GetArrayLength();
            if (next.ValueKind == JsonValueKind.Null) return new("known", pending, true, observed);
            cursor = next.GetString();
        }
        return new("known", pending, false, observed);
    }
}
