using System.Text.Json;
using DBAClientX;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    internal bool DiscussionIdRetired { get; init; }
    internal int PriorExchanges { get; init; }
    internal int ExchangeLimit { get; init; } = 3;
}

public sealed partial class CoordinationStore {
    internal int DiscussionExchangeLimit { get; init; } = 3;
    private sealed record DiscussionSnapshot(long Revision, string Json);
    private DiscussionSnapshot _discussionSnapshot = new(0, "{}");

    internal Func<string, string, CancellationToken, Task<string?>>? DiscussionAnswer { get; set; }

    internal async Task<DiscussionView[]> ReadDiscussionsAsync(CancellationToken token) =>
        (await ReadDiscussionRecordsAsync(token)).Select(record => record.View).ToArray();

    private async Task<DiscussionRecord[]> ReadDiscussionRecordsAsync(CancellationToken token) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        await using var db = await _database.OpenSessionAsync(path, token);
        var json = await db.ExecuteScalarAsync("SELECT json FROM coordination_discussions WHERE id=1", cancellationToken: token);
        return json is string value ? ReadDiscussions(value).Values.ToArray() : [];
    }

    internal Task<T> DiscussionAsync<T>(string id, Func<CoordinationEngine, T> command, DateTimeOffset now,
        CancellationToken token, string? budget = null) =>
        ExecuteAsync(null, (engine, _, _) => command(engine), now, token, null, discussionId: id, discussionBudget: budget);

    internal static Dictionary<string, DiscussionRecord> ReadDiscussions(string json) {
        var records = JsonSerializer.Deserialize<Dictionary<string, DiscussionRecord>>(json, Json);
        if (records is null || records.Any(pair => pair.Value?.View?.Id != pair.Key))
            throw new InvalidDataException("Discussion projection is unavailable.");
        return records;
    }

    private static async Task SaveDiscussionsAsync(SQLiteAsyncSession tx, CoordinationState state, string original,
        CancellationToken token) {
        var updated = JsonSerializer.Serialize(state.Discussions, Json);
        if (updated == original) return;
        // A delayed start must never recycle a pruned ID or its derived thread-message identities.
        // Retain only the removed IDs, in the same commit as the projection and any messages.
        var args = new Dictionary<string, object?> { ["json"] = updated };
        await tx.ExecuteNonQueryAsync("""
            INSERT INTO coordination_retired_discussions(id)
            SELECT key FROM json_each((SELECT json FROM coordination_discussions WHERE id=1))
            EXCEPT SELECT key FROM json_each(@json)
            """, args, token);
        if (await tx.ExecuteScalarAsync("""
            SELECT 1 FROM json_each(@json) d WHERE EXISTS
                (SELECT 1 FROM coordination_retired_discussions r WHERE r.id=d.key) LIMIT 1
            """, args, token) is not null)
            throw new CoordinationConflictException("discussion-id-retired");
        await tx.ExecuteNonQueryAsync("""
            INSERT INTO coordination_discussions(id,revision,json) VALUES(1,1,@json)
            ON CONFLICT(id) DO UPDATE SET revision=revision+1,json=excluded.json
            """, args, token);
    }
}
