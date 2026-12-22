using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>How long a limit that was read stays true.</summary>
internal static class Readings {
    /// <summary>A provider that misses a check keeps its last reading this long.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);
    /// <summary>A reading taken longer ago says nothing about today, even when it is reported again.</summary>
    private static readonly TimeSpan OldAfter = TimeSpan.FromDays(1);

    /// <summary>The limit as it can be shown: without its number when that is old, or when its window started again since.</summary>
    public static LimitItem Current(LimitItem limit, DateTimeOffset now) =>
        limit.ResetsAtUtc <= now || now - limit.ObservedAtUtc > OldAfter ? limit with { UsedPercent = null, ResetsAtUtc = null } : limit;
}
