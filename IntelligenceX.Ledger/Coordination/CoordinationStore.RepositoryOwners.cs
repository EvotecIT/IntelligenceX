using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DBAClientX;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    // Older writers use strict projection deserialization. Keep the new setting beside the legacy policy.
    private static void OmitRepositoryOwnersFromLegacyPolicy(JsonTypeInfo type) {
        if (type.Type != typeof(CoordinationPolicy)) return;
        foreach (var property in type.Properties.Where(property => property.Name == "allowedRepositoryOwners"))
            property.ShouldSerialize = static (_, _) => false;
    }

    private async Task<(CoordinationState State, string Json, bool MigrateOwners, string Discussions)> ReadProjectionAsync(
        SQLiteAsyncSession db, CancellationToken token) {
        // Avoid copying discussion histories on every unrelated heartbeat. Only share immutable bytes from
        // a committed revision. Every reader gets its own dictionary if it actually inspects discussions.
        var known = Volatile.Read(ref _discussionSnapshot);
        var rows = await db.QueryAsListAsync("""
            SELECT s.json, o.revision, o.json, d.revision,
                CASE WHEN d.revision <> @known THEN d.json END FROM coordination_state s
            LEFT JOIN coordination_repository_owners o ON o.id=s.id
            LEFT JOIN coordination_discussions d ON d.id=s.id
            WHERE s.id=1
            """, row => (Projection: row.GetString(0), Revision: row.IsDBNull(1) ? (long?)null : row.GetInt64(1),
                Owners: row.IsDBNull(2) ? null : row.GetString(2), DiscussionRevision: row.IsDBNull(3) ? 0 : row.GetInt64(3),
                Discussions: row.IsDBNull(4) ? null : row.GetString(4)),
            new Dictionary<string, object?> { ["known"] = known.Revision },
            cancellationToken: token);
        var (projection, revision, owners, discussionRevision, changed) = rows.Single();
        var discussions = discussionRevision == 0 ? "{}" : changed ?? known.Json;
        if (changed is not null) Volatile.Write(ref _discussionSnapshot, new(discussionRevision, changed));
        var state = JsonSerializer.Deserialize<CoordinationState>(projection, Json)!;
        state.DiscussionProjection = new(() => ReadDiscussions(discussions));
        var currentOwners = owners is not null && revision == state.Policy.Revision;
        if (currentOwners)
            state.Policy.AllowedRepositoryOwners = JsonSerializer.Deserialize<string[]>(owners!, Json)!;
        return (state, projection, !currentOwners && state.Policy.AllowedRepositoryOwners.Length > 0, discussions);
    }

    private static Task SaveRepositoryOwnersAsync(SQLiteAsyncSession db, CoordinationPolicy policy, CancellationToken token) =>
        db.ExecuteNonQueryAsync("""
            INSERT OR REPLACE INTO coordination_repository_owners(id,revision,json) VALUES(1,@revision,@json)
            """, new Dictionary<string, object?> {
                ["revision"] = policy.Revision, ["json"] = JsonSerializer.Serialize(policy.AllowedRepositoryOwners, Json)
            }, token);
}
