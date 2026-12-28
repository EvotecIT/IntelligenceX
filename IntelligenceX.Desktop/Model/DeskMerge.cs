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
        // A window can start again between two checks.
        var readings = known.SelectMany(part => part.Limits).DistinctBy(limit => limit.Key, StringComparer.OrdinalIgnoreCase).Select(limit => Readings.Current(limit, now)).ToArray();
        var asked = readings.Where(limit => limit.Remembered is null).ToArray();
        // The provider's own answer comes before what a Ledger remembers about the same account.
        var same = readings.Select(limit => (limit.Key, Asked: asked.FirstOrDefault(other => SameAccount(limit, other))?.Key)).Where(pair => pair.Asked is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Asked!, StringComparer.OrdinalIgnoreCase);
        var names = asked.Select(limit => limit.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var apart = readings.Where(limit => limit.Remembered is not null && !same.ContainsKey(limit.Key) && names.Contains(limit.Name)).Select(limit => limit.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Name(string key, string name) => apart.Contains(key) ? name + " · Ledger" : name;
        // The tightest limit first: it is the one the notch shows. A missing reading goes last.
        var limits = readings.Where(limit => !same.ContainsKey(limit.Key)).Select(limit => limit with { Name = Name(limit.Key, limit.Name) }).OrderByDescending(limit => limit.UsedPercent ?? -1).ToArray();
        var machines = known.SelectMany(part => part.Machines).GroupBy(machine => machine.Id, StringComparer.OrdinalIgnoreCase)
            // The sources see different sides of a machine, so the worst of what they say stands.
            .Select(group => group.MaxBy(machine => machine.Health)! with { IsThisPc = group.Any(machine => machine.IsThisPc) })
            .OrderByDescending(machine => machine.IsThisPc).ThenBy(machine => machine.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var saved = known.SelectMany(part => part.Resets).DistinctBy(reset => reset.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var told = saved.Select(reset => reset.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool IsFresh(NeedItem need) => need.SinceUtc is not { } since || now - since <= freshFor;
        return new(now, known.Length > 0, needs.Where(IsFresh).ToArray(), needs.Where(need => !IsFresh(need)).ToArray(),
            known.Sum(part => part.NeedsNotListed), working, work.Length - working.Length + known.Sum(part => part.IdleNotListed),
            limits, machines, known.Select(part => part.Problem).OfType<string>().ToArray()) {
            Usage = known.Select(part => part.Usage).FirstOrDefault(usage => usage is not null),
            Resets = saved.Where(reset => !(same.TryGetValue(reset.Key, out var key) && told.Contains(key))).Select(reset => reset.At(now) with { Account = Name(reset.Key, reset.Account) })
                .Where(reset => reset.Count > 0).OrderBy(reset => reset.ExpiresAtUtc ?? DateTimeOffset.MaxValue).ToArray(),
            GitHub = known.Select(part => part.GitHub).FirstOrDefault(desk => desk is not null),
            Ledger = known.Select(part => part.Ledger).FirstOrDefault(desk => desk is not null)
        };
    }

    /// <summary>A Ledger doesn't say which account its reading is from. Used windows that end
    /// at the same moments do, unless the Ledger saw more of one used: that is another account, or news, and stays on screen.</summary>
    private static bool SameAccount(LimitItem remembered, LimitItem asked) => remembered is { Remembered: { } provider, UsedPercent: > 0 } &&
        (asked.Key.Equals(provider, StringComparison.OrdinalIgnoreCase) || asked.Key.StartsWith(provider + ":", StringComparison.OrdinalIgnoreCase)) &&
        remembered.Others.Prepend(remembered).Where(one => one.UsedPercent > 0).All(one => asked.Others.Prepend(asked).Any(other => one.UsedPercent <= other.UsedPercent + 1 &&
            one.ResetsAtUtc is { } ends && other.ResetsAtUtc is { } end && (ends - end).Duration() < TimeSpan.FromMinutes(2)));

    /// <summary>One session seen by several sources: working if any of them sees it work, with each blank filled by the
    /// first source that knows.</summary>
    private static WorkItem Combine(IEnumerable<WorkItem> seen) => seen.Aggregate((first, next) => first with {
        Working = first.Working || next.Working, Title = first.Title ?? next.Title, Project = first.Project ?? next.Project,
        Machine = first.Machine ?? next.Machine, SinceUtc = first.SinceUtc ?? next.SinceUtc,
        Open = first.Open ?? next.Open, OpenHint = first.Open is null ? next.OpenHint : first.OpenHint
    });
}
