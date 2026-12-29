using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DBAClientX;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    // Keep the existing live and archive JSON readable by the previous writer on application-only rollback.
    private static void OmitQuestionPickupFromLegacyProjections(JsonTypeInfo type) {
        if (type.Type != typeof(CoordinationQuestion)) return;
        foreach (var property in type.Properties.Where(property => property.Name == "pickup"))
            property.ShouldSerialize = static (_, _) => false;
    }

    private sealed record StoredQuestionPickup(string Request, int Number, string Attempt, CoordinationQuestionPickup Pickup);

    private static async Task<Dictionary<(string Request, int Number), StoredQuestionPickup>> ReadQuestionPickupsAsync(
        SQLiteAsyncSession db, IEnumerable<string> requests, CancellationToken token) {
        var rows = await db.QueryAsListAsync("""
            SELECT request,number,attempt,json FROM coordination_question_pickups
            WHERE request IN (SELECT value FROM json_each(@requests))
            """, row => new StoredQuestionPickup(row.GetString(0), row.GetInt32(1), row.GetString(2),
                JsonSerializer.Deserialize<CoordinationQuestionPickup>(row.GetString(3), Json)!),
            new Dictionary<string, object?> { ["requests"] = JsonSerializer.Serialize(requests) }, cancellationToken: token);
        return rows.ToDictionary(row => (row.Request, row.Number));
    }

    private static CoordinationQuestion WithQuestionPickup(CoordinationQuestion question,
        Dictionary<(string Request, int Number), StoredQuestionPickup> pickups) =>
        pickups.TryGetValue((question.RequestId, question.Number), out var evidence) &&
        question.Delivery?.AttemptId == evidence.Attempt ? question with { Pickup = evidence.Pickup } : question;

    private static async Task LoadQuestionPickupsAsync(SQLiteAsyncSession db, CoordinationState state, CancellationToken token,
        IEnumerable<string>? requests = null) {
        if (state.Questions.Count == 0) return;
        var pickups = await ReadQuestionPickupsAsync(db,
            requests ?? state.Questions.Values.Select(question => question.RequestId).Distinct(StringComparer.Ordinal), token);
        if (pickups.Count == 0) return;
        foreach (var key in state.Questions.Keys.ToArray())
            state.Questions[key] = WithQuestionPickup(state.Questions[key], pickups);
    }

    private static async Task<CoordinationArchiveEntry[]> LoadArchivedPickupsAsync(SQLiteAsyncSession db,
        IReadOnlyList<CoordinationArchiveEntry> entries, CancellationToken token) {
        var requests = entries.Where(entry => entry.Questions is { Length: > 0 }).Select(entry => entry.RequestId).ToArray();
        var pickups = requests.Length == 0 ? [] : await ReadQuestionPickupsAsync(db, requests, token);
        return entries.Select(entry => entry with {
            Questions = (entry.Questions ?? []).OfType<CoordinationQuestion>()
                .Select(question => WithQuestionPickup(question, pickups)).ToArray()
        }).ToArray();
    }

    private static async Task SaveQuestionPickupsAsync(SQLiteAsyncSession db, IEnumerable<CoordinationQuestion> changed,
        CancellationToken token) {
        foreach (var question in changed)
            await db.ExecuteNonQueryAsync("""
                INSERT OR REPLACE INTO coordination_question_pickups(request,number,attempt,json)
                VALUES(@request,@number,@attempt,@json)
                """, new Dictionary<string, object?> {
                    ["request"] = question.RequestId, ["number"] = question.Number, ["attempt"] = question.Delivery!.AttemptId,
                    ["json"] = JsonSerializer.Serialize(question.Pickup, Json)
                }, token);
    }
}
