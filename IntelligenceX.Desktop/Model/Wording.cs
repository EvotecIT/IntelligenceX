using System.Globalization;

namespace IntelligenceX.Desktop.Model;

/// <summary>The sentences the app says about a snapshot, in one place so every surface says the same thing.</summary>
internal static class Wording {
    public const string NoReading = "–";

    public static string Headline(DeskSnapshot desk) => !desk.Ready ? "Looking around…" : desk.Fresh.Count switch {
        0 => Backlog(desk) > 0 ? "Nothing new" : "All clear",
        1 => "One thing needs you",
        var count => count + " things need you"
    };

    public static int Backlog(DeskSnapshot desk) => desk.Older.Count + desk.NeedsNotListed;

    public static string Subline(DeskSnapshot desk, double badAt) {
        if (!desk.Ready) return "Reading what's running on this PC.";
        var machines = desk.Working.Select(item => item.Machine).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var text = desk.Working.Count == 0 ? "No agents are working."
            : Count(desk.Working.Count, "agent") + " working" + (machines > 1 ? " on " + machines + " machines." : desk.Machines.Count <= 1 ? " on this PC." : ".");
        if (desk.Fresh.Count == 0 && Backlog(desk) > 0) text += " " + Count(Backlog(desk), "older decision") + " can wait for a quiet moment.";
        if (desk.Limits.FirstOrDefault() is { UsedPercent: { } used } tight && used >= badAt)
            text += " " + tight.Name + (used >= 100 ? " has run out" : " is nearly out") + (tight.ResetsAtUtc is { } reset ? " until " + When(reset, desk.AtUtc) + "." : ".");
        return text;
    }

    /// <summary>The fold row under the requests, or null when there is no backlog.</summary>
    public static string? OlderLine(DeskSnapshot desk) => Backlog(desk) == 0 ? null
        : desk.NeedsNotListed == 0 ? desk.Older.Count + " more, " + (desk.Older.Count == 1 ? "" : "all ") + "older than a week" : Backlog(desk) + " more are waiting";

    public static string? IdleLine(DeskSnapshot desk) => desk.Idle switch {
        0 => null, 1 => "1 more session is open but idle", var count => count + " more sessions are open but idle"
    };

    public static string Percent(double? used) => used is { } value ? Math.Round(value).ToString(CultureInfo.InvariantCulture) + "%" : NoReading;

    public static string LimitLine(LimitItem limit, DateTimeOffset now) {
        if (limit.UsedPercent is null) return "no recent reading";
        var window = limit.Window is { } span ? Window(span) : null;
        var reset = limit.ResetsAtUtc is { } at ? "resets " + When(at, now) : null;
        return string.Join(" · ", new[] { window, reset }.OfType<string>());
    }

    public static string LimitShort(LimitItem limit, DateTimeOffset now) =>
        limit.UsedPercent is null ? "no reading" : limit.ResetsAtUtc is { } at ? When(at, now) : limit.Window is { } span ? Window(span) : "";

    /// <summary>A coming time as people say it: the hour today, the weekday this week, otherwise the date. The
    /// clock follows the system; names of days and months match the English around them.</summary>
    public static string When(DateTimeOffset at, DateTimeOffset now) {
        var (then, today) = (at.ToLocalTime(), now.ToLocalTime());
        return then.Date == today.Date ? then.ToString("t", CultureInfo.CurrentCulture)
            : then.Date > today.Date && then.Date < today.Date.AddDays(7) ? then.ToString("ddd", CultureInfo.InvariantCulture)
            : then.ToString("d MMM", CultureInfo.InvariantCulture);
    }

    /// <summary>How long something has been going on.</summary>
    public static string Elapsed(DateTimeOffset since, DateTimeOffset now) {
        var span = now - since;
        return span < TimeSpan.FromMinutes(1) ? "just now"
            : span < TimeSpan.FromHours(1) ? (int)span.TotalMinutes + " min"
            : span < TimeSpan.FromDays(1) ? (int)span.TotalHours + " h " + span.Minutes.ToString("00", CultureInfo.InvariantCulture)
            : Count((int)span.TotalDays, "day");
    }

    public static string Ago(DateTimeOffset since, DateTimeOffset now) => Elapsed(since, now) is var text && text == "just now" ? text : text + " ago";

    public static string NotchLabel(DeskSnapshot desk) => (desk.Fresh.Count == 0 ? "Nothing new needs you" : Headline(desk)) + ", " + desk.Working.Count + " working" +
        (desk.Limits.FirstOrDefault() is { UsedPercent: not null } tight ? ", " + tight.Name + " " + Percent(tight.UsedPercent) + " used" : "");

    private static string Window(TimeSpan span) => span.TotalDays switch {
        >= 28 => "month", >= 6.5 and <= 7.5 => "week", >= 1 => Math.Round(span.TotalDays) + " days", _ => Math.Round(span.TotalHours) + " h"
    };

    private static string Count(int count, string noun) => count + " " + noun + (count == 1 ? "" : "s");
}
