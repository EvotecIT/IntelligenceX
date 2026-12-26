using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    // Order identifies the immutable wake-due event. Keep the full head there so a restart
    // needs neither a new projection format nor assumptions about the text of a wake.
    internal async Task<((string Repo, int Pr)[] Pulls, Dictionary<long, string> Heads,
        Dictionary<string, DateTimeOffset> Rearmed)> CiWatchesAsync(CancellationToken token) {
        var wakes = await ReadAsync(state => state.Wakes.Values.Where(w => w.Repo is not null && w.Pr is not null &&
            CoordinationEngine.Unsent(w)).ToArray(), token).ConfigureAwait(false);
        // A rearmed wake keeps its previous due order until the next outcome.
        var orders = wakes.Select(w => w.Order).ToArray();
        Dictionary<long, string> heads = [];
        if (orders.Length > 0) {
            await using var db = await _database.OpenSessionAsync(path, token);
            var events = await db.QueryAsListAsync("""
                SELECT json FROM coordination_changes
                WHERE sequence IN (SELECT value FROM json_each(@orders)) AND stage='wake-due'
                """, row => JsonSerializer.Deserialize<CoordinationChange>(row.GetString(0), Json)!,
                new Dictionary<string, object?> { ["orders"] = JsonSerializer.Serialize(orders) }, cancellationToken: token);
            foreach (var change in events)
                if (change.EvidenceRef is { Length: > 0 } head) heads.Add(change.Sequence, head);
        }
        // A close notification, access failure or timeout is itself the requested follow-up.
        var pulls = wakes.Where(w => w.State == "waiting" || heads.ContainsKey(w.Order))
            .Select(w => (w.Repo!.ToLowerInvariant(), w.Pr!.Value)).Distinct().ToArray();
        // A timer can promote a rearmed wait while the GitHub request is in flight.
        // Its first pickup timestamp survives the new order. A first-time timeout has no such entry.
        var rearmed = wakes.Where(w => w.State == "waiting" && w.DueAtUtc.HasValue && heads.ContainsKey(w.Order))
            .ToDictionary(w => w.Id, w => w.DueAtUtc!.Value, StringComparer.Ordinal);
        return (pulls, heads, rearmed);
    }
}
