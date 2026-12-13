using System.Text.Json;
using DBAClientX;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    /// <summary>The native Stop hook reads the separate committed outbox without joining the writer queue.</summary>
    internal async Task<CoordinationWakePage> PendingClaudeMessagesAsync(CoordinationPrincipal caller, long? beforeOrder,
        string session, CancellationToken token) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        await using var db = await _database.OpenSessionAsync(path, token);
        return CoordinationEngine.PendingClaudeMessages((await ReadThreadMessagesAsync(db, token)).Values, caller, beforeOrder, session);
    }

    /// <summary>Wakes and messages are stored apart; the host confirms both from one feed.</summary>
    internal async Task<CoordinationWakePage> WakesAwaitingCodexPickupAsync(CoordinationPrincipal caller, long afterOrder, CancellationToken token) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        await using var db = await _database.OpenSessionAsync(path, token);
        var state = await ReadStateAsync(db, token);
        state.ThreadMessages = await ReadThreadMessagesAsync(db, token);
        return CoordinationEngine.WakesAwaitingCodexPickup(state, caller, afterOrder);
    }

    private static async Task<Dictionary<string, CoordinationWake>> ReadThreadMessagesAsync(SQLiteAsyncSession db, CancellationToken token) =>
        JsonSerializer.Deserialize<Dictionary<string, CoordinationWake>>(await db.ExecuteScalarAsync(
            "SELECT json FROM coordination_thread_messages WHERE id=1", cancellationToken: token) as string ?? "{}", Json)
            ?? throw new InvalidDataException("Thread message projection is unavailable.");
}
