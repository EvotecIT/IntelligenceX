using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Ledger.Agents;

internal enum CodexDeliveryMode { Existing, Now, Queue, WakeAfterTurn }

internal sealed class CodexDeliveryRefusedException(string reason) : IOException(reason);

/// <summary>Tokens for one turn, summed from the app server's per-response usage updates.</summary>
internal sealed record TurnTokens(long Input, long CachedInput, long Output, long Total) {
    public static TurnTokens None { get; } = new(0, 0, 0, 0);
    public TurnTokens Add(TurnTokens other) => new(Input + other.Input, CachedInput + other.CachedInput, Output + other.Output, Total + other.Total);
    public TurnTokens Add(JsonElement breakdown) => new(Input + Long(breakdown, "inputTokens"),
        CachedInput + Long(breakdown, "cachedInputTokens"), Output + Long(breakdown, "outputTokens"), Total + Long(breakdown, "totalTokens"));
    private static long Long(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var number) && number.TryGetInt64(out var result) ? result : 0;
}

/// <summary>A turn that outlived its limit and could not be confirmed stopped; it stays subject to reconciliation.</summary>
internal sealed class TurnStillRunningException(string message) : InvalidOperationException(message);

/// <summary>How one turn ended. Status is the app server's turn status (completed, failed, interrupted) or timed-out.</summary>
internal sealed record TurnOutcome(string TurnId, string Status, string? FinalText, TurnTokens Tokens, string Model, string? Error) {
    /// <summary>The account ran out of Codex usage: nothing about the task failed, so the turn is retried once it passes.</summary>
    public bool UsageLimited => Error?.StartsWith(CodexRunner.UsageLimitPrefix, StringComparison.Ordinal) == true;

    /// <summary>A native login failure, distinct from errors reported by tools within an otherwise successful turn.</summary>
    public bool RefreshFailed =>
        Status == "failed" && IsRefreshError(Error) ||
        Status == "rejected" && Error is { } rejected && rejected.StartsWith(StartRejectedPrefix, StringComparison.Ordinal) &&
            IsRefreshError(rejected[StartRejectedPrefix.Length..]);

    internal const string StartRejectedPrefix = "turn/start rejected: ";

