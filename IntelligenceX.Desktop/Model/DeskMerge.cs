using IntelligenceX.Desktop.Sources;

namespace IntelligenceX.Desktop.Model;

/// <summary>Combines what the sources report into one snapshot.</summary>
internal static class DeskMerge {
    /// <param name="parts">One part per source, in the order the sources are listed. A null part hasn't reported yet.</param>
    /// <param name="now">Time the snapshot describes.</param>
    /// <param name="freshFor">Requests older than this are folded away.</param>
    public static DeskSnapshot Merge(IReadOnlyList<DeskPart?> parts, DateTimeOffset now, TimeSpan freshFor) {
        var known = parts.OfType<DeskPart>().ToArray();
        var needs = known.SelectMany(part => part.Needs).DistinctBy(need => need.Key).OrderByDescending(need => need.SinceUtc ?? now).ToArray();
        var work = known.SelectMany(part => part.Work).GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase).Select(Combine).ToArray();
        var working = work.Where(item => item.Working).OrderBy(item => item.SinceUtc ?? now).ToArray();
        // The tightest limit first: it is the one the notch shows. A missing reading goes last.
        var limits = known.SelectMany(part => part.Limits).DistinctBy(limit => limit.Key, StringComparer.OrdinalIgnoreCase)
            // A window can start again between two checks.
            .Select(limit => Readings.Current(limit, now)).OrderByDescending(limit => limit.UsedPercent ?? -1).ToArray();
        var machines = known.SelectMany(part => part.Machines).GroupBy(machine => machine.Id, StringComparer.OrdinalIgnoreCase)
            // The sources see different sides of a machine, so the worst of what they say stands.
            .Select(group => group.MaxBy(machine => machine.Health)! with { IsThisPc = group.Any(machine => machine.IsThisPc) })
            .OrderByDescending(machine => machine.IsThisPc).ThenBy(machine => machine.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        bool IsFresh(NeedItem need) => need.SinceUtc is not { } since || now - since <= freshFor;
        return new(now, known.Length > 0, needs.Where(IsFresh).ToArray(), needs.Where(need => !IsFresh(need)).ToArray(),
            known.Sum(part => part.NeedsNotListed), working, work.Length - working.Length + known.Sum(part => part.IdleNotListed),
            limits, machines, known.Select(part => part.Problem).OfType<string>().ToArray()) {
            Usage = known.Select(part => part.Usage).FirstOrDefault(usage => usage is not null),
            // The provider's own answer comes before what a Ledger remembers about the same account.
            Resets = known.SelectMany(part => part.Resets).DistinctBy(reset => reset.Account, StringComparer.OrdinalIgnoreCase)
                .Where(reset => !(reset.ExpiresAtUtc <= now)).OrderBy(reset => reset.ExpiresAtUtc ?? DateTimeOffset.MaxValue).ToArray(),
            GitHub = known.Select(part => part.GitHub).FirstOrDefault(desk => desk is not null),
            Ledger = known.Select(part => part.Ledger).FirstOrDefault(desk => desk is not null)
        };
    }

    /// <summary>One session seen by several sources: working if any of them sees it work, with each blank filled by the
    /// first source that knows.</summary>
    private static WorkItem Combine(IEnumerable<WorkItem> seen) => seen.Aggregate((first, next) => first with {
        Working = first.Working || next.Working, Title = first.Title ?? next.Title, Project = first.Project ?? next.Project,
        Machine = first.Machine ?? next.Machine, SinceUtc = first.SinceUtc ?? next.SinceUtc,
        Open = first.Open ?? next.Open, OpenHint = first.Open is null ? next.OpenHint : first.OpenHint
    });
}
