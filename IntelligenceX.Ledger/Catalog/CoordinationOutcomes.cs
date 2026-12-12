using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Storage;

namespace IntelligenceX.Ledger.Catalog;

internal static class CoordinationOutcomes {
    private const int MinimumSample = 10;
    private const int MaximumLimit = 12;

    internal static void Add(OwnerDashboard dashboard, string? repo, DiscussionFacts[] discussions,
        ProjectContextService.RepositoryAliasSnapshot? aliases, Dictionary<string, SessionReadCounts> reads, int? configuredLimit) {
        var metrics = dashboard.Metrics;
        var now = dashboard.AsOfUtc;
        bool Match(string key) => repo == null ||
            string.Equals(OwnerDiscussions.Repository(key, aliases), repo, StringComparison.OrdinalIgnoreCase);
        var selected = discussions.Where(d => Match(d.View.Project)).ToArray();
        var rows = selected.Select(d => d.View).ToArray();
        var totals = repo == null ? [reads.GetValueOrDefault("") ?? new SessionReadCounts(0, 0, 0, 0)] :
            reads.Where(p => p.Key.Length > 0 && Match(p.Key)).Select(p => p.Value).ToArray();
        static int Count(long n) => (int)Math.Min(int.MaxValue, n);
        metrics["coordinationHandoffReads"] = Count(totals.Sum(r => r.Exact + r.Inbox));
        metrics["coordinationPassiveReads"] = Count(totals.Sum(r => r.Passive));
        metrics["coordinationContextReads"] = Count(totals.Sum(r => r.Context));
        metrics["coordinationInboxReads"] = Count(totals.Sum(r => r.Inbox));
        if (configuredLimit is not { } limit) return;
        metrics["coordinationSampleSize"] = rows.Length;
        metrics["coordinationNotices"] = rows.Where(v => v.Notify).Sum(v => v.Round);
        metrics["coordinationAutomaticNotices"] = rows.Where(v => v.TaskId != null).Sum(v => v.Round);
        metrics["coordinationDelivered"] = selected.Sum(f => f.Delivered);
        metrics["coordinationRefused"] = selected.Sum(f => f.Refused);
        metrics["coordinationCompleted"] = rows.Count(v => v.State == "completed");
        metrics["coordinationDeclined"] = rows.Count(v => v.State == "declined");
        metrics["coordinationCancelled"] = rows.Count(v => v.State == "cancelled");
        metrics["coordinationExpired"] = rows.Count(v => v.State == "expired" ||
            (v.State is "open" or "needs-owner" && v.ExpiresAtUtc <= now));
        metrics["coordinationStale"] = rows.Count(v => v.State == "agreed" && v.UpdatedAtUtc <= now.AddDays(-7) ||
            v.State == "open" && v.ExpiresAtUtc > now && v.UpdatedAtUtc <= now.AddHours(-24));
        metrics["coordinationNeedsOwner"] = rows.Count(v => v.State == "needs-owner" && v.ExpiresAtUtc > now);
        metrics["coordinationLimitReached"] = selected.Count(f => f.HitLimit);
        metrics["coordinationRepeated"] = rows.GroupBy(v => (
                Pair: CoordinationEngine.DiscussionBudget(v.TaskId ?? "", v.Initiator, v.Peer), v.Project,
                Topic: v.Topic.ToUpperInvariant())).Sum(g => g.Count() - 1);

        // These are actual protocol transitions without a wake. They are not counterfactual
        // estimates of how many turns, tokens or dollars a user would otherwise have spent.
        var agreements = rows.Where(v => v.State is "agreed" or "completed").ToArray();
        metrics["coordinationAgreements"] = agreements.Length;
        metrics["coordinationPassiveAgreements"] = agreements.Count(v => !v.Notify);
        metrics["coordinationMissingEvidence"] = agreements.Count(v => v.State == "agreed");
        metrics["coordinationEvidenceReceipts"] = agreements.Sum(v =>
            (v.PeerEvidence == null ? 0 : 1) + (v.InitiatorEvidence == null ? 0 : 1));
        metrics["coordinationAgreementRounds"] = agreements.Sum(v => v.Round);
        metrics["coordinationFirstRound"] = agreements.Count(v => v.Round == 1);
        metrics["coordinationNoWakeTransitions"] = agreements.Length + metrics["coordinationEvidenceReceipts"] +
            rows.Where(v => !v.Notify).Sum(v => v.Round);
        foreach (var group in agreements.GroupBy(v => v.Round))
            metrics["coordinationAgreedIn" + group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)] = group.Count();
        metrics["coordinationExchangeLimit"] = limit;
        Recommend(metrics, discussions, limit, Match);
    }

    private static void Recommend(Dictionary<string, int> metrics, DiscussionFacts[] facts, int limit, Func<string, bool> matches) {
        // Each goal and unordered pair casts one observation, including prior spending.
        // Count only comparable, resolved or demonstrably capped automatic tasks.
        var sample = facts.Where(f => f.View.TaskId != null && f.View.Notify)
            .GroupBy(f => CoordinationEngine.DiscussionBudget(f.View.TaskId!, f.View.Initiator, f.View.Peer))
            // A restart can temporarily lower the effective cap without changing the saved limit.
            .Where(g => g.All(f => matches(f.View.Project) && f.View.ExchangeLimit == limit &&
                (!f.HitLimit || f.View.PriorExchanges + f.View.Round == limit)))
            .Where(g => {
                // A later discussion spends the same task budget, even in the opposite direction.
                // Only its last outcome can qualify the pair. Keep any earlier evidence of a cap.
                var latest = g.Max(f => f.View.PriorExchanges + f.View.Round);
                return g.Where(f => f.View.PriorExchanges + f.View.Round == latest)
                    .All(f => f.HitLimit || f.View.State is "completed" or "agreed");
            })
            .Select(g => (Used: g.Max(f => f.View.PriorExchanges + f.View.Round), Capped: g.Any(f => f.HitLimit)))
            .OrderBy(x => x.Used).ToArray();
        metrics["coordinationTaskSample"] = sample.Length;
        if (sample.Length < MinimumSample || limit == 0) return;
        var p90 = sample[(sample.Length * 9 - 1) / 10].Used;
        metrics["coordinationTaskP90"] = p90;
        // A capped exchange is censored. Never treat it as proof a smaller budget would work.
        var capped = sample.Count(x => x.Capped);
        var suggested = capped * 5 >= sample.Length ? Math.Min(MaximumLimit, limit + 1) :
            capped == 0 && p90 < limit ? Math.Max(1, limit - 1) : limit;
        if (suggested != limit) metrics["coordinationSuggestedLimit"] = suggested;
    }
}