    private static bool IsRefreshError(string? error) =>
        error?.StartsWith("Your access token could not be refreshed", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>How a message reached a Codex thread: a new turn, or input steered into the turn already running.</summary>
internal sealed record CodexDelivery(string Route, string TurnId, string Model);

/// <summary>Helper threads and deliveries through the Codex app server. Completion comes from turn/completed
/// notifications; a lost connection is reconnected and the turn read once, never polled.</summary>
internal sealed partial class CodexRunner(string executable, string? controlSocket) {
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The desktop app's CLI when it is installed (see <see cref="CodexCli"/>), otherwise the configured one.</summary>
    private string Executable => CodexCli.Resolve(executable);

    public Task<CodexAppServer> OpenAsync(CancellationToken token) => CodexAppServer.OpenAsync(Executable, controlSocket, token);

    public async Task<string> StartThreadAsync(string cwd, string? model, string title, CancellationToken token, bool readOnly = false) {
        await using var server = await OpenAsync(token).ConfigureAwait(false);
        var parameters = new JsonObject { ["cwd"] = cwd, ["ephemeral"] = false, ["approvalPolicy"] = "never", ["config"] = HelperConfig() };
        if (readOnly) await RestrictReviewAsync(server, parameters, cwd, token).ConfigureAwait(false);
        if (model is not null) parameters["model"] = model;
        var started = await server.CallAsync("thread/start", parameters, CallTimeout, token).ConfigureAwait(false);
        var id = started.GetProperty("thread").GetProperty("id").GetString() ?? throw new InvalidDataException("thread/start returned no id.");
        await NameAsync(server, id, title, token).ConfigureAwait(false);
        return id;
    }

    /// <summary>Starts a new thread holding a copy of an earlier thread's conversation, in a new working directory, so a
    /// follow-up keeps its context while the earlier thread stays as it was. Codex refuses to fork an archived thread, and a
    /// finished helper's thread is archived when it retires, so that one is unarchived for the fork and archived again.</summary>
    public async Task<string> ForkThreadAsync(string sourceThreadId, string cwd, string? model, string title, CancellationToken token) {
        await using var server = await OpenAsync(token).ConfigureAwait(false);
        var parameters = new JsonObject { ["threadId"] = sourceThreadId, ["cwd"] = cwd, ["ephemeral"] = false,
            ["approvalPolicy"] = "never", ["excludeTurns"] = true, ["config"] = HelperConfig() };
        if (model is not null) parameters["model"] = model;
        JsonElement forked;
        try {
            forked = await server.CallAsync("thread/fork", parameters, CallTimeout, token).ConfigureAwait(false);
        } catch (CodexRpcException error) when (error.Message.Contains("is archived", StringComparison.OrdinalIgnoreCase)) {
            // The unarchive is inside the protected region: even a timed-out unarchive may have happened, so the source is
            // archived again either way. A failed re-archive is logged and never discards a fork that succeeded.
            try {
                await server.CallAsync("thread/unarchive", new JsonObject { ["threadId"] = sourceThreadId }, CallTimeout, token).ConfigureAwait(false);
                forked = await server.CallAsync("thread/fork", parameters, CallTimeout, token).ConfigureAwait(false);
            } finally {
                try {
                    await server.CallAsync("thread/archive", new JsonObject { ["threadId"] = sourceThreadId }, CallTimeout, CancellationToken.None).ConfigureAwait(false);
                } catch (Exception archive) when (archive is CodexRpcException or IOException or TimeoutException or InvalidOperationException) {
                    AgentService.Log("fork-source-not-rearchived", sourceThreadId + " " + archive.Message);
                }
            }
        }
        var id = forked.GetProperty("thread").GetProperty("id").GetString() ?? throw new InvalidDataException("thread/fork returned no id.");
        await NameAsync(server, id, title, token).ConfigureAwait(false);
        return id;
    }

    /// <summary>Gives a helper thread the routed-worker title and section the Codex app and the Ledger recognise.</summary>
    private static async Task NameAsync(CodexAppServer server, string threadId, string title, CancellationToken token) {
        await CodexHelperSection.RouteAsync(server.CallAsync, server.Live, threadId, title, token).ConfigureAwait(false);
    }

    /// <summary>Starts one helper turn and waits for its completion notification, up to the policy's turn limit. A turn
    /// that outlives the limit is interrupted. Usage is summed from token-usage notifications for this turn.
    /// <paramref name="submitting"/> records the thread's turn count before turn/start; when an earlier call recorded one
    /// (<paramref name="knownTurns"/>) and the thread has more turns now, that submission was accepted and its turn is
    /// followed instead of submitting the input again.</summary>
    public async Task<TurnOutcome> RunTurnAsync(string threadId, string cwd, string text, JsonObject? outputSchema, string? model,
        string? effort, TimeSpan limit, int? knownTurns, Func<int, Task> submitting, Func<string, Task> started, TurnWatch watch,
        CancellationToken token, bool readOnly = false) {
        var server = await OpenAsync(token).ConfigureAwait(false);
        try {
            server.Notification += watch.Observe;
            var resumed = await ResumeAsync(server, threadId, cwd, helper: true, token, readOnly).ConfigureAwait(false);
            var turns = await TurnIdsAsync(server, threadId, knownTurns.HasValue, token).ConfigureAwait(false);
            string turnId;
            if (knownTurns is { } known && turns.Count > known) turnId = turns[known];
            else {
                await submitting(turns.Count).ConfigureAwait(false);
                var parameters = new JsonObject { ["threadId"] = threadId, ["input"] = Input(text), ["approvalPolicy"] = "never" };
                if (readOnly) parameters["sandboxPolicy"] = new JsonObject { ["type"] = "readOnly", ["networkAccess"] = false };
                if (model is not null) parameters["model"] = model;
                if (effort is not null) parameters["effort"] = effort;
                if (outputSchema is not null) parameters["outputSchema"] = outputSchema.DeepClone();
                // A turn left running (one that passed its limit, or was copied into a fork while still active) makes Codex
                // refuse a new turn with a different output schema. It is stopped first, and a refusal for that reason waits
                // for it to settle and tries again, instead of failing the helper.
                var settleBy = DateTimeOffset.UtcNow + SettleTimeout;
                await SettleActiveTurnsAsync(server, threadId, settleBy, token).ConfigureAwait(false);
                JsonElement response;
                try { response = await StartTurnAsync(server, threadId, parameters, settleBy, token).ConfigureAwait(false); }
                catch (CodexRpcException error) {
                    // The app server refused the turn (for example a model or effort it doesn't offer), so nothing started.
                    // The caller sends the same input again a bounded number of times, then publishes a failure result.
                    return new("", "rejected", null, TurnTokens.None, model ?? resumed, TurnOutcome.StartRejectedPrefix + error.Message);
                }
                turnId = response.GetProperty("turn").GetProperty("id").GetString() ?? throw new InvalidDataException("turn/start returned no id.");
            }
            watch.Follow(turnId);
            await started(turnId).ConfigureAwait(false);
            return await AwaitTurnAsync(server, watch, cwd, model ?? resumed, limit, token, reconnect: async () => {
                server.Notification -= watch.Observe;
                await server.DisposeAsync().ConfigureAwait(false);
                server = await OpenAsync(token).ConfigureAwait(false);
                server.Notification += watch.Observe;
                await ResumeAsync(server, threadId, cwd, helper: true, token, readOnly).ConfigureAwait(false);
                return server;
            }).ConfigureAwait(false);
        } finally {
            server.Notification -= watch.Observe;
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Follows a turn that was started before this process restarted.</summary>
    public async Task<TurnOutcome> FollowTurnAsync(string threadId, string turnId, string cwd, TimeSpan limit, TurnWatch watch,
        CancellationToken token, bool readOnly = false) {
        watch.Follow(turnId);
        var server = await OpenAsync(token).ConfigureAwait(false);
        try {
            server.Notification += watch.Observe;
            var model = await ResumeAsync(server, threadId, cwd, helper: true, token, readOnly).ConfigureAwait(false);
            return await AwaitTurnAsync(server, watch, cwd, model, limit, token, reconnect: async () => {
                server.Notification -= watch.Observe;
                await server.DisposeAsync().ConfigureAwait(false);
                server = await OpenAsync(token).ConfigureAwait(false);
                server.Notification += watch.Observe;
                await ResumeAsync(server, threadId, cwd, helper: true, token, readOnly).ConfigureAwait(false);
                return server;
            }).ConfigureAwait(false);
        } finally {
            server.Notification -= watch.Observe;
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Waits for the turn to end. It is stopped only when it has shown no activity for <paramref name="idle"/>:
    /// a long, busy turn (a multi-hour build or release) runs to its end, and only a turn that has gone quiet is freed.</summary>
    private static async Task<TurnOutcome> AwaitTurnAsync(CodexAppServer server, TurnWatch watch, string cwd, string model,
        TimeSpan idle, CancellationToken token, Func<Task<CodexAppServer>> reconnect) {
        while (true) {
            // The turn may have finished before this subscription; read it once, then wait for its notification.
            if (await ReadTurnAsync(server, watch.ThreadId, watch.TurnId!, token).ConfigureAwait(false) is { } finished && finished.Status != "inProgress")
                watch.Complete(finished.Status, finished.FinalText, finished.Error);
            var remaining = watch.LastActivityUtc + idle - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            var closed = WaitClosedAsync(server, token);
            var done = await Task.WhenAny(watch.Completed, closed, Task.Delay(remaining, token)).ConfigureAwait(false);
            if (done == watch.Completed) {
                var (status, text, error) = await watch.Completed.ConfigureAwait(false);
                return new(watch.TurnId!, status, text, watch.Tokens, model, error);
            }
            token.ThrowIfCancellationRequested();
            if (done == closed) { server = await reconnect().ConfigureAwait(false); continue; }
            // Activity during the wait moves the idle point on; only a turn quiet for the whole period is stopped.
            if (watch.LastActivityUtc + idle > DateTimeOffset.UtcNow) continue;
            break;
        }
        // A timed-out turn counts as ended only once it is seen stopped; otherwise a resume or terminal receipt could
        // overlap a turn the live daemon is still running.
        try {
            await server.CallAsync("turn/interrupt", new JsonObject { ["threadId"] = watch.ThreadId, ["turnId"] = watch.TurnId }, CallTimeout, token).ConfigureAwait(false);
        } catch (Exception error) when (error is IOException or TimeoutException) { }
        if (await Task.WhenAny(watch.Completed, Task.Delay(StopTimeout, token)).ConfigureAwait(false) != watch.Completed &&
            !await StoppedAsync(server, watch.ThreadId, watch.TurnId!, token).ConfigureAwait(false))
            throw new TurnStillRunningException("Turn " + watch.TurnId + " passed its limit and was not confirmed stopped.");
        return new(watch.TurnId!, "timed-out", watch.LastMessage, watch.Tokens, model, "turn-idle-limit-reached");
    }

    /// <summary>How long a new turn waits for an earlier one on the same thread to finish stopping.</summary>
    internal static readonly TimeSpan SettleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>True for Codex's refusal to start a turn because another one is still active on the thread.</summary>
    internal static bool ActiveTurnRefusal(CodexRpcException error) => error.Message.Contains("ActiveTurn", StringComparison.Ordinal);

    /// <summary>Interrupts every turn still in progress on the thread and waits, until <paramref name="deadline"/> (shared
    /// with the start retries, so the whole wait stays within <see cref="SettleTimeout"/>), until none is. A turn that
    /// won't stop is left for turn/start to report.</summary>
    private static async Task SettleActiveTurnsAsync(CodexAppServer server, string threadId, DateTimeOffset deadline, CancellationToken token) {
        var interrupted = new HashSet<string>(StringComparer.Ordinal);
        while (true) {
            JsonElement read;
            if (Remaining(deadline, CallTimeout) <= TimeSpan.Zero) return;
            try { read = await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, Remaining(deadline, CallTimeout), token).ConfigureAwait(false); }
            catch (Exception error) when (error is CodexRpcException or TimeoutException) { return; }
            var active = read.GetProperty("thread").TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array
                ? turns.EnumerateArray().Where(turn => Status(turn) == "inProgress").Select(turn => turn.GetProperty("id").GetString()!).ToArray() : [];
            if (active.Length == 0 || DateTimeOffset.UtcNow > deadline) return;
            // A turn counts as interrupted only once Codex accepted the interrupt; a failed or timed-out one is tried again
            // on the next pass while time is left.
            foreach (var turnId in active.Where(id => !interrupted.Contains(id))) {
                try {
                    if (Remaining(deadline, CallTimeout) <= TimeSpan.Zero) break;
                    await server.CallAsync("turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId }, Remaining(deadline, CallTimeout), token).ConfigureAwait(false);
                    interrupted.Add(turnId);
                } catch (Exception error) when (error is CodexRpcException or TimeoutException) { }
            }
            await Task.Delay(Remaining(deadline, TimeSpan.FromSeconds(5)), token).ConfigureAwait(false);
        }
    }

    /// <summary>turn/start, retried while Codex still has another turn active on the thread, until the same
    /// <paramref name="deadline"/> the settling used. Any other refusal, or one past the deadline, is thrown.</summary>
    private static async Task<JsonElement> StartTurnAsync(CodexAppServer server, string threadId, JsonObject parameters,
        DateTimeOffset deadline, CancellationToken token) {
        var first = true;
        while (true) {
            // The first attempt gets the normal call timeout; a retry may only use the time left before the deadline.
            var timeout = first ? CallTimeout : Remaining(deadline, CallTimeout);
            first = false;
            try { return await server.CallAsync("turn/start", parameters, timeout, token).ConfigureAwait(false); }
            catch (CodexRpcException error) when (ActiveTurnRefusal(error) && DateTimeOffset.UtcNow < deadline) {
                AgentService.Log("helper-turn-waiting", threadId + " " + error.Message);
                await SettleActiveTurnsAsync(server, threadId, deadline, token).ConfigureAwait(false);
                var pause = Remaining(deadline, TimeSpan.FromSeconds(15));
                // Another attempt only when time is left after the pause for it to run.
                if (pause <= TimeSpan.Zero || Remaining(deadline, CallTimeout) <= pause) throw;
                await Task.Delay(pause, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The smaller of <paramref name="pause"/> and the time left until <paramref name="deadline"/>, never negative.</summary>
    internal static TimeSpan Remaining(DateTimeOffset deadline, TimeSpan pause) {
        var left = deadline - DateTimeOffset.UtcNow;
        return left <= TimeSpan.Zero ? TimeSpan.Zero : left < pause ? left : pause;
    }

    private static async Task<bool> StoppedAsync(CodexAppServer server, string threadId, string turnId, CancellationToken token) {
        try { return await ReadTurnAsync(server, threadId, turnId, token).ConfigureAwait(false) is { Status: not "inProgress" }; }
        catch (Exception error) when (error is IOException or TimeoutException) { return false; }
    }

    /// <summary>The thread's turn ids, oldest first. A failed read counts as no turns only for a fresh submission, or when
    /// Codex says the thread has no rollout yet (no turn was ever accepted); otherwise it could submit the input twice.</summary>
    private static async Task<List<string>> TurnIdsAsync(CodexAppServer server, string threadId, bool pending, CancellationToken token) {
        try {
            var read = await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, CallTimeout, token).ConfigureAwait(false);
            return read.GetProperty("thread").TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array
                ? turns.EnumerateArray().Select(turn => turn.GetProperty("id").GetString()!).ToList() : [];
        } catch (CodexRpcException error) when (!pending || error.Message.Contains("no rollout", StringComparison.OrdinalIgnoreCase)) { return []; }
    }

    private static async Task WaitClosedAsync(CodexAppServer server, CancellationToken token) {
        while (!server.Closed) await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
    }

    private static async Task<string> ResumeAsync(CodexAppServer server, string threadId, string cwd, bool helper, CancellationToken token,
        bool readOnly = false) {
        var parameters = new JsonObject {
            ["threadId"] = threadId, ["cwd"] = cwd, ["excludeTurns"] = true
        };
        if (helper) parameters["config"] = HelperConfig();
        if (readOnly) await RestrictReviewAsync(server, parameters, cwd, token).ConfigureAwait(false);
        var resumed = await server.CallAsync("thread/resume", parameters, CallTimeout, token).ConfigureAwait(false);
        return resumed.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString()! : "unknown";
    }

    /// <summary>Codex keeps starting turns for a chat with an active goal, also after the helper has answered. The Ledger
    /// decides when a helper continues, so its chats get no goal tools.</summary>
    internal static JsonObject HelperConfig() => new() { ["features"] = new JsonObject { ["goals"] = false } };

    private static async Task RestrictReviewAsync(CodexAppServer server, JsonObject parameters, string cwd, CancellationToken token) {
        var answer = await server.CallAsync("config/read", new JsonObject { ["cwd"] = cwd, ["includeLayers"] = false }, CallTimeout, token)
            .ConfigureAwait(false);
        if (!answer.TryGetProperty("config", out var config) || config.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The Codex review configuration could not be verified.");
        var disabledServers = new JsonObject();
        if (config.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind == JsonValueKind.Object)
            foreach (var endpoint in servers.EnumerateObject())
                disabledServers[endpoint.Name] = new JsonObject { ["enabled"] = false };
        parameters["approvalPolicy"] = "never";
        parameters["sandbox"] = "read-only";
        var restricted = HelperConfig();
        restricted["mcp_servers"] = disabledServers;
        restricted["features"]!["apps"] = false;
        restricted["features"]!["plugins"] = false;
        parameters["config"] = restricted;
    }

    private static async Task<(string Status, string? FinalText, string? Error)?> ReadTurnAsync(CodexAppServer server, string threadId,
        string turnId, CancellationToken token) {
        var read = await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, CallTimeout, token).ConfigureAwait(false);
        if (!read.TryGetProperty("thread", out var thread) || !thread.TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array) return null;
        foreach (var turn in turns.EnumerateArray()) {
            if (turn.GetProperty("id").GetString() != turnId) continue;
            return (Status(turn), FinalText(turn), Error(turn));
        }
        return null;
    }

    internal static string Status(JsonElement turn) => turn.TryGetProperty("status", out var status)
        ? status.ValueKind == JsonValueKind.String ? status.GetString()! : status.TryGetProperty("type", out var type) ? type.GetString()! : "unknown"
        : "unknown";

    /// <summary>How many user inputs across the turns are exactly <paramref name="text"/>.</summary>
    internal static int InputCount(JsonElement turns, string text) => turns.ValueKind != JsonValueKind.Array ? 0 :
        turns.EnumerateArray().Sum(turn => turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Count(item => item.TryGetProperty("type", out var type) && type.GetString() == "userMessage" &&
                item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array &&
                content.EnumerateArray().Any(part => part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String &&
                    string.Equals(value.GetString()?.Trim(), text.Trim(), StringComparison.Ordinal)))
            : 0);

    /// <summary>Reads the thread's latest turns, back to the one running at <paramref name="since"/>, without resuming or
    /// taking ownership of the thread.</summary>
    internal async Task<JsonElement> ReadTurnsAsync(string threadId, DateTimeOffset since, CancellationToken token) {
        // Confirmation only reads persisted turns in the same Codex home. Keep receipt collection
        // independent of a required helper endpoint, including during an outage after queue acceptance.
        await using var server = CodexAppServer.RequiredSocket(controlSocket) is not null
            ? await CodexAppServer.OpenPrivateAsync(Executable, token).ConfigureAwait(false)
            : await OpenAsync(token).ConfigureAwait(false);
        // The pickup match allows this much clock skew for receipts without the sender's own time.
        var from = since.AddSeconds(-LegacyClockSkewSeconds);
        var read = _turnReads.GetValueOrDefault(threadId);
        // A finished turn takes no more input, so a later check of the same chat only reads what is new. A turn still
        // running in the app reads as interrupted from here, so interrupted ones are read again.
        var turns = await RecentTurnsAsync(server.CallAsync, threadId, from, token,
            read.Since <= from.ToUnixTimeSeconds() ? read.Turns : null).ConfigureAwait(false);
        _turnReads[threadId] = (from.ToUnixTimeSeconds(), turns);
        return turns;
    }

    private readonly ConcurrentDictionary<string, (long Since, JsonElement? Turns)> _turnReads = new();

    private const long LegacyClockSkewSeconds = 5 * 60;

    /// <summary>The user inputs of the latest turns, newest first, ending with the first turn that started before
    /// <paramref name="since"/> (an input can be steered into it; start times are whole seconds, so one in the same second
    /// doesn't end the read). <paramref name="known"/> is an earlier read that reached at least as far back. Turns are read one at a time: a long chat's whole history can be larger than one
    /// app-server message may be, and the read would then fail on every attempt.</summary>
    internal static async Task<JsonElement> RecentTurnsAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, string threadId, DateTimeOffset since,
        CancellationToken token, JsonElement? known = null) {
        var turns = new List<JsonElement>();
        var earlier = known?.EnumerateArray().ToList() ?? [];
        string? cursor = null;
        while (true) {
            var page = await request("thread/turns/list", new JsonObject {
                ["threadId"] = threadId, ["limit"] = 1, ["sortDirection"] = "desc", ["itemsView"] = "full", ["cursor"] = cursor
            }, CallTimeout, token).ConfigureAwait(false);
            if (!page.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) break;
            var turn = data[0];
            var id = turn.TryGetProperty("id", out var value) ? value.GetString() : null;
            var at = id is null ? -1 : earlier.FindIndex(entry => entry.TryGetProperty("id", out var prior) && prior.GetString() == id &&
                Status(entry) is "completed" or "failed");
            if (at >= 0) {
                var last = earlier.FindIndex(at, entry => StartedBefore(entry, since));
                turns.AddRange(last < 0 ? earlier.Skip(at) : earlier.Skip(at).Take(last - at + 1));
                break;
            }
            turns.Add(UserInputs(turn));
            if (StartedBefore(turn, since)) break;
            if (!page.TryGetProperty("nextCursor", out var next) || next.ValueKind != JsonValueKind.String || next.GetString() == cursor) break;
            cursor = next.GetString();
        }
        return JsonSerializer.SerializeToElement(turns);
    }

    private static bool StartedBefore(JsonElement turn, DateTimeOffset since) => turn.TryGetProperty("startedAt", out var started) &&
        started.ValueKind == JsonValueKind.Number && started.TryGetInt64(out var at) && at < since.ToUnixTimeSeconds();

    /// <summary>The turn without its output, which can be megabytes and isn't needed to find an input.</summary>
    private static JsonElement UserInputs(JsonElement turn) => JsonSerializer.SerializeToElement(turn.EnumerateObject().ToDictionary(
        property => property.Name, property => property.Name == "items" && property.Value.ValueKind == JsonValueKind.Array
            ? JsonSerializer.SerializeToElement(property.Value.EnumerateArray().Where(item =>
                item.TryGetProperty("type", out var type) && type.GetString() == "userMessage"))
            : property.Value));

    /// <summary>Reads exact inputs from the local queue without resuming or taking ownership of the thread.</summary>
    internal async Task<HashSet<string>> ReadQueuedInputsAsync(Guid threadId, IReadOnlySet<string> expected, CancellationToken token) {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        await using var server = await CodexAppServer.OpenPrivateAsync(Executable, token).ConfigureAwait(false);
        await CodexQueueReader.ReadOneAsync(server.CallAsync, threadId, token, text => {
            if (expected.Contains(text)) matches.Add(text);
        }).ConfigureAwait(false);
        return matches;
    }

    /// <summary>Returns the native turn that took the exact input after this delivery became eligible.</summary>
    internal static string? WakePickupTurn(JsonElement turns, string text, DateTimeOffset since, bool usingWriterClock = false,
        bool exactText = false, string? expectedTurnId = null) {
        if (turns.ValueKind != JsonValueKind.Array) return null;
        // Legacy receipts lack a sender timestamp. Allow clock skew while keeping a boundary to reject old exact replays.
        var cutoff = usingWriterClock ? since.AddSeconds(-LegacyClockSkewSeconds) : since;
        var turnCutoff = cutoff.ToUnixTimeSeconds();
        var expected = exactText ? text : text.Trim();
        foreach (var turn in turns.EnumerateArray()) {
            if (!turn.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                expectedTurnId is not null && id.GetString() != expectedTurnId ||
                !turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            var newTurn = turn.TryGetProperty("startedAt", out var started) && started.ValueKind == JsonValueKind.Number &&
                started.TryGetInt64(out var when) && when >= turnCutoff;
            foreach (var item in items.EnumerateArray()) {
                if (!item.TryGetProperty("type", out var type) || type.GetString() != "userMessage" ||
                    !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
                    content.GetArrayLength() != 1 || !content[0].TryGetProperty("type", out var partType) ||
                    partType.GetString() != "text" || !content[0].TryGetProperty("text", out var value) ||
                    value.ValueKind != JsonValueKind.String) continue;
                var input = value.GetString();
                if (string.Equals(exactText ? input : input?.Trim(), expected, StringComparison.Ordinal) &&
                    (newTurn || UserMessageAtOrAfter(item, cutoff))) return id.GetString();
            }
        }
        return null;
    }

    // Steer appends the input to an already-running turn. Native user-message UUIDv7 IDs carry
    // the item creation time even when the turn began before the wake. Older opaque IDs cannot
    // establish the chronology of an input inside that turn.
    private static bool UserMessageAtOrAfter(JsonElement item, DateTimeOffset cutoff) {
        if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { } value || !Guid.TryParseExact(value, "D", out var guid) ||
            guid.Version != 7 || (guid.Variant & 0b1100) != 0b1000) return false;
        var timestamp = ((long)Convert.ToUInt32(value[..8], 16) << 16) | Convert.ToUInt16(value[9..13], 16);
        return timestamp >= cutoff.ToUnixTimeMilliseconds();
    }

    internal static string? FinalText(JsonElement turn) => turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
        ? items.EnumerateArray().Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "agentMessage")
            .Select(item => item.TryGetProperty("text", out var text) ? text.GetString() : null).LastOrDefault(text => !string.IsNullOrWhiteSpace(text))
        : null;

    internal const string UsageLimitPrefix = "[usageLimitExceeded] ";

    private static string? Error(JsonElement turn) => turn.TryGetProperty("error", out var error) ? ErrorText(error) : null;

    /// <summary>A turn error's message, prefixed when the app server classifies it as the account's usage limit.</summary>
    internal static string? ErrorText(JsonElement error) {
        if (error.ValueKind != JsonValueKind.Object) return null;
        var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        var limited = error.TryGetProperty("codexErrorInfo", out var info) && info.ValueKind == JsonValueKind.String &&
            info.GetString() == "usageLimitExceeded";
        return limited ? UsageLimitPrefix + (message ?? "usage limit reached") : message;
    }

    private static JsonArray Input(string text) => [new JsonObject { ["type"] = "text", ["text"] = text, ["text_elements"] = new JsonArray() }];

    /// <summary>Delivers text to an existing thread. A scheduled wake queues behind its running turn.</summary>
    public async Task<(CodexDelivery Delivery, CodexAppServer Server, TurnWatch Watch)> DeliverAsync(string threadId, string text,
        CancellationToken token, CodexDeliveryMode mode = CodexDeliveryMode.Existing, bool holdWhileBusy = false) {
        if (mode == CodexDeliveryMode.WakeAfterTurn && OperatingSystem.IsMacOS() && controlSocket is null)
            await CodexLocalDaemon.TryStartAsync(Executable, token).ConfigureAwait(false);
        var addressed = mode is CodexDeliveryMode.Now or CodexDeliveryMode.Queue;
        var server = addressed ? await CodexAppServer.OpenPrivateAsync(Executable, token).ConfigureAwait(false)
            : await OpenAsync(token).ConfigureAwait(false);
        try {
            var watch = new TurnWatch(threadId);
            server.Notification += watch.Observe;
            Task<JsonElement> LastTurnAsync() => DeferredCodexArchive.LatestTurnAsync(server.CallAsync,
                new JsonObject { ["threadId"] = threadId }, token);
            var thread = (await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = false },
                CallTimeout, token).ConfigureAwait(false)).GetProperty("thread");
            var running = await LastTurnAsync().ConfigureAwait(false);
            if (holdWhileBusy && running.ValueKind == JsonValueKind.Object && Status(running) == "inProgress")
                throw new CodexDeliveryRefusedException("codex-thread-busy");
            if (addressed && await ArchivedAsync(server, threadId, token, requireComplete: true).ConfigureAwait(false))
                throw new CodexDeliveryRefusedException("codex-thread-archived");
            // How often the thread already holds this exact text as user input, before anything is queued. Only deliveries
            // confirmed inline compare it.
            var began = DateTimeOffset.UtcNow;
            var known = mode == CodexDeliveryMode.Existing
                ? InputCount(await RecentTurnsAsync(server.CallAsync, threadId, began, token).ConfigureAwait(false), text) : 0;
            // The Codex app (or the local daemon) holding the thread refuses this server's resume with "active writer", the
            // same answer turn/start gives; either way the message goes through the queue to the holder.
            string model;
            try {
                model = await ResumeAsync(server, threadId, thread.TryGetProperty("cwd", out var cwd) &&
                    cwd.ValueKind == JsonValueKind.String ? cwd.GetString()! : Environment.CurrentDirectory, helper: false, token).ConfigureAwait(false);
            } catch (CodexRpcException error) when (ActiveWriter(error)) {
                if (mode == CodexDeliveryMode.Now)
                    throw new CodexDeliveryRefusedException("codex-thread-writer-held");
                // A private server can report a running turn as interrupted. Only leave a
                // revocable CI wake with the desktop holder after its turn has ended.
                if (holdWhileBusy) CheckCiHolder(thread.TryGetProperty("path", out var path) ? path.GetString() : null, token);
                // The desktop app keeps every open chat's writer, also between turns, so waiting for its release would wait
                // until the user closes the chat. On Windows it offers no daemon either: its own queue is the only way in.
                if (mode == CodexDeliveryMode.Queue || mode == CodexDeliveryMode.WakeAfterTurn && !server.Live && OperatingSystem.IsWindows())
                    return await QueueForHolderAsync(server, watch, threadId, text,
                        thread.TryGetProperty("path", out var log) ? log.GetString() : null, mode, token).ConfigureAwait(false);
                return await QueueInsteadAsync(server, watch, threadId, text, "unknown", known, began, mode, token).ConfigureAwait(false);
            }
            // A private reader interprets an unfinished rollout owned by another writer as interrupted.
            // Check the turn only after resume establishes this writer, then recheck archive and goal controls.
            if (addressed) {
                await CheckMessageTargetAsync(server, threadId, await LastTurnAsync().ConfigureAwait(false), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            if (mode == CodexDeliveryMode.WakeAfterTurn) {
                // No turn/start has been sent yet. A failed read or a proven
                // queue refusal must remain eligible for a later attempt.
                var current = await LastTurnAsync().ConfigureAwait(false);
                if (current.ValueKind == JsonValueKind.Object && Status(current) == "inProgress") {
                    if (holdWhileBusy) throw new CodexDeliveryRefusedException("codex-thread-busy");
                    return await QueueInsteadAsync(server, watch, threadId, text, model, known, began, mode, token).ConfigureAwait(false);
                }
                await EnsureNativeQueueEmptyAsync(server, threadId, token).ConfigureAwait(false);
            }
            try {
                if (mode == CodexDeliveryMode.Existing && running.ValueKind == JsonValueKind.Object && Status(running) == "inProgress") {
                    var turnId = running.GetProperty("id").GetString()!;
                    try {
                        await server.CallAsync("turn/steer", new JsonObject { ["threadId"] = threadId, ["expectedTurnId"] = turnId, ["input"] = Input(text) },
                            CallTimeout, token).ConfigureAwait(false);
                        watch.Follow(turnId);
                        return (new("steer", turnId, model), server, watch);
                    } catch (CodexRpcException) { /* The turn ended meanwhile; start a new one below. */ }
                }
                var response = await server.CallAsync("turn/start", new JsonObject { ["threadId"] = threadId, ["input"] = Input(text) }, CallTimeout, token).ConfigureAwait(false);
                var started = response.GetProperty("turn").GetProperty("id").GetString()!;
                watch.Follow(started);
                return (new("turn", started, model), server, watch);
            } catch (CodexRpcException error) when (ActiveWriter(error) || mode == CodexDeliveryMode.WakeAfterTurn && ActiveTurnRefusal(error)) {
                if (addressed || holdWhileBusy)
                    throw new CodexDeliveryRefusedException("codex-thread-writer-held");
                return await QueueInsteadAsync(server, watch, threadId, text, model, known, began, mode, token).ConfigureAwait(false);
            } catch (Exception error) when (error is TimeoutException or System.Net.WebSockets.WebSocketException ||
                addressed && error is OperationCanceledException ||
                error is IOException and not CodexRpcException) {
                // The request was written; whether the thread took it is unknown.
                throw new DeliveryUncertainException("Codex delivery outcome unknown.", error);
            }
        } catch (Exception error) {
            await server.DisposeAsync().ConfigureAwait(false);
            if (addressed && error is CodexRpcException &&
                error.Message.Contains("is archived", StringComparison.OrdinalIgnoreCase))
                throw new CodexDeliveryRefusedException("codex-thread-archived");
            throw;
        }
    }

    private static async Task CheckMessageTargetAsync(CodexAppServer server, string threadId, JsonElement lastTurn, CancellationToken token) {
        var turnStatus = lastTurn.ValueKind == JsonValueKind.Object ? Status(lastTurn) : null;
        if (await ArchivedAsync(server, threadId, token, requireComplete: true).ConfigureAwait(false))
            throw new CodexDeliveryRefusedException("codex-thread-archived");
        if (turnStatus == "interrupted")
            throw new CodexDeliveryRefusedException("codex-thread-stopped");
        await CheckGoalAsync(server, threadId, token).ConfigureAwait(false);
        if (turnStatus == "inProgress")
            throw new CodexDeliveryRefusedException("codex-thread-busy");
    }

    // A blocked goal is the chat saying it needs something, which a message may bring. Paused is its user's own hold.
    private static async Task CheckGoalAsync(CodexAppServer server, string threadId, CancellationToken token) {
        try {
            var response = await server.CallAsync("thread/goal/get", new JsonObject { ["threadId"] = threadId }, CallTimeout, token).ConfigureAwait(false);
            if (response.TryGetProperty("goal", out var goal) && goal.ValueKind == JsonValueKind.Object &&
                goal.TryGetProperty("status", out var status) && status.GetString() is "paused" or "usageLimited" or "budgetLimited")
                throw new CodexDeliveryRefusedException("codex-thread-held");
        } catch (CodexRpcException error) when (error.Code == -32601) {
            throw new CodexDeliveryRefusedException("codex-goal-controls-unavailable");
        }
    }

    /// <summary>Leaves the text in the native queue of the client that holds the thread, which runs it as the next turn.
    /// An addressed message keeps the stopped and goal controls it has on a free thread; a busy one simply takes it later.
    /// The caller confirms the pickup from the thread's history and never sends again.</summary>
    private async Task<(CodexDelivery, CodexAppServer, TurnWatch)> QueueForHolderAsync(CodexAppServer server, TurnWatch watch,
        string threadId, string text, string? log, CodexDeliveryMode mode, CancellationToken token) {
        if (mode == CodexDeliveryMode.Queue) {
            if (StoppedByUser(log, token)) throw new CodexDeliveryRefusedException("codex-thread-stopped");
            await CheckGoalAsync(server, threadId, token).ConfigureAwait(false);
        }
        await EnsureNativeQueueEmptyAsync(server, threadId, token).ConfigureAwait(false);
        await server.DisposeAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try {
            var queued = await QueueAsync(threadId, text, requireResume: false, token).ConfigureAwait(false);
            return (new(queued == QueueOutcome.Resumed ? "queue" : "queue-held", "queued", "unknown"), server, watch);
        } catch (OperationCanceledException error) {
            // The queue command had started, so the text may be stored already.
            throw new DeliveryUncertainException("Codex queue outcome unknown.", error);
        }
    }

    /// <summary>True when the thread's last turn was stopped by its user. Another client's running turn also reads as
    /// interrupted through a private server, so the thread's own log decides.</summary>
    internal static bool StoppedByUser(string? log, CancellationToken token) =>
        HolderSession(log, token).LastTurnOutcome == AgentTurnOutcome.Interrupted;

    internal static void CheckCiHolder(string? log, CancellationToken token) {
        var window = new AgentSessionReadWindow();
        var session = HolderSession(log, token, window);
        if (window.HadIncompleteRecord) throw new CodexDeliveryRefusedException(StateUnavailable);
        if (session.TurnOpen == true) throw new CodexDeliveryRefusedException("codex-thread-busy");
        if (session.LastTurnOutcome == AgentTurnOutcome.Unknown) throw new CodexDeliveryRefusedException(StateUnavailable);
    }

    private static AgentSessionState HolderSession(string? log, CancellationToken token, AgentSessionReadWindow? window = null) {
        if (log is null || !File.Exists(log)) throw new CodexDeliveryRefusedException(StateUnavailable);
        try {
            var root = new SourceRootRecord("ledger-delivery", "codex", UsageSourceKind.LocalLogs, Path.GetDirectoryName(log)!);
            return CodexAgentSessionReader.Read(log, root, _ => { }, token, window: window).Session;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            throw new CodexDeliveryRefusedException(StateUnavailable);
        }
    }

    internal const string StateUnavailable = "codex-thread-state-unavailable";

    /// <summary>Holds that pass on their own: a queued message stays in the Ledger and is tried again.</summary>
    internal static bool PassingHold(string reason) => reason is "codex-thread-busy" or "codex-thread-writer-held" or
        "codex-background-queue-busy" or "codex-background-queue-unavailable" or StateUnavailable;

    /// <summary>Interrupts a running turn, if any, waits until it is seen stopped, and returns the thread's last agent
    /// message. Throws <see cref="TurnStillRunningException"/> when the turn can't be confirmed stopped.</summary>
    public async Task<string?> CloseAsync(string threadId, string? workspace, CancellationToken token) {
        if (workspace is not null && await ArchivedHelperEndedAsync(threadId, workspace, token).ConfigureAwait(false)) return null;
        await using var server = await OpenAsync(token).ConfigureAwait(false);
        var read = await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, CallTimeout, token).ConfigureAwait(false);
        if (!read.GetProperty("thread").TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array) return null;
        var last = turns.EnumerateArray().LastOrDefault();
        if (last.ValueKind != JsonValueKind.Object) return null;
        if (Status(last) == "inProgress") {
            var turnId = last.GetProperty("id").GetString()!;
            try {
                await server.CallAsync("turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId }, CallTimeout, token).ConfigureAwait(false);
            } catch (CodexRpcException) { }
            var deadline = DateTimeOffset.UtcNow + StopTimeout;
            while (!await StoppedAsync(server, threadId, turnId, token).ConfigureAwait(false)) {
                if (DateTimeOffset.UtcNow > deadline) throw new TurnStillRunningException("Turn " + turnId + " was not confirmed stopped.");
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
            read = await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, CallTimeout, token).ConfigureAwait(false);
            turns = read.GetProperty("thread").GetProperty("turns");
        }
        return turns.EnumerateArray().Select(FinalText).LastOrDefault(text => text is not null);
    }

    /// <summary>Checks an archived helper without loading its potentially large transcript.</summary>
    internal async Task<bool> ArchivedHelperEndedAsync(string threadId, string workspace, CancellationToken token, string? expectedTurn = null) {
        if (!Guid.TryParse(threadId, out var id)) return false;
        try {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await using var native = await CodexAppServer.OpenPrivateAsync(Executable, deadline.Token).ConfigureAwait(false);
            return await ArchivedHelperEndedAsync(native.CallAsync, id, workspace, deadline.Token, expectedTurn).ConfigureAwait(false);
        } catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or TimeoutException or OperationCanceledException or InvalidDataException) {
            // Inconclusive archive evidence keeps the ordinary live-thread check.
            return false;
        }
    }

    /// <summary>Confirms a matching native archive entry and its latest terminal turn without loading any turn items.</summary>
    internal static async Task<bool> ArchivedHelperEndedAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, Guid id, string workspace,
        CancellationToken token, string? expectedTurn = null) {
        var threadId = id.ToString("D");
        Task<bool> IsArchivedAsync() => DeferredCodexArchive.FindThreadAsync(request,
            new JsonObject { ["archived"] = true, ["includedThreadIds"] = new JsonArray(threadId) },
            thread => DeferredCodexArchive.Field(thread, "id") == threadId &&
                ArchiveCheckout.SamePath(DeferredCodexArchive.Field(thread, "cwd"), workspace) &&
                thread.TryGetProperty("status", out var state) && DeferredCodexArchive.Field(state, "type") == "notLoaded", token);
        if (!await IsArchivedAsync().ConfigureAwait(false)) return false;

        // The native API has no atomic archive-and-turn read. Repeat the pinned check to detect
        // a restore/resume/rearchive during verification, and always end on the archive listing.
        async Task<bool> ConfirmAsync() =>
            await VerifyArchiveTurnAsync(request, threadId, expectedTurn, token).ConfigureAwait(false) &&
            await IsArchivedAsync().ConfigureAwait(false);
        return await ConfirmAsync().ConfigureAwait(false) && (expectedTurn is null || await ConfirmAsync().ConfigureAwait(false));
    }

    // Empty is an explicit zero-turn checkpoint. An absent turn alone is never permission to archive.
    internal static string? ArchiveTurn(RunRecord run) => run.LedgerTurnId ??
        ((run.TurnId ?? run.PausedTurnId ?? (run.Started ? run.UsageTurn : null)) is { Length: > 0 } id ? id :
        run is { TurnId: null, Bound: true, Submitted: true, Started: false, Phase: "done", ResultRef.Length: > 0,
            PendingSucceeded: false, KnownTurns: 0, UsageTurn: null } ? "" : null);

    /// <summary>The chat's latest turn when retirement can archive after it instead of <paramref name="checkpoint"/>, or null.
    /// Every turn after the checkpoint must be one the Ledger started (a wake or message) or one Codex ran by itself, for
    /// example toward a goal the helper had set. A turn with user input that the Ledger didn't send means someone reopened
    /// the chat, which still holds the archive.</summary>
    internal async Task<string?> LaterArchiveTurnAsync(string threadId, string checkpoint, IReadOnlyCollection<string> ledgerTurns,
        CancellationToken token) {
        await using var server = await OpenAsync(token).ConfigureAwait(false);
        return await LaterArchiveTurnAsync(server.CallAsync, threadId, checkpoint, ledgerTurns, token).ConfigureAwait(false);
    }

    internal static async Task<string?> LaterArchiveTurnAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, string threadId, string checkpoint,
        IReadOnlyCollection<string> ledgerTurns, CancellationToken token) {
        string? latest = null, cursor = null;
        for (var page = 0; page < 20; page++) {
            var parameters = new JsonObject { ["threadId"] = threadId, ["limit"] = 50, ["sortDirection"] = "desc", ["itemsView"] = "summary" };
            if (cursor is not null) parameters["cursor"] = cursor;
            var result = await request("thread/turns/list", parameters, CallTimeout, token).ConfigureAwait(false);
            if (!result.TryGetProperty("data", out var turns) || turns.ValueKind != JsonValueKind.Array) return null;
            foreach (var turn in turns.EnumerateArray()) {
                if (DeferredCodexArchive.Field(turn, "id") is not { Length: > 0 } id ||
                    Status(turn) is not ("completed" or "failed" or "interrupted")) return null;
                if (id == checkpoint) return latest;
                latest ??= id;
                if (!ledgerTurns.Contains(id, StringComparer.OrdinalIgnoreCase) && !ContinuedByCodex(turn)) return null;
            }
            cursor = DeferredCodexArchive.Field(result, "nextCursor");
            // A helper that ended before its first turn has an empty checkpoint, which is the start of the history.
            if (string.IsNullOrEmpty(cursor)) return checkpoint.Length == 0 ? latest : null;
        }
        return null;
    }

    // A client's turn carries its user message; a goal continuation has none. Missing items prove nothing.
    private static bool ContinuedByCodex(JsonElement turn) =>
        DeferredCodexArchive.Field(turn, "clientTurnId") is null && DeferredCodexArchive.Field(turn, "itemsView") != "notLoaded" &&
        turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array &&
        items.EnumerateArray().All(item => DeferredCodexArchive.Field(item, "type") != "userMessage");

    private static async Task<bool> VerifyArchiveTurnAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, string threadId, string? expectedTurn,
        CancellationToken token) {
        var target = new JsonObject { ["threadId"] = threadId };
        if (expectedTurn == "") {
            target["limit"] = 1;
            target["itemsView"] = "notLoaded";
            var result = await request("thread/turns/list", target, CallTimeout, token).ConfigureAwait(false);
            return result.ValueKind == JsonValueKind.Object && result.TryGetProperty("data", out var turns) &&
                turns.ValueKind == JsonValueKind.Array && turns.GetArrayLength() == 0 &&
                result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.Null;
        }
        var turn = await DeferredCodexArchive.LatestTurnAsync(request, target, token).ConfigureAwait(false);
        return DeferredCodexArchive.Field(turn, "id") is { Length: > 0 } turnId &&
            (expectedTurn == null || turnId == expectedTurn) &&
            (DeferredCodexArchive.Field(turn, "status") is "completed" or "failed" or "interrupted") &&
            turn.TryGetProperty("completedAt", out var at) && at.ValueKind == JsonValueKind.Number &&
            at.TryGetInt64(out var completed) && completed > 0;
    }

    /// <summary>True when the thread has no running turn, so its helper holds no process. An archived thread has none.</summary>
    public async Task<bool> IdleAsync(string threadId, CancellationToken token) {
        await using var server = await OpenAsync(token).ConfigureAwait(false);
        try {
            var read = await server.CallAsync("thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, CallTimeout, token).ConfigureAwait(false);
            return !read.GetProperty("thread").TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array ||
                turns.EnumerateArray().All(turn => Status(turn) != "inProgress");
        } catch (CodexRpcException) {
            if (await ArchivedAsync(server, threadId, token).ConfigureAwait(false)) return true;
            throw;
        }
    }

    private static bool ActiveWriter(CodexRpcException error) => error.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Codex app (or the local daemon) holds the thread. The supported route for outside input is
    /// `codex queue --resume`: the message is stored for the holder, or the daemon is asked to run it. Without either the
    /// message only waits in the queue, which nothing may drain, so that is reported apart. A writer lock alone doesn't
    /// show that its holder reads the queue, so a message left with a holder counts as delivered only once the thread has
    /// a new turn (queue-app); otherwise it stays unconfirmed (queue-held).</summary>
    private async Task<(CodexDelivery, CodexAppServer, TurnWatch)> QueueInsteadAsync(CodexAppServer server, TurnWatch watch, string threadId,
        string text, string model, int knownInputs, DateTimeOffset began, CodexDeliveryMode mode, CancellationToken token) {
        var requireResume = mode == CodexDeliveryMode.WakeAfterTurn;
        var remote = QueueTarget(controlSocket, server.Live, mode);
        if (requireResume) await EnsureNativeQueueEmptyAsync(server, threadId, token).ConfigureAwait(false);
        await server.DisposeAsync().ConfigureAwait(false);
        var queued = await QueueAsync(threadId, text, requireResume, token, remote).ConfigureAwait(false);
        var route = queued switch {
            QueueOutcome.Resumed => "queue",
            // Scheduled wakes always use the durable pickup feed, even when the holder takes the
            // message immediately. Other callers keep their bounded inline confirmation.
            QueueOutcome.HolderOwned => !requireResume &&
                await TookInputAsync(threadId, knownInputs, text, began, HolderConfirmTimeout, token).ConfigureAwait(false)
                    ? "queue-app" : "queue-held",
            _ => "queue-parked"
        };
        return (new(route, "queued", model), server, watch);
    }

    internal static string? QueueTarget(string? socket, bool live, CodexDeliveryMode mode) {
        var remote = CodexAppServer.RequiredSocket(socket);
        if (mode != CodexDeliveryMode.WakeAfterTurn) return remote;
        // A shared server can acknowledge queue/add and then refuse resume. Keep a scheduled
        // wake in Ledger until the pinned server accepts a direct turn, without risking a replay.
        if (remote is not null) throw new CodexDeliveryRefusedException("codex-background-queue-busy");
        if (!live || socket is not null && !string.Equals(socket, CodexAppServer.DefaultControlSocket(), StringComparison.Ordinal))
            throw new CodexDeliveryRefusedException("codex-background-connection-unavailable");
        return null;
    }

    private async Task EnsureNativeQueueEmptyAsync(CodexAppServer server, string threadId, CancellationToken token) {
        if (!Guid.TryParse(threadId, out var nativeThread))
            throw new CodexDeliveryRefusedException("codex-background-queue-unavailable");
        // Both stores share the process-wide delivery slot. Native queue contents also survive agent restarts.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        try {
            var hold = await CodexQueueReader.WakeHoldAsync(server.CallAsync, nativeThread, budget.Token).ConfigureAwait(false);
            if (server.Live && hold == "codex-background-queue-unavailable" && !budget.IsCancellationRequested) {
                // Older daemons can lack the list method. The private reader uses the same queue store without taking the chat.
                await using var reader = await CodexAppServer.OpenPrivateAsync(Executable, budget.Token).ConfigureAwait(false);
                hold = await CodexQueueReader.WakeHoldAsync(reader.CallAsync, nativeThread, budget.Token).ConfigureAwait(false);
            }
            if (hold is not null) throw new CodexDeliveryRefusedException(hold);
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            throw new CodexDeliveryRefusedException("codex-background-queue-unavailable");
        }
    }

    /// <summary>How long a message left with the thread's holder is watched for the turn that takes it.</summary>
    internal static readonly TimeSpan HolderConfirmTimeout = TimeSpan.FromMinutes(2);

    /// <summary>True once the thread holds <paramref name="text"/> as user input more often than it did when the delivery
    /// began (<paramref name="knownInputs"/>), read without taking the thread: the same words already in its history, or a
    /// turn the user started meanwhile, don't confirm this delivery.</summary>
    private async Task<bool> TookInputAsync(string threadId, int knownInputs, string text, DateTimeOffset began, TimeSpan timeout, CancellationToken token) {
        var deadline = DateTimeOffset.UtcNow + timeout;
        try {
            await using var reader = await OpenAsync(token).ConfigureAwait(false);
            while (true) {
                if (InputCount(await RecentTurnsAsync(reader.CallAsync, threadId, began, token).ConfigureAwait(false), text) > knownInputs) return true;
                if (DateTimeOffset.UtcNow >= deadline) return false;
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
        } catch (Exception error) when (error is IOException or TimeoutException or System.ComponentModel.Win32Exception or
            InvalidOperationException or System.Net.WebSockets.WebSocketException) {
            // The message is already queued: a failed look is an unconfirmed delivery, never a reason to queue it again.
            return false;
        }
    }

    /// <summary>What `codex queue` did: queued and resumed by the local daemon; queued for the client that holds the thread
    /// (the app runs it as its next turn); queued only (no daemon resumed it, or the CLI can't ask); a CLI too old for
    /// --resume (nothing was queued, so it can be asked again without it); or failed.</summary>
    internal enum QueueOutcome { Resumed, HolderOwned, Parked, ResumeUnsupported, Failed }

    private static string FirstLine(string text) {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length <= 200 ? line : line[..200];
    }

    internal static QueueOutcome ClassifyQueue(int exitCode, string stderr, bool askedToResume, bool remote = false) {
        // clap rejects an unknown flag with exit code 2 before doing anything.
        // A pinned queue must never retry on the default daemon. A pre-send rejection can be retried
        // after a CLI upgrade, including for results and questions which have no refused receipt.
        if (remote && exitCode == 2 && stderr.Contains("unexpected argument '--remote'", StringComparison.Ordinal))
            throw new IOException("The Codex CLI does not support a remote queue.");
        // Only the CLI's top-level connection and method rejections prove that queue/add did not run.
        // Never retry on a nested transport error, a lost acknowledgement or a post-queue resume warning.
        if (remote && exitCode == 1 && RemoteQueueRejected(stderr))
            throw new IOException("The shared Codex queue is unavailable.");
        if (exitCode == 2 && askedToResume && stderr.Contains("unexpected argument '--resume'", StringComparison.Ordinal)) return QueueOutcome.ResumeUnsupported;
        if (exitCode != 0) return QueueOutcome.Failed;
        if (!askedToResume) return QueueOutcome.Parked;
        if (!stderr.Contains("could not resume thread", StringComparison.OrdinalIgnoreCase)) return QueueOutcome.Resumed;
        // The resume was refused because a client already holds the thread: that client takes the queued message next.
        return stderr.Contains("active writer", StringComparison.OrdinalIgnoreCase) ? QueueOutcome.HolderOwned : QueueOutcome.Parked;
    }

    private static bool RemoteQueueRejected(string stderr) {
        using var lines = new StringReader(stderr);
        while (lines.ReadLine() is { } line) {
            if (line.Length == 0 || line.StartsWith("WARNING: proceeding, even though we could not create PATH aliases:", StringComparison.Ordinal) ||
                line.StartsWith("WARNING: failed to clean up stale arg0 temp dirs:", StringComparison.Ordinal)) continue;
            return line.StartsWith("Error: failed to connect to remote app server:", StringComparison.Ordinal) ||
                line.StartsWith("Error: the remote app server does not support thread/queue/add;", StringComparison.Ordinal);
        }
        return false;
    }

    private async Task<QueueOutcome> QueueAsync(string threadId, string text, bool requireResume, CancellationToken token, string? remote = null) {
        var (exit, stderr) = await RunQueueAsync(threadId, text, resume: true, token, remote).ConfigureAwait(false);
        var outcome = ClassifyQueue(exit, stderr, askedToResume: true, remote: remote is not null);
        // A refused resume that isn't recognised as the app holding the thread is recorded as parked. Its first line is
        // logged, so a new wording from Codex can be told apart from a real absence of any reader.
        if (outcome == QueueOutcome.Parked && stderr.Contains("could not resume thread", StringComparison.OrdinalIgnoreCase))
            AgentService.Log("codex-queue-parked", threadId + " " + FirstLine(stderr));
        if (outcome == QueueOutcome.ResumeUnsupported) {
            if (requireResume) throw new CodexDeliveryRefusedException("codex-background-resume-unavailable");
            (exit, stderr) = await RunQueueAsync(threadId, text, resume: false, token, remote).ConfigureAwait(false);
            outcome = ClassifyQueue(exit, stderr, askedToResume: false, remote: remote is not null);
        }
        if (outcome == QueueOutcome.Failed) throw new DeliveryUncertainException("codex queue exited with " + exit + ".", new IOException(stderr.Trim()));
        return outcome;
    }

    internal static string[] QueueArguments(string threadId, string text, bool resume, string? remote) =>
        ["queue", "--thread", threadId, "--message", text, .. resume ? new[] { "--resume" } : Array.Empty<string>(),
            .. remote is null ? Array.Empty<string>() : new[] { "--remote", "unix://" + remote }];

    private async Task<(int Exit, string Error)> RunQueueAsync(string threadId, string text, bool resume, CancellationToken token, string? remote) {
        var start = new System.Diagnostics.ProcessStartInfo(Executable) {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in QueueArguments(threadId, text, resume, remote)) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new IOException("codex queue did not start.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try {
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(process.StandardOutput.ReadToEndAsync(deadline.Token), stderr,
                process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return (process.ExitCode, await stderr.ConfigureAwait(false));
        } catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) {
            // A launched CLI might have accepted input before its acknowledgement failed.
            // A race or refusal while stopping the owned child cannot make the send safe to retry.
            try { AgentService.Stop(process); }
            catch (Exception stopError) when (stopError is System.ComponentModel.Win32Exception or AggregateException or NotSupportedException) {
                AgentService.Log("codex-queue-stop-unavailable", stopError.GetType().Name);
            }
            if (error is OperationCanceledException && token.IsCancellationRequested) throw;
            throw new DeliveryUncertainException("codex queue acknowledgement was unreadable.", error);
        }
    }

    /// <summary>The host schedules subsequent checks. A successful send alone cannot release the workspace.</summary>
    internal async Task<string?> ArchiveHelperAsync(RunRecord run, Action<bool> submitting, CancellationToken token) {
        if (run.ArchiveSubmitting) return "archive-unconfirmed";
        await using var server = await OpenAsync(token).ConfigureAwait(false);
        return await ArchiveHelperAsync(server.CallAsync, run, submitting, token).ConfigureAwait(false);
    }

    internal static async Task<string?> ArchiveHelperAsync(
        Func<string, JsonObject?, TimeSpan, CancellationToken, Task<JsonElement>> request, RunRecord run,
        Action<bool> submitting, CancellationToken token) {
        if (run.ArchiveSubmitting) return "archive-unconfirmed";
        if (!Guid.TryParse(run.ThreadId, out var id)) return "archive-checkpoint-changed";
        var target = new JsonObject { ["threadId"] = run.ThreadId };
        var queue = await CodexQueueReader.ReadOneAsync(request, id, token).ConfigureAwait(false);
        if (queue is not { State: "known", Complete: true, Pending: 0 }) return "archive-waiting-queue";
        var metadata = await request("thread/read", new JsonObject { ["threadId"] = run.ThreadId, ["includeTurns"] = false },
            CallTimeout, token).ConfigureAwait(false);
        if (!metadata.TryGetProperty("thread", out var thread) || DeferredCodexArchive.Field(thread, "id") != run.ThreadId ||
            !ArchiveCheckout.SamePath(DeferredCodexArchive.Field(thread, "cwd"), run.Workspace)) return "archive-checkpoint-changed";
        var checkpoint = ArchiveTurn(run);
        if (checkpoint == null || !await VerifyArchiveTurnAsync(request, run.ThreadId, checkpoint, token).ConfigureAwait(false))
            return "archive-checkpoint-changed";
        token.ThrowIfCancellationRequested();
        submitting(true);
        try {
            await request("thread/archive", target, CallTimeout, token).ConfigureAwait(false);
        } catch (CodexRequestNotSentException) {
            submitting(false);
            return "archive-waiting-connection";
        } catch (CodexRpcException error) when (ActiveWriter(error)) {
            submitting(false);
            return "archive-waiting-writer";
        }
        return await ArchivedHelperEndedAsync(request, id, run.Workspace, token, checkpoint).ConfigureAwait(false) ? null : "archive-unconfirmed";
    }

    private static async Task<bool> ArchivedAsync(CodexAppServer server, string threadId, CancellationToken token, bool requireComplete = false) {
        string? cursor = null;
        for (var page = 0; page < 100; page++) {
            var parameters = new JsonObject { ["archived"] = true, ["limit"] = 200 };
            if (cursor is not null) parameters["cursor"] = cursor;
            var listed = await server.CallAsync("thread/list", parameters, CallTimeout, token).ConfigureAwait(false);
            if (listed.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array &&
                data.EnumerateArray().Any(thread => thread.TryGetProperty("id", out var id) && id.GetString() == threadId)) return true;
            cursor = listed.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (cursor is null) return false;
        }
        if (requireComplete) throw new CodexDeliveryRefusedException("codex-archive-status-unavailable");
        return false;
    }
}

/// <summary>Collects one turn's notifications: completion, final message and summed token usage. Usage starts from
/// <paramref name="tokens"/> (what a turn followed after a restart had already spent) and each update is reported to
/// <paramref name="checkpoint"/>.</summary>
internal sealed class TurnWatch(string threadId, TurnTokens? tokens = null, Action<TurnTokens>? checkpoint = null) {
    private readonly TaskCompletionSource<(string Status, string? Text, string? Error)> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private TurnTokens _tokens = tokens ?? TurnTokens.None;
    public string ThreadId { get; } = threadId;
    public string? TurnId { get; private set; }
    public string? LastMessage { get; private set; }
    public bool ServerRequested { get; private set; }
    /// <summary>When the thread last showed any activity (a message, command, tool call or usage update). Notifications
    /// write it on the server's reader while the runner reads it, so it is kept as ticks with atomic access.</summary>
    public DateTimeOffset LastActivityUtc {
        get => new(Interlocked.Read(ref _lastActivityTicks), TimeSpan.Zero);
        private set => Interlocked.Exchange(ref _lastActivityTicks, value.UtcTicks);
    }
    private long _lastActivityTicks = DateTimeOffset.UtcNow.UtcTicks;
    public TurnTokens Tokens { get { lock (_gate) return _tokens; } }
    public Task<(string Status, string? Text, string? Error)> Completed => _completed.Task;

    private readonly Dictionary<string, TurnTokens> _early = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _earlyText = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Status, string? Text, string? Error)> _earlyDone = new(StringComparer.Ordinal);

    /// <summary>Starts a new turn's count from zero; the checkpoint it was created with belonged to the previous turn.</summary>
    public void Reset() { lock (_gate) _tokens = TurnTokens.None; }

    /// <summary>Follows a turn, taking any usage and message that arrived for it before its id was known.</summary>
    public void Follow(string turnId) {
        TurnTokens? now = null;
        lock (_gate) {
            TurnId = turnId;
            // The quiet-time limit counts from when the turn is followed, not from when the watch was made (a watch can
            // wait through a long answer to a question before its turn starts).
            LastActivityUtc = DateTimeOffset.UtcNow;
            if (_early.Remove(turnId, out var early)) now = _tokens = _tokens.Add(early);
            if (_earlyText.Remove(turnId, out var text)) LastMessage = text;
            _earlyDone.Remove(turnId, out var done);
            _early.Clear();
            _earlyText.Clear();
            _earlyDone.Clear();
            if (done.Status is not null) Complete(done.Status, done.Text, done.Error);
            if (now is not null) checkpoint?.Invoke(now);
        }
    }
    public void Complete(string status, string? text, string? error) => _completed.TrySetResult((status, text ?? LastMessage, error));
    public void MarkServerRequest() => ServerRequested = true;

    public void Observe(string method, JsonElement parameters) {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("threadId", out var thread) ||
            thread.GetString() != ThreadId) return;
        LastActivityUtc = DateTimeOffset.UtcNow;
        if (TurnId is null && method == "turn/completed" && parameters.TryGetProperty("turn", out var earlyTurn) &&
            earlyTurn.GetProperty("id").GetString() is { } earlyId) {
            lock (_gate) {
                if (TurnId is null) {
                    var earlyError = earlyTurn.TryGetProperty("error", out var earlyFailure) ? CodexRunner.ErrorText(earlyFailure) : null;
                    _earlyDone[earlyId] = (CodexRunner.Status(earlyTurn), CodexRunner.FinalText(earlyTurn), earlyError);
                    return;
                }
            }
        }
        if (TurnId is null && parameters.TryGetProperty("turnId", out var pendingTurn) && pendingTurn.GetString() is { } early) {
            lock (_gate) {
                if (TurnId is null) {
                    if (method == "thread/tokenUsage/updated" && parameters.TryGetProperty("tokenUsage", out var earlyUsage) &&
                        earlyUsage.TryGetProperty("last", out var earlyLast))
                        _early[early] = (_early.GetValueOrDefault(early) ?? TurnTokens.None).Add(earlyLast);
                    else if (method == "item/completed" && parameters.TryGetProperty("item", out var earlyItem) &&
                        earlyItem.TryGetProperty("type", out var earlyType) && earlyType.GetString() == "agentMessage" &&
                        earlyItem.TryGetProperty("text", out var earlyText) && earlyText.GetString() is { Length: > 0 } message)
                        _earlyText[early] = message;
                    return;
                }
            }
        }
        switch (method) {
            case "thread/tokenUsage/updated" when Matches(parameters, "turnId") &&
                parameters.TryGetProperty("tokenUsage", out var usage) && usage.TryGetProperty("last", out var last):
                // The checkpoint is written under the same lock, so an older total can't overwrite a newer one.
                lock (_gate) {
                    _tokens = _tokens.Add(last);
                    checkpoint?.Invoke(_tokens);
                }
                break;
            case "item/completed" when Matches(parameters, "turnId") && parameters.TryGetProperty("item", out var item) &&
                item.TryGetProperty("type", out var type) && type.GetString() == "agentMessage" &&
                item.TryGetProperty("text", out var text) && !string.IsNullOrWhiteSpace(text.GetString()):
                LastMessage = text.GetString();
                break;
            case "turn/completed" when parameters.TryGetProperty("turn", out var turn) && turn.GetProperty("id").GetString() == TurnId:
                var error = turn.TryGetProperty("error", out var failure) ? CodexRunner.ErrorText(failure) : null;
                Complete(CodexRunner.Status(turn), CodexRunner.FinalText(turn), error);
                break;
        }
    }

    private bool Matches(JsonElement parameters, string name) => TurnId is not null &&
        parameters.TryGetProperty(name, out var value) && value.GetString() == TurnId;
}
