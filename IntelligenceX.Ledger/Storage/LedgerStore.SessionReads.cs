using DBAClientX;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Storage;

/// <summary>Useful calls in the last thirty UTC calendar days. Passive is a subset of Exact and Inbox.</summary>
internal sealed record SessionReadCounts(long Exact, long Inbox, long Passive, long Context);

public sealed partial class LedgerStore {
    private const int SessionReadDays = 30;
    private const int MaxSessionReadProjectsPerDay = 4096;

    // Included in the same SQLite backup as the writer. No session identifier, cursor, content or per-call timestamp.
    private static Task<int> InitializeSessionReadsAsync(SQLiteAsyncSession db, CancellationToken token) =>
        db.ExecuteNonQueryAsync("""
            CREATE TABLE IF NOT EXISTS session_reads (
              day INTEGER NOT NULL, project TEXT NOT NULL, exact INTEGER NOT NULL, inbox INTEGER NOT NULL,
              passive INTEGER NOT NULL, context INTEGER NOT NULL, PRIMARY KEY(day,project)) WITHOUT ROWID;
            """, cancellationToken: token);

    /// <summary>The empty key counts each useful request once, even when an inbox spans several projects.</summary>
    internal async Task<Dictionary<string, SessionReadCounts>> SessionReadsAsync(DateTimeOffset now, CancellationToken token = default) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("""
            SELECT project,SUM(exact),SUM(inbox),SUM(passive),SUM(context) FROM session_reads
            WHERE day BETWEEN @first AND @today GROUP BY project
            """, row => (Project: row.GetString(0), Counts: new SessionReadCounts(row.GetInt64(1), row.GetInt64(2),
                row.GetInt64(3), row.GetInt64(4))), SessionReadWindow(now), cancellationToken: token);
        return rows.ToDictionary(row => row.Project, row => row.Counts, StringComparer.Ordinal);
    }

    private static Dictionary<string, object?> SessionReadWindow(DateTimeOffset now) {
        var day = DateOnly.FromDateTime(now.UtcDateTime).DayNumber;
        return new() { ["first"] = day - SessionReadDays + 1, ["today"] = day };
    }

    internal Task RecordHandoffReadAsync(string action, DiscussionResult result, CoordinationPrincipal caller,
        DateTimeOffset now, CancellationToken token, bool bestEffort = false) {
        if (action is not ("read" or "inbox") || result.Items.Length == 0) return Task.CompletedTask;
        var projects = new Dictionary<string, bool>(StringComparer.Ordinal) { [""] = result.Items.Any(item => !item.Notify) };
        foreach (var item in result.Items) {
            var key = caller.ProjectKey(item.Project);
            if (CoordinationValidation.ProjectId(key)) projects[key] = projects.GetValueOrDefault(key) || !item.Notify;
        }
        return bestEffort ? Hosting.ReadAccounting.TryRecordAsync(t => RecordSessionReadsAsync(action, projects, now, t), token)
            : RecordSessionReadsAsync(action, projects, now, token);
    }

    internal Task RecordContextReadAsync(SessionContextQuery query, SessionContextResult result,
        ProjectContextService catalog, DateTimeOffset now, CancellationToken token, bool bestEffort = false) {
        if (result.State != "ok" || result.Entries.Length == 0) return Task.CompletedTask;
        return bestEffort ? Hosting.ReadAccounting.TryRecordAsync(t => RecordContextProjectAsync(query, catalog, now, t), token)
            : RecordContextProjectAsync(query, catalog, now, token);
    }

    private async Task RecordContextProjectAsync(SessionContextQuery query, ProjectContextService catalog,
        DateTimeOffset now, CancellationToken token) {
        var projects = new Dictionary<string, bool>(StringComparer.Ordinal) { [""] = false };
        // Use the writer's exact native lookup and its existing repository index. A short name or ambiguous
        // match cannot establish a project. No selector or session text is carried into the write transaction.
        await using (var db = await _database.OpenSessionAsync(path, token)) {
            var repos = await db.QueryAsListAsync("""
                SELECT r.repo FROM session_lookup s LEFT JOIN repository_sessions r ON s.item=r.item
                WHERE s.machine=@machine AND s.provider=@provider AND s.native=@native LIMIT 2
                """, row => row.IsDBNull(0) ? null : row.GetString(0), new Dictionary<string, object?> {
                    ["machine"] = query.Machine, ["provider"] = query.Provider, ["native"] = query.SessionId
                }, cancellationToken: token);
            if (repos.Count == 1 && CoordinationProjects.GitHubProject(repos[0]) is { } repo) {
                var aliases = await catalog.RepositoryAliasesAsync(token);
                var key = CoordinationProjects.ProjectKey(repo);
                var project = aliases.Aliases.GetValueOrDefault(key) ?? key;
                if (CoordinationValidation.ProjectId(project)) projects[project] = false;
            }
        }
        await RecordSessionReadsAsync("context", projects, now, token);
    }

    private async Task RecordSessionReadsAsync(string action, Dictionary<string, bool> projects,
        DateTimeOffset now, CancellationToken token) {
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            await db.RunInTransactionAsync(async (tx, ct) => {
                var args = SessionReadWindow(now);
                await tx.ExecuteNonQueryAsync("DELETE FROM session_reads WHERE day<@first", args, ct);
                args["exact"] = action == "read" ? 1 : 0;
                args["inbox"] = action == "inbox" ? 1 : 0;
                args["context"] = action == "context" ? 1 : 0;
                args["cap"] = MaxSessionReadProjectsPerDay;
                foreach (var (project, passive) in projects) {
                    args["project"] = project;
                    args["passive"] = passive ? 1 : 0;
                    await tx.ExecuteNonQueryAsync("""
                        INSERT INTO session_reads(day,project,exact,inbox,passive,context)
                        SELECT @today,@project,@exact,@inbox,@passive,@context
                        WHERE @project='' OR EXISTS(SELECT 1 FROM session_reads WHERE day=@today AND project=@project)
                          OR (SELECT COUNT(*) FROM session_reads WHERE day=@today AND project!='')<@cap
                        ON CONFLICT(day,project) DO UPDATE SET exact=exact+excluded.exact,inbox=inbox+excluded.inbox,
                          passive=passive+excluded.passive,context=context+excluded.context
                        """, args, ct);
                }
            }, token);
        } finally { _gate.Release(); }
    }
}
