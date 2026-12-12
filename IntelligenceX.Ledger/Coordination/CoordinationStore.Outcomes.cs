using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

internal sealed record DiscussionFacts(DiscussionView View, bool HitLimit, int Delivered, int Refused);

public sealed partial class CoordinationStore {
    // Limit journal lookups to the IDs in the bounded, retained projection. No events or
    // session identifiers go to the dashboard. Retired IDs cannot acquire a second history.
    internal async Task<DiscussionFacts[]> DiscussionFactsAsync(CancellationToken token) {
        var records = await ReadDiscussionRecordsAsync(token);
        var views = records.Select(r => r.View).ToArray();
        if (views.Length == 0) return [];
        static IEnumerable<string> Notices(DiscussionView view) => view.Notify
            ? Enumerable.Range(1, view.Round).Select(round => CoordinationEngine.NoticeId(view.Id, round)) : [];
        var keys = views.SelectMany(view => Notices(view).Append(view.Id)).Distinct().ToArray();
        await using var db = await _database.OpenSessionAsync(path, token);
        var changes = await db.QueryAsListAsync("""
            SELECT request,stage,json_extract(json,'$.evidenceRef')
            FROM coordination_changes
            WHERE request IN (SELECT value FROM json_each(@keys))
              AND (stage='discussion-counter' OR
                   (stage IN ('wake-delivered','wake-refused') AND json_extract(json,'$.evidenceRef')='discussion-notice'))
            """, r => (Id: r.GetString(0), Stage: r.GetString(1), Revision: r.IsDBNull(2) ? null : r.GetString(2)),
            new Dictionary<string, object?> { ["keys"] = JsonSerializer.Serialize(keys) }, cancellationToken: token);
        var delivered = changes.Where(c => c.Stage == "wake-delivered").Select(c => c.Id).ToHashSet();
        var refused = changes.Where(c => c.Stage == "wake-refused").Select(c => c.Id).ToHashSet();
        var counters = changes.Where(c => c.Stage == "discussion-counter").Select(c => (c.Id, c.Revision)).ToHashSet();
        return records.Select(record => {
            var v = record.View;
            var capped = record.History.Append(v).Any(snapshot => snapshot.State == "needs-owner" &&
                counters.Contains((snapshot.Id, snapshot.Revision)));
            var ids = Notices(v).ToArray();
            return new DiscussionFacts(v, capped,
                ids.Count(delivered.Contains), ids.Count(refused.Contains));
        }).ToArray();
    }
}
