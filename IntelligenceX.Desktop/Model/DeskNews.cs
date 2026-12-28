namespace IntelligenceX.Desktop.Model;

/// <summary>Something worth telling the person while they look elsewhere. <see cref="Page"/> is the page that shows it.</summary>
internal sealed record DeskNotice(string Title, string Text, string Page);

/// <summary>
/// Decides which changes deserve a notification: a request that came up while the app runs, a limit that is nearly used
/// up, and that limit starting again. What was already so when the app started is on screen and is not told.
/// </summary>
internal sealed class DeskNews {
    private readonly Dictionary<string, DateTimeOffset> _told = [];
    private readonly Dictionary<string, DateTimeOffset?> _tight = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _read = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, NeedItem> _waiting = [];
    private DateTimeOffset? _since;

    /// <summary>What is new since the last snapshot. Every snapshot goes through here once, in order.</summary>
    public IReadOnlyList<DeskNotice> Take(DeskSnapshot desk, DeskSettings settings) {
        if (!desk.Ready) return [];
        _since ??= desk.AtUtc;
        return [.. Needs(desk), .. desk.Limits.Select(limit => Limit(limit, desk.AtUtc, settings)).OfType<DeskNotice>()];
    }

    private IEnumerable<DeskNotice> Needs(DeskSnapshot desk) {
        // A source that comes back brings its requests along again, so one is new only by its own time.
        var fresh = desk.Fresh.Where(need => AsksAnew(need) && need.SinceUtc is { } since && since > (_told.TryGetValue(need.Key, out var told) ? told : _since)).ToArray();
        foreach (var need in fresh) _told[need.Key] = need.SinceUtc!.Value;
        _waiting = desk.Fresh.ToDictionary(need => need.Key);
        return fresh.Length switch {
            0 => [], 1 => [new(fresh[0].Title, fresh[0].Why ?? fresh[0].Meta, "Agents")],
            _ => [new(fresh.Length + " new things need you", string.Join(", ", fresh.Take(3).Select(need => need.Title)) + (fresh.Length > 3 ? " and more" : ""), "Agents")]
        };
    }

    /// <summary>A question can be answered elsewhere and the next one asked between two readings, so it never seems to go away.
    /// Anything else that only changed its time, such as a comment on a board item, asks nothing new.</summary>
    private bool AsksAnew(NeedItem need) => !_waiting.TryGetValue(need.Key, out var before) || need.Kind == NeedKind.Question || (need.Title, need.Why) != (before.Title, before.Why);

    private DeskNotice? Limit(LimitItem limit, DateTimeOffset now, DeskSettings settings) {
        if (limit.UsedPercent is not { } used) return null;
        var first = _read.Add(limit.Key);
        var reset = limit.ResetsAtUtc is { } at ? "It resets " + Wording.WhenExactly(at, now) + "." : "";
        if (used >= settings.BadPercent) {
            var known = _tight.ContainsKey(limit.Key);
            _tight[limit.Key] = limit.ResetsAtUtc;
            return known || first ? null : new(limit.Name + (used >= 100 ? " has run out" : " is nearly used up"), (Used(limit) + reset).TrimEnd(), "Usage");
        }
        // A reading that only moved around the mark is no reset.
        if (!_tight.TryGetValue(limit.Key, out var ends) || !(ends <= now) && used >= settings.WarnPercent) return null;
        _tight.Remove(limit.Key);
        return new(limit.Name + " can be used again", Used(limit).TrimEnd(), "Usage");
    }

    private static string Used(LimitItem limit) => (limit.WindowName is { } window ? window + ": " : "") + Wording.Percent(limit.UsedPercent) + " used. ";
}
