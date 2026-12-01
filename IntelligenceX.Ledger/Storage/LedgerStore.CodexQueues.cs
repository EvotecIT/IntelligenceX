using DBAClientX;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Hosting;

namespace IntelligenceX.Ledger.Storage;

public sealed partial class LedgerStore {
    private static Task<int> InitializeCodexQueuesAsync(SQLiteAsyncSession db, CancellationToken token) =>
        db.ExecuteNonQueryAsync("""
            CREATE TABLE IF NOT EXISTS codex_queues(machine TEXT NOT NULL,thread TEXT NOT NULL,observed TEXT NOT NULL,
                json TEXT NOT NULL, PRIMARY KEY(machine,thread));
            """, cancellationToken: token);

    internal async Task RecordCodexQueuesAsync(CodexQueueReport report, DateTimeOffset now, CancellationToken token) {
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            await db.RunInTransactionAsync(async (tx, ct) => {
                foreach (var (id, queue) in report.Queues) {
                    await tx.ExecuteNonQueryAsync("""
                        INSERT INTO codex_queues(machine,thread,observed,json) VALUES(@machine,@thread,@observed,@json)
                        ON CONFLICT(machine,thread) DO UPDATE SET observed=excluded.observed,json=excluded.json
                        WHERE excluded.observed>=codex_queues.observed
                        """, new Dictionary<string, object?> { ["machine"] = report.MachineId, ["thread"] = id.ToString("D"),
                            ["observed"] = queue.ObservedAtUtc.ToString("O"), ["json"] = Json(queue) }, ct);
                }
                await tx.ExecuteNonQueryAsync("DELETE FROM codex_queues WHERE machine=@machine AND observed<@retire",
                    new Dictionary<string, object?> { ["machine"] = report.MachineId, ["retire"] = now.AddDays(-1).ToString("O") }, ct);
            }, token);
        } finally { _gate.Release(); }
    }

    private static async Task<CodexQueueStatus?> ReadCodexQueueAsync(SQLiteAsyncSession db, string machine, Guid thread,
        DateTimeOffset now, bool lastKnown, CancellationToken token) {
        if (await db.ExecuteScalarAsync("SELECT json FROM codex_queues WHERE machine=@machine AND thread=@thread",
            new Dictionary<string, object?> { ["machine"] = machine, ["thread"] = thread.ToString("D") }, token) is not string json) return null;
        var queue = Read<CodexQueueStatus>(json);
        return lastKnown || now - queue.ObservedAtUtc > TimeSpan.FromMinutes(5)
            ? queue with { State = "stale", Pending = null, Complete = false } : queue;
    }
}
