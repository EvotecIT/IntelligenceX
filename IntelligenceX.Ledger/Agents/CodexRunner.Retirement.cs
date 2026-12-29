using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.OpenAI.Auth;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class CodexRunner {
    /// <summary>Observe an existing archive only. Never resume or archive a changed chat for a disposal.</summary>
    internal async Task<string?> ApprovedArchiveAsync(Guid thread, string workspace, string checkpoint,
        DateTimeOffset approved, CancellationToken token) {
        var home = CodexAuthStore.ResolveCodexHome();
        if (thread == Guid.Empty && !Directory.Exists(home)) return "";
        if (thread != Guid.Empty && await CodexArchiveLocalWork.HoldAsync(home, thread, token).ConfigureAwait(false) != null)
            throw new InvalidDataException(AgentService.HelperInputPending);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try {
            await using var native = await CodexAppServer.OpenPrivateAsync(Executable, deadline.Token).ConfigureAwait(false);
            return await ApprovedArchiveAsync(native.CallAsync, thread, workspace, checkpoint, approved, deadline.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            return null;
        }
    }

    internal static async Task<string?> ApprovedArchiveAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, Guid thread, string workspace,
        string checkpoint, DateTimeOffset approved, CancellationToken token) {
        if (!ArchiveCleanupStore.TryNormalize(workspace, out var checkout)) return null;
        var id = thread.ToString("D");
        var attempt = new DeferredArchiveAttempt(token, () => { }, () => { });
        async Task<bool> UsesWorkspace(JsonElement other) =>
            DeferredCodexArchive.Field(other, "id") == id || DeferredCodexArchive.UsesCheckout(other, thread, checkout) ||
            await DeferredCodexArchive.HasNativeWorktreeAsync(request, Guid.Parse(DeferredCodexArchive.Field(other, "id")!),
                checkout, true, attempt).ConfigureAwait(false);
        // Codex requires a search term for attached threads. Keep the unfiltered live listing as well.
        if (await DeferredCodexArchive.FindThreadAsync(request, new JsonObject { ["archived"] = false },
                UsesWorkspace, token).ConfigureAwait(false) ||
            await DeferredCodexArchive.FindThreadAsync(request, new JsonObject { ["archived"] = false,
                ["includeAttachedThreads"] = true, ["searchTerm"] = Path.GetFileName(checkout) },
                UsesWorkspace, token).ConfigureAwait(false)) return null;
        if (thread == Guid.Empty) return ""; // A Claude workspace can still be in use by a Codex session.
        try {
            if (await CodexQueueReader.ReadOneAsync(request, thread, token).ConfigureAwait(false) is not
                { State: "known", Complete: true, Pending: 0 }) throw new InvalidDataException(AgentService.HelperInputPending);
        } catch (CodexRpcException error) when (error.Code == -32600 &&
            error.Message.Contains($"session {id} is archived", StringComparison.OrdinalIgnoreCase)) {
            // Some versions refuse queue/list for an archived session. Never restore it to inspect a queue.
            // Still require two independent pinned archive observations below.
        }
        var turn = await DeferredCodexArchive.LatestTurnAsync(request, new JsonObject { ["threadId"] = id }, token).ConfigureAwait(false);
        var pin = checkpoint;
        if (turn.ValueKind != JsonValueKind.Undefined) {
            if (DeferredCodexArchive.Field(turn, "id") is not { Length: > 0 } latest ||
                DeferredCodexArchive.Field(turn, "status") is not ("completed" or "failed" or "interrupted") ||
                !turn.TryGetProperty("completedAt", out var at) || at.ValueKind != JsonValueKind.Number ||
                !at.TryGetInt64(out var ended) || ended <= 0) return null;
            // Codex reports whole seconds. A turn ending in the approval second has ambiguous ordering.
            if (ended >= approved.ToUnixTimeSeconds()) throw new InvalidDataException("workspace-changed-after-approval");
            pin = latest;
        } else if (checkpoint != "") return null;
        return await ArchivedHelperEndedAsync(request, thread, workspace, token, pin).ConfigureAwait(false) ? pin : null;
    }
}
