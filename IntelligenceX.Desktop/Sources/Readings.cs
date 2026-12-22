using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Remembers the limits of one source, so an account that misses a check keeps its last reading for a while.</summary>
internal sealed class Readings {
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);
    /// <summary>A reading taken longer ago says nothing about today, even when it is reported again.</summary>
    private static readonly TimeSpan OldAfter = TimeSpan.FromDays(1);
    private readonly Dictionary<string, (LimitItem Limit, DateTimeOffset AtUtc)> _last = [];

    /// <summary>The limits of one check. The hour of a kept reading runs from the check that brought it.</summary>
    public LimitItem[] Take(IEnumerable<LimitItem> limits, DateTimeOffset now) => limits.Select(limit => {
        var current = Current(limit, now);
        if (current.UsedPercent is not null) _last[limit.Key] = (current, now);
        else if (_last.TryGetValue(limit.Key, out var last) && now - last.AtUtc < KeepFor) return Current(last.Limit, now);
        return current;
    }).ToArray();

    /// <summary>The window closest to running out stands for the account. One that is old, or that started again since, doesn't count.</summary>
    public static LimitItem Current(LimitItem limit, DateTimeOffset now) {
        LimitItem[] open = [.. limit.Others.Prepend(limit)
            .Where(window => window.UsedPercent is not null && !(window.ResetsAtUtc <= now) && !(now - window.ObservedAtUtc > OldAfter))
            .OrderByDescending(window => window.UsedPercent)];
        return open.Length == 0 ? Missing(limit) : open[0] with { Others = open[1..] };
    }

    /// <summary>The account without a reading.</summary>
    public static LimitItem Missing(LimitItem limit) => limit with { UsedPercent = null, ResetsAtUtc = null, Others = [] };
}
