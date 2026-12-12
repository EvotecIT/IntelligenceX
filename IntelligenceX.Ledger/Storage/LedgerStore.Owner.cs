using DBAClientX;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Catalog;

namespace IntelligenceX.Ledger.Storage;

public sealed partial class LedgerStore {
    internal async Task<OwnerCard[]> OwnerCardsAsync(CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        return (await db.QueryAsListAsync("SELECT json FROM owner_current",
            row => Read<OwnerCard>(row.GetString(0)), cancellationToken: token)).ToArray();
    }

    // Each revision contributes at most one observation to each measure, regardless of devices or retries.
    internal async Task AddOwnerMetricsAsync(OwnerDashboard view, string? repo, CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("""
            WITH first_receipts AS (
              SELECT json_extract(json,'$.receipt') AS state,
                MIN(MAX(0, unixepoch(recorded)-unixepoch(json_extract(json,'$.updatedAtUtc')))) AS elapsed
              FROM owner_history
              WHERE recorded >= @since AND device IS NOT NULL
                AND (@repo='' OR json_extract(json,'$.repo')=@repo COLLATE NOCASE)
              GROUP BY revision, json_extract(json,'$.receipt')
            )
            SELECT state, COUNT(*), CAST(AVG(elapsed) AS INTEGER) FROM first_receipts GROUP BY state
            """, r => (State: r.GetString(0), Count: r.GetInt32(1), Delay: r.IsDBNull(2) ? (int?)null : r.GetInt32(2)),
            new Dictionary<string, object?> { ["since"] = view.AsOfUtc.AddDays(-7).ToString("O"), ["repo"] = repo ?? "" },
            cancellationToken: token);
        foreach (var row in rows) {
            view.Metrics[row.State + "Revisions7d"] = row.Count;
            if (row.Delay != null && row.State != "snoozed") view.Metrics[row.State + "MeanSeconds7d"] = row.Delay.Value;
        }
    }

    internal Task<OwnerCard?> UpdateTopicAsync(TopicUpdate input, DateTimeOffset now, CancellationToken token) =>
        ChangeCardAsync(null, cards => OwnerTopics.Update(input, cards, now), now, token);

    internal Task<OwnerCard?> RespondAsync(OwnerReceipt input, Func<OwnerCard?>? liveBoard, DateTimeOffset now, CancellationToken token) =>
        ChangeCardAsync(input.Device, cards => {
            var current = cards.GetValueOrDefault(input.Id);
            if (input.Id.StartsWith("board:", StringComparison.Ordinal) || input.Id.StartsWith("issue:", StringComparison.Ordinal)) {
                // Resolve the current projection only after entering the serialized write.
                var board = liveBoard?.Invoke();
                if (board == null || input.Revision != board.Revision) return null;
                if (current?.Revision != board.Revision) current = board;
            }
            return current == null ? null : OwnerTopics.Respond(current, input, now);
        }, now, token);

    private async Task<OwnerCard?> ChangeCardAsync(string? device, Func<Dictionary<string, OwnerCard>, OwnerCard?> update,
        DateTimeOffset now, CancellationToken token) {
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            return await db.RunInTransactionAsync(async (tx, ct) => {
                var cards = (await tx.QueryAsListAsync("SELECT json FROM owner_current",
                    row => Read<OwnerCard>(row.GetString(0)), cancellationToken: ct)).ToDictionary(c => c.Id);
                var card = update(cards);
                if (card == null || ReferenceEquals(card, cards.GetValueOrDefault(card.Id))) return card;
                var args = new Dictionary<string, object?> { ["id"] = card.Id, ["json"] = Json(card) };
                await tx.ExecuteNonQueryAsync("INSERT OR REPLACE INTO owner_current(id,json) VALUES (@id,@json)", args, ct);
                args["revision"] = card.Revision;
                args["recorded"] = now.ToString("O");
                args["device"] = device;
                await tx.ExecuteNonQueryAsync("""
                    INSERT INTO owner_history(id,revision,recorded,device,json) VALUES (@id,@revision,@recorded,@device,@json)
                    """, args, ct);
                return card;
            }, cancellationToken: token);
        } finally { _gate.Release(); }
    }
}
