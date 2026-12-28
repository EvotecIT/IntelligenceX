using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using DesktopForgeX;
using DesktopForgeX.Charts;
using IntelligenceX.Desktop.Chat;
using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Limits;

namespace IntelligenceX.Desktop.Views;

/// <summary>One of a few choices next to each other, such as "7 days".</summary>
internal sealed class ChoiceRow(string text, Action pick) : Bindable {
    public string Text => text;
    public ICommand Pick { get; } = new Command(pick);
    public bool IsOn { get; private set; }
    public void Set(bool on) { if (IsOn != on) { IsOn = on; Notify(); } }
}

/// <summary>One window of an account's limit: how full it is, when it starts again and whether it lasts until then.</summary>
internal sealed record WindowRow(string Name, double Share, string Percent, string Reset, string? Pace, bool RunsOut, Tone Tone) {
    public string Label => Name + ", " + Percent + " used, " + Reset;
}

internal sealed record AccountRow(string Name, IReadOnlyList<WindowRow> Windows, string? Note) {
    public bool Equals(AccountRow? other) => other is not null && (Name, Note) == (other.Name, other.Note) && Windows.SequenceEqual(other.Windows);
    public override int GetHashCode() => Name.GetHashCode();
}

internal sealed record ResetRow(string Account, string Count, string? Expires, string? Note);

internal sealed record UsedModelRow(string Name, string Provider, string Tokens, string Cost, double Share);

/// <summary>The Usage page: what is left of each limit, and what was used over days.</summary>
internal sealed class UsagePage : Bindable {
    private const int ModelsListed = 8;
    private DeskSnapshot _desk = DeskSnapshot.Starting;
    private DeskSettings _settings = new();
    private bool _off;
    private int _days = 30;
    private bool _byTokens;
    private (IReadOnlyList<UsageSlice>? Slices, int Days, bool ByTokens, DateOnly Today) _drawn;

    public UsagePage() {
        ChoiceRow Range(int days) => new(days + " days", () => { _days = days; Draw(); });
        Ranges = [Range(7), Range(30), Range(90)];
        Units = [new("Cost", () => { _byTokens = false; Draw(); }), new("Tokens", () => { _byTokens = true; Draw(); })];
        Draw();
    }

    public IReadOnlyList<ChoiceRow> Ranges { get; }
    public IReadOnlyList<ChoiceRow> Units { get; }
    public ObservableCollection<AccountRow> Accounts { get; } = [];
    public ObservableCollection<ResetRow> Resets { get; } = [];
    public ObservableCollection<UsedModelRow> Models { get; } = [];
    public ChartData Chart { get; private set; } = ChartData.Empty;
    public string Cost { get; private set; } = "";
    public string Tokens { get; private set; } = "";
    public string Today { get; private set; } = "";
    public string CostNote { get; private set; } = "";
    public string? MoreModels { get; private set; }

    public bool IsOff => _off;
    public bool IsOn => !_off;
    public bool HasAccounts => Accounts.Count > 0;
    public bool HasNoAccounts => !HasAccounts;
    public bool HasResets => Resets.Count > 0;
    public string NoLimitsTitle => _settings.ReadProviderLimits ? "No limits yet" : "Limits are off";
    public string NoLimitsText => _settings.ReadProviderLimits ? "The providers are asked every few minutes. One without a sign-in on this PC stays out."
        : "Turn on “Read limits with my sign-ins” in the menu of the tray icon. IntelligenceX then asks the providers with the sign-ins on this PC.";
    private bool HasSlices => _desk.Usage?.Slices.Count > 0;
    public bool HasHistory => HasSlices;
    /// <summary>The first read is still going, so there is nothing to show but how far it is.</summary>
    public bool IsLoading => !HasSlices && (_desk.Usage is null || _desk.Usage.Reading is not null);
    public bool IsEmpty => !HasSlices && !IsLoading;
    public string EmptyTitle => Problem is null ? "Nothing used yet" : "Usage couldn't be read";
    public string EmptyText => Problem ?? "Codex, Claude, Copilot and LM Studio keep logs on this PC. What they used shows up here.";
    public string Progress => (_desk.Usage?.Reading ?? "Looking for logs") + "…";
    public string? Problem => _desk.Usage?.Problem;
    public bool HasProblem => HasSlices && Problem is not null;
    public string Freshness => _desk.Usage switch {
        { Reading: { } reading } => reading + "…", { ReadAtUtc: { } at } => "Read " + Wording.Ago(at, _desk.AtUtc), _ => ""
    };

    public void Apply(DeskSnapshot desk, DeskSettings settings, bool off) {
        (_desk, _settings, _off) = (desk, settings, off);
        DeskViewModel.Replace(Accounts, desk.Limits.Select(Account));
        DeskViewModel.Replace(Resets, desk.Resets.Select(item => new ResetRow(item.Account, item.Count == 1 ? "1 reset saved" : item.Count + " resets saved",
            item.ExpiresAtUtc is { } at ? (item.Count == 1 ? "Expires " : "The first expires ") + Wording.WhenExactly(at, desk.AtUtc) : null, item.Note)));
        Draw();
    }

