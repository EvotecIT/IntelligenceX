using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>One ephemeral rendezvous per enrolled source. No payload enters the event store, spool or coordination jobs.</summary>
internal sealed class SessionContextRelay {
    private sealed class Slot {
        public TaskCompletionSource<bool> Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SessionContextJob? Job;
        public TaskCompletionSource<SessionContextResult>? Reply;
        public bool Taken;
    }

    private readonly Dictionary<string, Slot> _slots;
    private readonly TimeSpan _timeout;
    internal SessionContextRelay(IEnumerable<string> machines, TimeSpan? timeout = null) {
        _slots = machines.ToDictionary(m => m, _ => new Slot(), StringComparer.Ordinal);
        _timeout = timeout ?? TimeSpan.FromSeconds(19);
    }

    internal async Task<SessionContextResult> ReadAsync(SessionContextQuery query, CancellationToken token) {
        if (!query.Valid()) throw new ArgumentException("Invalid selector.");
        if (!_slots.TryGetValue(query.Machine, out var slot)) return new("not-enrolled", []);
        var reply = new TaskCompletionSource<SessionContextResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (slot) {
            if (slot.Job != null) return new("busy", []);
            slot.Job = new(Guid.NewGuid(), query);
            slot.Reply = reply;
            slot.Taken = false;
            slot.Signal.TrySetResult(true);
        }
        try {
            return await reply.Task.WaitAsync(_timeout, token);
        } catch (TimeoutException) {
            return new("source-timeout", []);
        } finally {
            lock (slot) {
                slot.Job = null;
                slot.Reply = null;
                slot.Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    internal async Task<SessionContextJob?> TakeAsync(string machine, CancellationToken token) {
        var slot = _slots[machine];
        Task signal;
        lock (slot) signal = slot.Signal.Task;
        try { await signal.WaitAsync(TimeSpan.FromSeconds(25), token); }
        catch (TimeoutException) { return null; }
        lock (slot) {
            if (signal != slot.Signal.Task || slot.Job == null || slot.Taken) return null;
            slot.Taken = true;
            return slot.Job;
        }
    }

    internal bool Complete(string machine, SessionContextReply reply) {
        var slot = _slots[machine];
        lock (slot) {
            if (!slot.Taken || slot.Job is not { } job || job.Id != reply.Id || reply.Result is not { Entries: { } entries } result)
                return false;
            var query = job.Query;
            if (result.State == "ok") {
                if (entries.Length < 1 || entries.Length > query.Limit ||
                    entries.Any(e => e?.Text is not { Length: > 0 and <= 6000 } ||
                        e.NextCursor != null && !(query with { Cursor = e.NextCursor }).Valid() ||
                        (query.Mode == "plan" ? e.Role != "plan" : e.Role != "assistant" && !(query.IncludeUser && e.Role == "user"))))
                    return false;
            } else if (entries.Length != 0 || result.State is not ("plan-unavailable" or "unavailable" or "ambiguous" or "invalid" or "empty" or "redacted" or "cursor-expired"))
                return false;
            return slot.Reply!.TrySetResult(result);
        }
    }

    internal enum Scope { Operator, Source }

    internal static bool Authenticate(HttpContext context, Scope scope, string bearer, LedgerSettings settings) {
        if (scope == Scope.Operator)
            return settings.ContextToken != null && LedgerRuntime.TokenEquals(bearer, settings.ContextToken);
        return context.Request.RouteValues["machine"] is string machine &&
            settings.ContextSources.TryGetValue(machine, out var key) && LedgerRuntime.TokenEquals(bearer, key);
    }

    internal static void Map(WebApplication app, LedgerSettings settings, Storage.LedgerStore store, Context.ProjectContextService catalog) {
        var relay = new SessionContextRelay(settings.ContextSources.Keys);
        const string prefix = "/api/ledger/v1/session-context";
        app.MapPost(prefix, async (SessionContextQuery input, CancellationToken ct) => {
            var result = await relay.ReadAsync(input, ct);
            await ReadAccounting.TryRecordAsync(t => store.RecordContextReadAsync(input, result, catalog, DateTimeOffset.UtcNow, t), ct);
            return result;
        })
            .WithMetadata(Scope.Operator);
        app.MapPost(prefix + "/{machine}/take", async (string machine, CancellationToken ct) =>
            await relay.TakeAsync(machine, ct) is { } job ? Results.Ok(job) : Results.NoContent()).WithMetadata(Scope.Source);
        app.MapPost(prefix + "/{machine}/reply", (string machine, SessionContextReply reply) =>
            relay.Complete(machine, reply) ? Results.NoContent() : Results.Conflict()).WithMetadata(Scope.Source);
    }
}
