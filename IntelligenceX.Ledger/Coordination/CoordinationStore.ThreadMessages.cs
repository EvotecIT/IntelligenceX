using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    /// <summary>The native Stop hook reads the separate committed outbox without joining the writer queue.</summary>
    internal async Task<CoordinationWakePage> PendingClaudeMessagesAsync(CoordinationPrincipal caller, long? beforeOrder,
        string session, CancellationToken token) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        await using var db = await _database.OpenSessionAsync(path, token);
        var json = await db.ExecuteScalarAsync("SELECT json FROM coordination_thread_messages WHERE id=1", cancellationToken: token);
        var messages = JsonSerializer.Deserialize<Dictionary<string, CoordinationWake>>(json as string ?? "{}", Json)
            ?? throw new InvalidDataException("Thread message projection is unavailable.");
        return CoordinationEngine.PendingClaudeMessages(messages.Values, caller, beforeOrder, session);
    }
}
