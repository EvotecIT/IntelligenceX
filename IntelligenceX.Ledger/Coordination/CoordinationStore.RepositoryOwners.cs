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

    private static async Task<(CoordinationState State, string Json, bool MigrateOwners)> ReadProjectionAsync(
        SQLiteAsyncSession db, CancellationToken token) {
        var rows = await db.QueryAsListAsync("""
            SELECT s.json, o.revision, o.json FROM coordination_state s
            LEFT JOIN coordination_repository_owners o ON o.id=s.id
            WHERE s.id=1
            """, row => (Projection: row.GetString(0), Revision: row.IsDBNull(1) ? (long?)null : row.GetInt64(1),
                Owners: row.IsDBNull(2) ? null : row.GetString(2)),
            cancellationToken: token);
        var (projection, revision, owners) = rows.Single();
        var state = JsonSerializer.Deserialize<CoordinationState>(projection, Json)!;
        var currentOwners = owners is not null && revision == state.Policy.Revision;
        if (currentOwners)
            state.Policy.AllowedRepositoryOwners = JsonSerializer.Deserialize<string[]>(owners!, Json)!;
        return (state, projection, !currentOwners && state.Policy.AllowedRepositoryOwners.Length > 0);
    }

    private static Task SaveRepositoryOwnersAsync(SQLiteAsyncSession db, CoordinationPolicy policy, CancellationToken token) =>
        db.ExecuteNonQueryAsync("""
            INSERT OR REPLACE INTO coordination_repository_owners(id,revision,json) VALUES(1,@revision,@json)
            """, new Dictionary<string, object?> {
                ["revision"] = policy.Revision, ["json"] = JsonSerializer.Serialize(policy.AllowedRepositoryOwners, Json)
            }, token);
}
