using System.Globalization;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    // Shared only by principals explicitly trusted for the same project. Never import native transcripts.
    private static string FeedProject(CoordinationPrincipal caller, string project) {
        Require(ProjectId(project) && (caller.Role == "operator" ||
            caller.Role == "client" && caller.RequesterId is null && caller.AllowsProject(project)), "project-required-or-denied");
        var key = caller.ProjectKeyForSubmission(project);
        // Keep history attached to a repository when the catalog changes its short identifier.
        var repository = caller.RepositoryAliases?.FirstOrDefault(pair => pair.Value == key).Key;
        Require(caller.RepositoryCatalogAvailable || repository is not null &&
            caller.ExplicitRepositoryProjects?.GetValueOrDefault(repository) == key, "project-directory-unavailable");
        return repository ?? key;
    }

    private static bool ValidText(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);

    private static bool ValidCommit(string? value) => value is null ||
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower);

    private static void ValidateUpdate(ProjectUpdate update) {
        Require(Id(update.Key) && update.ExpectedRevision >= 0 &&
            update.Kind is "task" or "finding" or "decision" or "answer" &&
            ValidText(update.Text, 1024) && ValidText(update.Evidence, 512) &&
            (update.NextAction is null || ValidText(update.NextAction, 256)) &&
            (update.BlockedBy is null || ValidText(update.BlockedBy, 256)) &&
            (update.Kind == "answer" ? ValidText(update.Question, 256) : update.Question is null) &&
            ValidCommit(update.Commit), "invalid-project-update");
    }

    internal async Task<ProjectEntry> UpdateProjectAsync(CoordinationPrincipal caller, ProjectUpdate update,
        DateTimeOffset now, CancellationToken token) {
        var project = FeedProject(caller, update.Project);
        update = update with { Project = project };
        ValidateUpdate(update);
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            return await db.RunInTransactionAsync(async (tx, ct) => {
                var args = new Dictionary<string, object?> { ["project"] = project, ["name"] = update.Key };
                var rows = await tx.QueryAsListAsync(
                    "SELECT revision,author,observed,body FROM project_entries WHERE project=@project AND name=@name",
                    row => new ProjectEntry(row.GetInt64(0), row.GetString(1),
                        DateTimeOffset.Parse(row.GetString(2), CultureInfo.InvariantCulture),
                        JsonSerializer.Deserialize<ProjectUpdate>(row.GetString(3), Json)!), args, cancellationToken: ct);
                var existing = rows.SingleOrDefault();
                if (existing?.Author == caller.Id && existing.Update == update) return existing;
                Require((existing?.Revision ?? 0) == update.ExpectedRevision, "project-update-conflict");
                Require(existing is null || existing.Author == caller.Id || caller.Role == "operator", "project-author-conflict");
                Require(update.ExpiresAtUtc > now && update.ExpiresAtUtc <= now.AddDays(90) &&
                    (!update.Withdraw || existing is not null), "invalid-update-lifetime");
                if (existing is null || existing.Update.Withdraw || existing.Update.ExpiresAtUtc <= now) {
                    // No original create can still be valid after 90 days. Keep withdrawals for offline readers too.
                    await tx.ExecuteNonQueryAsync("""
                        DELETE FROM project_entries WHERE project=@project AND
                        julianday(observed) < julianday(@cutoff)
                        """, new Dictionary<string, object?> { ["project"] = project, ["cutoff"] = now.AddDays(-91).ToString("O") }, ct);
                    var counts = await tx.QueryAsListAsync("""
                        SELECT count(*),count(*) FILTER(WHERE json_extract(body,'$.withdraw')=0 AND
                          julianday(json_extract(body,'$.expiresAtUtc')) > julianday(@now))
                        FROM project_entries WHERE project=@project
                        """, row => (Total: row.GetInt32(0), Active: row.GetInt32(1)),
                        new Dictionary<string, object?> { ["project"] = project, ["now"] = now.ToString("O") }, cancellationToken: ct);
                    Require(existing is not null || counts.Single().Total < 8192, "project-retention-limit");
                    Require(update.Withdraw || counts.Single().Active < 2048, "project-entry-limit");
                }
                args["author"] = caller.Id;
                args["observed"] = now.ToString("O", CultureInfo.InvariantCulture);
                args["body"] = JsonSerializer.Serialize(update, Json);
                var revision = await tx.ExecuteScalarAsync("""
                    INSERT OR REPLACE INTO project_entries(project,name,author,observed,body)
                    VALUES(@project,@name,@author,@observed,@body) RETURNING revision
                    """, args, ct);
                return new ProjectEntry(Convert.ToInt64(revision, CultureInfo.InvariantCulture), caller.Id, now, update);
            }, token);
        } finally { _gate.Release(); }
    }

    internal async Task<ProjectFeed> ProjectFeedAsync(CoordinationPrincipal caller, string project, string? consumer,
        string? key, long after, string? question, string? commit, DateTimeOffset now, CancellationToken token) {
        project = FeedProject(caller, project);
        Require(after >= 0 && (consumer is null || Id(consumer)) && (key is null || Id(key)) &&
            (question is null || ValidText(question, 256)) && ValidCommit(commit), "invalid-feed-filter");
        await using var db = await _database.OpenSessionAsync(path, token);
        if (consumer is not null) {
            var receipt = await db.ExecuteScalarAsync("""
                SELECT revision FROM project_receipts WHERE project=@project AND principal=@principal AND consumer=@consumer
                    AND updated >= unixepoch('now','-90 days')
                """, new Dictionary<string, object?> { ["project"] = project, ["principal"] = caller.Id, ["consumer"] = consumer }, token);
            after = Math.Max(after, Convert.ToInt64(receipt, CultureInfo.InvariantCulture));
        }
        // A subscription receives withdrawals too. Point lookups retain expired revisions for optimistic replacement.
        var sql = "SELECT revision,author,observed,body,max(revision) OVER (),count(*) OVER () " +
            "FROM project_entries WHERE project=@project AND revision>@after";
        var args = new Dictionary<string, object?> { ["project"] = project, ["after"] = after };
        if (key is not null) { sql += " AND name=@name"; args["name"] = key; }
        if (question is not null || (consumer is null && key is null)) {
            sql += " AND json_extract(body,'$.withdraw')=0 AND julianday(json_extract(body,'$.expiresAtUtc'))>julianday(@now)";
            args["now"] = now.ToString("O", CultureInfo.InvariantCulture);
        }
        if (question is not null) {
            sql += " AND json_extract(body,'$.question')=@question AND json_extract(body,'$.commit') IS @commit";
            args["question"] = question;
            args["commit"] = commit;
        }
        const int limit = 8;
        var rows = await db.QueryAsListAsync(sql + " ORDER BY revision LIMIT 8",
            row => (Entry: new ProjectEntry(row.GetInt64(0), row.GetString(1), DateTimeOffset.Parse(row.GetString(2), CultureInfo.InvariantCulture),
                JsonSerializer.Deserialize<ProjectUpdate>(row.GetString(3), Json)!), Latest: row.GetInt64(4), Total: row.GetInt32(5)),
            args, cancellationToken: token);
        var page = rows.Select(row => row.Entry).ToArray();
        var (_, latest, total) = rows.FirstOrDefault();
        if (question is not null && after == 0 && key is null && consumer is null) RecordLookup(project, caller.Id, total);
        return new(after, page.LastOrDefault()?.Revision ?? after, total > limit, page, latest, total);
    }

    internal async Task<ProjectReceipt> AcknowledgeProjectAsync(CoordinationPrincipal caller, ProjectReceipt receipt,
        CancellationToken token) {
        var project = FeedProject(caller, receipt.Project);
        Require(Id(receipt.Consumer) && receipt.Revision > 0, "invalid-project-receipt");
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            await db.ExecuteNonQueryAsync("DELETE FROM project_receipts WHERE updated < unixepoch('now','-90 days')",
                cancellationToken: token);
            var result = await db.ExecuteScalarAsync("""
                INSERT INTO project_receipts(project,principal,consumer,revision)
                SELECT @project,@principal,@consumer,@revision
                WHERE @revision <= (SELECT max(revision) FROM project_entries WHERE project=@project)
                AND (EXISTS (SELECT 1 FROM project_receipts WHERE project=@project AND principal=@principal AND consumer=@consumer)
                    OR (SELECT count(*) FROM project_receipts WHERE project=@project AND principal=@principal)<2048)
                ON CONFLICT(project,principal,consumer) DO UPDATE SET revision=max(revision,excluded.revision),updated=unixepoch()
                RETURNING revision
                """, new Dictionary<string, object?> { ["project"] = project, ["principal"] = caller.Id,
                    ["consumer"] = receipt.Consumer, ["revision"] = receipt.Revision }, token);
            Require(result is not null and not DBNull, "unknown-project-revision");
            return new(project, receipt.Consumer, Convert.ToInt64(result, CultureInfo.InvariantCulture));
        } finally { _gate.Release(); }
    }
}
