using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Storage;

namespace IntelligenceX.Ledger.Catalog;

/// <summary>Reconcile locally without holding up a display or polling GitHub on each request.</summary>
internal sealed class OwnerService(WorkCatalogService? catalog, LedgerRuntime runtime, LedgerStore store,
    WorkCatalogSettings? settings, CoordinationStore? coordination = null, Context.ProjectContextService? projects = null) : BackgroundService {
    private sealed record Snapshot(WorkReconcileView View, OwnerCard[] Merges);
    private Snapshot _current = new(new(DateTimeOffset.MinValue, null, [], [],
        [catalog == null ? "work-catalog-not-configured" : "projection-starting"], false), []);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (catalog == null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(3));
        do {
            try {
                var view = await catalog.ReconcileAsync((now, ct) => runtime.ItemsAsync(now, ct), null, null, 5000, stoppingToken);
                var snapshot = catalog.Snapshot;
                if (snapshot?.CapturedAtUtc != view.CatalogAtUtc) continue;
                var rows = view.Tasks;
                if (settings?.Board is { } config && snapshot != null) {
                    var board = snapshot.Board.ToDictionary(item => "board:" + item.Id);
                    rows = rows.Select(row => board.TryGetValue(row.Id, out var item) ?
                        WithBoardContext(row, item, config) : row).ToArray();
                }
                var recent = snapshot?.PullStates.Where(p => !p.Value.Retained && p.Value.State == "merged" &&
                        p.Value.MergedAtUtc >= view.AsOfUtc.AddDays(-7) && Uri.TryCreate(p.Key, UriKind.Absolute, out _))
                    .Select(p => new OwnerCard("merge:" + p.Key, OwnerTopics.Revision(p.Key), p.Value.Title ?? p.Key,
                        string.Join("/", new Uri(p.Key).AbsolutePath.Split('/').Skip(1).Take(2)), "merge", "merged",
                        "Linked pull request merged", p.Key, p.Value.MergedAtUtc, null, null, 0, 0)).ToArray() ?? [];
                Volatile.Write(ref _current, new(view with { Tasks = rows }, recent));
            } catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is not OutOfMemoryException) {
                var last = Volatile.Read(ref _current);
                Volatile.Write(ref _current, last with { View = last.View with {
                    Coverage = last.View.Coverage.Append("projection-failed").Distinct().ToArray()
                } });
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>The board still names a person, but the work it links to has merged.</summary>
    internal const string WaitingAfterMerge = "board-waiting-after-merge";
    /// <summary>The linked work has merged and a person still has to accept it or answer the assigned session.</summary>
    internal const string RequestAfterMerge = "board-request-after-merge";

    // A linked merge never hides a board hold. It is reported apart from open requests, unless the hold is for
    // acceptance or the assigned session is asking something now. Each case has its own reason, so a response
    // recorded before the merge doesn't carry over to the request that follows it.
    internal static TaskVerdictRow WithBoardContext(TaskVerdictRow row, CatalogBoardItem item, WorkBoardSettings config) {
        var merged = row.Reason is "pull-requests-merged" or "pull-request-merged-board-open" or "pull-request-closed-board-open" &&
            row.Evidence.Any(fact => fact.StartsWith(TaskReconciler.AllMerged, StringComparison.Ordinal)) &&
            !row.MissingFacts.Any(fact => fact is "completion-criteria-unverified" or "pull-request-links-capped");
        var asking = row.Evidence.Contains(TaskReconciler.CurrentQuestion);
        var acceptance = config.AwaitsAcceptance(item);
        var waiting = acceptance || (!string.IsNullOrWhiteSpace(item.NextActor)
            ? config.WaitingMarkers.Contains(item.NextActor, StringComparer.OrdinalIgnoreCase)
            : config.WaitingStatuses.Contains(item.Status, StringComparer.OrdinalIgnoreCase) ||
              config.WaitingMarkers.Contains(item.HoldReason, StringComparer.OrdinalIgnoreCase) ||
              asking && row.Verdict == TaskVerdicts.DoneClosable);
        if (!waiting && row.Verdict == TaskVerdicts.WaitingOnYou &&
            (!string.IsNullOrWhiteSpace(item.NextActor) || row.Reason is "session-finished-task-open" or "session-usage-limit"))
            row = row with { Verdict = "waiting-on-collaborator", Reason = "assigned-to-collaborator" };
        var link = row.Url ?? $"https://github.com/orgs/{config.Organization}/projects/{config.ProjectNumber}?pane=issue&itemId={item.Id}";
        if (!waiting || row.Reason == "issue-closed-board-open" || item.Archived || config.DoneStatuses.Contains(item.Status, StringComparer.OrdinalIgnoreCase))
            return row with { Url = link };
        return row with { Url = link, Verdict = TaskVerdicts.WaitingOnYou,
            Reason = !merged ? "board-waiting-for-you" : acceptance || asking ? RequestAfterMerge : WaitingAfterMerge };
    }

    internal async Task<OwnerDashboard> ReadAsync(string? repo, string? id, CancellationToken token) {
        var current = Volatile.Read(ref _current);
        var saved = await store.OwnerCardsAsync(token);
        var facts = coordination == null ? [] : await coordination.DiscussionFactsAsync(token);
        var aliases = (projects ?? coordination?.ProjectContext) is { } context && (repo != null || facts.Any(d => d.View.State == "needs-owner"))
            ? await context.RepositoryAliasesAsync(token) : null;
        var now = DateTimeOffset.UtcNow;
        var discussions = facts.Select(d => OwnerDiscussions.Card(d.View, now, aliases)).OfType<OwnerCard>().ToArray();
        var result = OwnerProjection.Build(current.View, saved, now, repo, current.Merges, id, discussions);
        await store.AddOwnerMetricsAsync(result, repo, token);
        if (id == null)
            CoordinationOutcomes.Add(result, repo, facts, aliases, await store.SessionReadsAsync(now, token),
                coordination?.DiscussionExchangeLimit);
        if (repo == null && id == null && ReadAccounting.Missed is > 0 and var missed)
            result.Metrics["coordinationMissedReadsSinceStart"] = missed;
        return result;
    }

    internal Task<OwnerCard?> RespondAsync(OwnerReceipt input, CancellationToken token) {
        if (string.IsNullOrWhiteSpace(input.Id)) throw new ArgumentException("Missing identity.");
        return store.RespondAsync(input, () => CurrentBoard(input.Id), DateTimeOffset.UtcNow, token,
            async ct => (await DiscussionsAsync(ct)).FirstOrDefault(c => c.Id == input.Id));
    }

    private async Task<OwnerCard[]> DiscussionsAsync(CancellationToken token) {
        if (coordination is null) return [];
        var discussions = await coordination.ReadDiscussionsAsync(token);
        var aliases = coordination.ProjectContext is { } context && discussions.Any(d => d.State == "needs-owner")
            ? await context.RepositoryAliasesAsync(token) : null;
        var now = DateTimeOffset.UtcNow;
        return discussions.Select(d => OwnerDiscussions.Card(d, now, aliases)).OfType<OwnerCard>().ToArray();
    }

    private OwnerCard? CurrentBoard(string id) {
        var current = Volatile.Read(ref _current).View;
        var board = current.Tasks.FirstOrDefault(t => t.Id == id);
        if (board != null && (catalog?.Snapshot?.CapturedAtUtc != current.CatalogAtUtc ||
            DateTimeOffset.UtcNow - current.AsOfUtc > TimeSpan.FromMinutes(6) ||
            current.Coverage.Any(c => c is "catalog-stale" or "projection-failed" or "board-not-read" ||
                c.StartsWith("board-incomplete", StringComparison.Ordinal) || c.StartsWith("refresh-failed", StringComparison.Ordinal)) ||
            board.MissingFacts.Contains("board-observation-stale"))) return null;
        return board == null ? null : OwnerProjection.Board(board);
    }

    internal enum Scope { Owner, Topic }

    internal static void Map(WebApplication app, OwnerService service, LedgerStore store) {
        const string prefix = "/api/ledger/v1/";
        app.MapGet(prefix + "owner-dashboard", (string? repo, string? id, CancellationToken ct) => service.ReadAsync(repo, id, ct));
        app.MapPost(prefix + "owner-receipt", async (OwnerReceipt input, CancellationToken ct) =>
            await service.RespondAsync(input, ct) is { } card ? Results.Ok(card) : Results.Conflict()).WithMetadata(Scope.Owner);
        app.MapPost(prefix + "topics", async (TopicUpdate input, CancellationToken ct) =>
            await store.UpdateTopicAsync(input, DateTimeOffset.UtcNow, ct) is { } card ? Results.Ok(card) : Results.Conflict()).WithMetadata(Scope.Topic);
    }
}
