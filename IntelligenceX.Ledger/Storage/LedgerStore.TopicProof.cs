using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Storage;

public sealed partial class LedgerStore {
    internal async Task<TopicCandidate[]> PendingTopicChecksAsync(string after, CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("""
            SELECT c.json, a.json FROM owner_auto_close a JOIN owner_current c
                ON c.id=a.id AND json_extract(c.json,'$.revision')=a.revision
            ORDER BY CASE WHEN a.id>@after THEN 0 ELSE 1 END, a.id LIMIT 2
            """, row => new TopicCandidate(Read<OwnerCard>(row.GetString(0)), Read<TopicAutoClose>(row.GetString(1))),
            new Dictionary<string, object?> { ["after"] = after }, cancellationToken: token);
        return rows.ToArray();
    }

    internal Task<OwnerCard?> CompleteVerifiedTopicAsync(TopicCandidate candidate, TopicProof proof, TimeProvider clock,
        CancellationToken token) =>
        ChangeCardAsync(null, cards => Task.FromResult(TopicReconciliation.Complete(candidate, proof, cards, clock.GetUtcNow())),
            clock.GetUtcNow(), token);
}
