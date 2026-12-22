using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>How long a limit that was read stays true.</summary>
internal static class Readings {
    /// <summary>A provider that misses a check keeps its last reading this long.</summary>
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);
    /// <summary>A reading taken longer ago says nothing about today, even when it is reported again.</summary>
    private static readonly TimeSpan OldAfter = TimeSpan.FromDays(1);

    /// <summary>Whether a reading from an earlier check still stands in for one that is missing now.</summary>
    public static bool StandsIn(DateTimeOffset readAt, DateTimeOffset now) => now - readAt < KeepFor;

    /// <summary>What is left of earlier limits when a check brought none.</summary>
    public static LimitItem[] Kept(IEnumerable<LimitItem> limits, DateTimeOffset readAt, DateTimeOffset now) =>
        limits.Select(limit => StandsIn(readAt, now) ? Current(limit, now) : Blank(limit)).ToArray();

    private static LimitItem Blank(LimitItem limit) => limit with { UsedPercent = null, ResetsAtUtc = null };

    /// <summary>The limit as it can be shown: without its number when that is old, or when its window started again since.</summary>
    public static LimitItem Current(LimitItem limit, DateTimeOffset now) =>
        limit.ResetsAtUtc <= now || now - limit.ObservedAtUtc > OldAfter ? Blank(limit) : limit;
}