    private AccountRow Account(LimitItem limit) => new(limit.Name, limit.UsedPercent is null ? [] : limit.Others.Prepend(limit).Where(window => window.UsedPercent is not null)
        .OrderBy(window => window.Window ?? TimeSpan.MaxValue).Select(Window).ToArray(),
        limit.UsedPercent is null ? "No recent reading." : limit.ObservedAtUtc is { } seen && _desk.AtUtc - seen > TimeSpan.FromMinutes(15) ? "As of " + Wording.Ago(seen, _desk.AtUtc) : null);

    private WindowRow Window(LimitItem window) {
        var used = window.UsedPercent ?? 0;
        var forecast = ProviderLimitForecasting.BuildForecast(new("window", "window", used, window.ResetsAtUtc, windowDuration: window.Window), _desk.AtUtc);
        // Minutes into a window every pace looks wild.
        var early = window is { ResetsAtUtc: { } reset, Window: { } length } && length - (reset - _desk.AtUtc) < length / 10;
        var runsOut = used >= 100 || !early && forecast is { ExhaustsBeforeReset: true };
        return new(window.Window is { } span ? Wording.Window(span) : "limit", Math.Clamp(used / 100, 0, 1), Wording.Percent(used),
            window.ResetsAtUtc is { } at ? "resets " + Wording.WhenExactly(at, _desk.AtUtc) : "reset time not known",
            used >= 100 ? "used up" : early || forecast is null ? null : forecast.EstimatedExhaustionAtUtc is { } end ? "at this pace it runs out " + Wording.WhenExactly(end, _desk.AtUtc) : "lasts until then at this pace",
            runsOut, used >= _settings.BadPercent ? Tone.Danger : used >= _settings.WarnPercent ? Tone.Warning : Tone.None);
    }

    /// <summary>Rebuilds the chart and the totals, but only for another reading, range or day: the page also hears the clock.</summary>
    private void Draw() {
        var today = DateOnly.FromDateTime((_desk.AtUtc == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : _desk.AtUtc).ToLocalTime().DateTime);
        for (var index = 0; index < Ranges.Count; index++) Ranges[index].Set(_days == index switch { 0 => 7, 1 => 30, _ => 90 });
        Units[0].Set(!_byTokens);
        Units[1].Set(_byTokens);
        var next = (_desk.Usage?.Slices, _days, _byTokens, today);
        if (_drawn != next) { _drawn = next; Fill(_desk.Usage?.Slices ?? [], today); }
        Notify();
    }

    private void Fill(IReadOnlyList<UsageSlice> all, DateOnly today) {
        var days = Enumerable.Range(1 - _days, _days).Select(today.AddDays).ToArray();
        var slices = all.Where(slice => slice.Day >= days[0] && slice.Day <= today).ToArray();
        double Value(UsageSlice slice) => _byTokens ? slice.Tokens : (double)slice.Cost;
        // Colours follow the provider, whatever the range or the unit.
        var names = all.Select(slice => slice.Provider).Distinct().Order(StringComparer.Ordinal).ToArray();
        var byDay = slices.ToLookup(slice => (slice.Provider, slice.Day));
        // Month names match the English around them, whatever the system's language.
        string[] Names(string format) => days.Select(day => day.ToString(format, CultureInfo.InvariantCulture)).ToArray();
        Chart = new ChartData(Names("d MMM"), Names("ddd d MMM"), ChartPalette.Assign(names).Select(entry => new ChartSeries(entry.Name,
            days.Select(day => (names.Contains(entry.Name) ? byDay[(entry.Name, day)] : names[(ChartPalette.Slots - 1)..].SelectMany(name => byDay[(name, day)])).Sum(Value)).ToArray()) { Slot = entry.Slot })
            .Where(series => series.Values.Any(value => value > 0)).ToArray()) { Unit = _byTokens ? "tokens" : "", Format = _byTokens ? Wording.Tokens : Wording.Dollars };
        Cost = Wording.Dollars((double)slices.Sum(slice => slice.Cost));
        Tokens = Wording.Tokens(slices.Sum(slice => slice.Tokens));
        var now = slices.Where(slice => slice.Day == today).ToArray();
        Today = Wording.Dollars((double)now.Sum(slice => slice.Cost));
        var unpriced = slices.Sum(slice => slice.Unpriced);
        CostNote = (slices.Any(slice => slice.Estimated > 0) ? "Worked out from the logs at the providers' API prices. With a subscription you pay its price instead." : "As the providers wrote it in their logs.") +
            (unpriced > 0 ? " " + Wording.Tokens(unpriced) + " tokens have no known price and are left out of the cost." : "");
        var models = slices.GroupBy(slice => (slice.Model, slice.Provider)).Select(group => (group.Key, Tokens: group.Sum(slice => slice.Tokens), Cost: group.Sum(slice => slice.Cost),
            Unpriced: group.Sum(slice => slice.Unpriced), Value: group.Sum(Value))).OrderByDescending(row => row.Value).ThenByDescending(row => row.Tokens).ToArray();
        var top = models.Length == 0 ? 0 : models[0].Value;
        DeskViewModel.Replace(Models, models.Take(ModelsListed).Select(row => new UsedModelRow(row.Key.Model, row.Key.Provider, Wording.Tokens(row.Tokens),
            row.Cost == 0 && row.Unpriced > 0 ? "no price" : Wording.Dollars((double)row.Cost), top <= 0 ? 0 : row.Value / top)));
        MoreModels = models.Length > ModelsListed ? "+" + (models.Length - ModelsListed) + " more" : null;
    }
}
