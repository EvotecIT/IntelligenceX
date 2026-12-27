using IntelligenceX.Ledger.Contracts;
using V = IntelligenceX.Ledger.Contracts.TaskVerdicts;

namespace IntelligenceX.Ledger.Catalog;

internal static class OwnerProjection {
    internal static OwnerCard Board(TaskVerdictRow task) {
        var waiting = task.Verdict == V.WaitingOnYou;
        var merged = waiting && task.Reason == OwnerService.WaitingAfterMerge;
        var action = merged ? "The linked work has merged. Close the card if nothing is left." : waiting ? "Review the outstanding request in its original project." : task.Verdict switch {
            V.DoneClosable => "Verify acceptance before closing.",
            V.NeedsReplacement => "Reconcile the previous assignment.",
            V.Stale => "Check the last result and remaining dependencies.",
            _ => null
        };
        var version = OwnerTopics.Revision(new { task.Id, task.Title, task.Repo, task.BoardStatus, task.Verdict,
            task.Reason, task.UpdatedAtUtc, task.Url, task.Agent, task.PullRequests, task.SessionItemId,
            episode = task.Evidence.FirstOrDefault(e => e.StartsWith("attention-episode:", StringComparison.Ordinal)) });
        return new(task.Id, version, task.Title, task.Repo ?? "", waiting ? "decision" : "task",
            waiting ? "waiting" : task.Verdict, task.BoardStatus ?? task.Reason,
            task.Url, task.UpdatedAtUtc, null, action, 0, 0) { PullRequests = task.PullRequests, Merged = merged };
    }

    internal static OwnerDashboard Build(WorkReconcileView catalog, OwnerCard[] saved, DateTimeOffset now,
        string? repo, OwnerCard[] recent, string? id = null, OwnerCard[]? discussions = null) {
        if (repo != null && !OwnerTopics.Repo(repo)) throw new ArgumentException("Invalid repository.");
        bool Match(string? name) => repo == null || string.Equals(name, repo, StringComparison.OrdinalIgnoreCase);
        var coverage = catalog.Coverage.ToList();
        if (now - catalog.AsOfUtc > TimeSpan.FromMinutes(6)) coverage.Add("projection-stale");
        var byId = saved.ToDictionary(c => c.Id);
        // The current directory may now resolve a project that was unqualified at receipt time.
        OwnerCard WithReceipt(OwnerCard card) =>
            byId.TryGetValue(card.Id, out var savedCard) && card.Revision == savedCard.Revision
                ? savedCard with { Repo = card.Repo, Merged = card.Merged } : card;
        // A stored discussion receipt alone never keeps an escalation visible.
        var explicitTopics = saved.Where(c => OwnerTopics.ValidId(c.Id))
            .Concat((discussions ?? []).Select(WithReceipt)).ToArray();
        var urls = explicitTopics.Where(c => Match(c.Repo) && !OwnerTopics.Terminal(c) && c.Url != null && OwnerTopics.Attention(c))
            .Select(c => c.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = explicitTopics.Where(c => Match(c.Repo) && c.Status == "active" && c.Url != null)
            .Select(c => c.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var board = catalog.Tasks.Where(t => Match(t.Repo) && t.Verdict != V.Archived).Select(Board)
            .Where(c => !urls.Contains(c.Url) && (c.Status != V.DoneClosable || !active.Contains(c.Url) || c.Id == id))
            .Select(WithReceipt);
        var all = explicitTopics.Where(c => Match(c.Repo)).Concat(board).Select(c => OwnerTopics.Current(c, now))
            .OrderByDescending(c => c.UpdatedAtUtc).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
        var attention = all.Where(OwnerTopics.Attention).OrderBy(c => c.Merged)
            .ThenBy(c => c.Receipt is "answered" or "acknowledged" or "snoozed").ToArray();
        // Addressed agent issues belong to reconciliation, not the owner's portfolio.
        bool StaleGoal(OwnerCard card) => card.Status == "active" &&
            (card.GoalId != null || card.Kind == "initiative") && card.UpdatedAtUtc <= now.AddDays(-14);
        static bool MissingEvidence(OwnerCard card) => card.Kind == "milestone" && card.Status == "active" &&
            (card.TotalSteps == 0 || card.CompletedSteps < card.TotalSteps);
        OwnerCard Review(OwnerCard card) => card.NextAction != null ? card :
            StaleGoal(card) ? card with { NextAction = "Check goal activity and dependencies. No checkpoint in 14 days." } :
            MissingEvidence(card) && card.UpdatedAtUtc <= now.AddDays(-7)
                ? card with { NextAction = "Verify outstanding delivery evidence before closing this milestone." } : card;
        var roadmap = all.Where(c => !OwnerTopics.Terminal(c) && !OwnerTopics.Attention(c) &&
                !c.Id.StartsWith("issue:", StringComparison.Ordinal))
            .OrderByDescending(c => c.Id.StartsWith("topic:", StringComparison.Ordinal)).Select(Review).ToArray();
        var outcomes = all.Where(OwnerTopics.Terminal).Concat(recent.Where(c => Match(c.Repo)))
            .OrderByDescending(c => c.UpdatedAtUtc).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
        var metrics = new Dictionary<string, int> {
            ["staleGoals"] = roadmap.Count(StaleGoal),
            ["milestonesMissingEvidence"] = roadmap.Count(MissingEvidence),
            ["waitingOnOwner"] = attention.Count(c => c.WaitingOnOwner),
            ["waitingAfterMerge"] = attention.Count(c => c.Merged),
            ["activeTopics"] = all.Count(c => c.Status == "active"),
            ["needsReplacement"] = all.Count(c => c.Status == V.NeedsReplacement),
            ["stale"] = all.Count(c => c.Status == V.Stale),
            ["pendingVerification"] = all.Count(c => c.Status == V.DoneClosable),
            ["unread"] = attention.Count(c => !c.Merged && c.Receipt == null),
            ["completed"] = all.Count(c => c.Status == "completed"),
            ["recentMerges"] = outcomes.Count(c => c.Kind == "merge")
        };
        if (repo == null) metrics["archived"] = catalog.Counts.GetValueOrDefault(V.Archived);
        foreach (var state in new[] { "displayed", "acknowledged", "snoozed", "answered" })
            metrics[state] = attention.Count(c => c.Receipt == state);

        // Stay under the bounded CLI/MCP response limit, preserving space for each section.
        var truncated = catalog.Truncated;
        T[] Fit<T>(T[] rows, int budget) {
            var n = 0;
            foreach (var row in rows) {
                budget -= System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row, LedgerJson.Options).Length + 1;
                if (budget < 0) { truncated = true; break; }
                n++;
            }
            return rows[..n];
        }
        // The four variable sections total at most 2,000,000 bytes. Reserve the rest
        // of the 2 MiB limit for keys, dates and the fixed set of service metrics.
        OwnerCard[] SelectRows(OwnerCard[] rows) => id == null ? rows : rows.Where(c => c.Id == id).ToArray();
        var gaps = Fit(coverage.ToArray(), 100_000);
        var inbox = Fit(SelectRows(attention), 700_000);
        var plan = Fit(SelectRows(roadmap), 800_000);
        var results = Fit(SelectRows(outcomes), 400_000);
        return new(now, catalog.CatalogAtUtc, gaps, truncated, inbox, plan, results, metrics);
    }
}
