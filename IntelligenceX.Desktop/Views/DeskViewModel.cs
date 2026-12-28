using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using DesktopForgeX;
using IntelligenceX.Desktop.Chat;
using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Views;

internal sealed class Command(Action run) : ICommand {
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}

internal sealed record AnswerRow(string Text, ICommand Pick);

/// <summary>One request. The row stays the same while its request does, so a button on it keeps the focus as the age next to it moves.</summary>
internal sealed class NeedRow(NeedItem item, IReadOnlyList<AnswerRow> answers, ICommand open) : Bindable {
    public NeedItem Item => item;
    public IReadOnlyList<AnswerRow> Answers => answers;
    public ICommand Open => open;
    public string Meta { get; private set; } = "";
    public bool Divided { get; private set; }

    public NeedRow With(string meta, bool divided) {
        if ((meta, divided) != (Meta, Divided)) { (Meta, Divided) = (meta, divided); Notify(); }
        return this;
    }

    public bool Shows(NeedItem other) => item with { Answers = [] } == other with { Answers = [] } && item.Answers.SequenceEqual(other.Answers);

    public string Mark => Item.Kind switch { NeedKind.Question => "?", NeedKind.Ready => "✓", _ => "!" };
    public bool IsBad => Item.Kind == NeedKind.Problem;
    public bool IsWarn => Item.Kind == NeedKind.Decision;
    public bool IsGood => Item.Kind == NeedKind.Ready;
    public bool HasAnswers => Answers.Count > 0;
    public bool HasAction => Item is { Action: not null, Url: not null };
}

internal sealed record WorkRow(string Title, string? Project, string Agent, string? Machine, string Time);

/// <summary>One limit on a ring. <see cref="Tone"/> says how close it is: warning past the warn mark, danger past the bad one.</summary>
internal sealed record LimitRow(string Name, double? Percent, string Value, string Line, string Short, Tone Tone) {
    /// <summary>How full the ring is, 0 to 1; null for no reading.</summary>
    public double? Share => Percent / 100;
    public string Number => Percent is { } value ? Math.Round(value).ToString("0") : Wording.NoReading;
    public string Label => Name + ", " + (Percent is null ? "no recent reading" : Value + " used, " + Line);
}

internal sealed record MachineRow(string Name, string Tag, string Note, bool IsWarn, bool IsBad);

internal sealed record ProjectRow(string Name, int Count);

/// <summary>What the views bind to. The notch, the glance panel and the pages share one instance, so they can't disagree.</summary>
internal sealed class DeskViewModel(DeskSettings settings, Func<NeedItem, string, Task<bool>> answer, Action<string> openLink) : INotifyPropertyChanged {
    private DeskSnapshot _desk = DeskSnapshot.Starting;
    private DeskSettings _settings = settings;
    private bool _showOlder;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The chat page and the list of chats.</summary>
    public ChatDesk? Chat { get; init; }

    /// <summary>What the settings page changes.</summary>
    public Preferences? Preferences { get; init; }

    public string Headline => Wording.Headline(_desk);
    public string Subline => Wording.Subline(_desk, _settings.BadPercent);
    public string WorkingText => _desk.Working.Count + " working";
    public int WorkingCount => _desk.Working.Count;
    public string NotchLabel => Wording.NotchLabel(_desk);
    public string NeedCount => _desk.Fresh.Count > 99 ? "99+" : _desk.Fresh.Count.ToString();
    public bool HasNeeds => _desk.Fresh.Count > 0;
    public bool HasNeedsTile => _desk.Fresh.Count > 0 || Wording.Backlog(_desk) > 0;
    public bool HasWork => _desk.Working.Count > 0;
    public string? IdleLine => Wording.IdleLine(_desk);
    public bool HasWorkTile => HasWork || IdleLine is not null;
    public string? OlderLine => Wording.OlderLine(_desk);
    public bool HasOlder => OlderLine is not null;
    public bool CanShowOlder => _desk.Older.Count > 0;
    public bool ShowOlder => _showOlder && CanShowOlder;
    public string OlderAction => !CanShowOlder ? "" : ShowOlder ? "Hide" : _desk.NeedsNotListed == 0 ? "Show" : "Show the latest " + _desk.Older.Count;
    public string GlanceMore => (_desk.Fresh.Count - GlanceNeeds.Count) is var more and > 0 ? more + " more" : "";
    public bool HasGlanceMore => GlanceMore.Length > 0;
    public bool HasLimits => Limits.Count > 0;
    public string MoreLimits => _desk.Limits.Count > Limits.Count ? "+" + (_desk.Limits.Count - Limits.Count) + " more" : "";
    public string MachinesTitle => _desk.Machines.Count <= 1 ? "This PC" : "Machines";
    public bool HasMachines => Machines.Count > 0;
    public bool HasProjects => Projects.Count > 0;
    public string Problem => string.Join(" ", _desk.Problems);
    public bool HasProblem => _desk.Problems.Count > 0;
    public LimitRow? Tightest => Limits.FirstOrDefault(limit => limit.Percent is not null);
    public string RingsLeftOver => Math.Max(0, _desk.Limits.Count - NotchRings.Count) is var more and > 0 ? "+" + more : "";
    public bool ShowsRings => _settings.Style == NotchStyle.Rings && NotchRings.Count > 0;
    public bool ShowsSummary => !ShowsRings;

    public ObservableCollection<NeedRow> Needs { get; } = [];
    public ObservableCollection<NeedRow> Older { get; } = [];
    public ObservableCollection<NeedRow> GlanceNeeds { get; } = [];
    public ObservableCollection<WorkRow> Work { get; } = [];
    public ObservableCollection<LimitRow> Limits { get; } = [];
    public ObservableCollection<LimitRow> NotchRings { get; } = [];
    public ObservableCollection<MachineRow> Machines { get; } = [];
    public ObservableCollection<ProjectRow> Projects { get; } = [];

    public ICommand ToggleOlder => new Command(() => { _showOlder = !_showOlder; Notify(); });

    public void Apply(DeskSettings settings) { _settings = settings; Apply(_desk); }

    /// <summary>Shows a snapshot. Call on the UI thread.</summary>
    public void Apply(DeskSnapshot desk) {
        _desk = desk;
        var needs = desk.Fresh.Select(Need).ToArray();
        var older = desk.Older.Select((item, index) => Need(item, index + 1)).ToArray();
        _rows = needs.Concat(older).ToDictionary(row => row.Item.Key);
        var limits = desk.Limits.Select(Limit).ToArray();
        Replace(Needs, needs);
        Replace(GlanceNeeds, needs.Take(_settings.GlanceNeeds));
        Replace(Older, older);
        Replace(Work, desk.Working.Select(item => new WorkRow(item.Title ?? item.Project ?? "Untitled session", item.Title is null ? null : item.Project,
            item.Agent, item.Machine, item.SinceUtc is { } since ? Wording.Elapsed(since, desk.AtUtc) : "")));
        Replace(Limits, limits.Take(_settings.GlanceLimits));
        Replace(NotchRings, limits.Take(_settings.MaxRings));
        Replace(Machines, desk.Machines.Select(Machine));
        Replace(Projects, desk.Working.Select(item => item.Project).OfType<string>().GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Select(group => new ProjectRow(group.Key, group.Count())));
        Notify();
    }

    private Dictionary<string, NeedRow> _rows = [];

    private NeedRow Need(NeedItem item, int index) {
        var row = _rows.TryGetValue(item.Key, out var known) && known.Shows(item) ? known
            : new NeedRow(item, item.Answers.Select(text => new AnswerRow(text, new Command(() => _ = answer(item, text)))).ToArray(), new Command(() => { if (item.Url is { } url) openLink(url); }));
        return row.With(item.SinceUtc is { } since ? item.Meta + " · " + Wording.Ago(since, _desk.AtUtc) : item.Meta, index > 0);
    }

    private LimitRow Limit(LimitItem item) => new(item.Name, item.UsedPercent, Wording.Percent(item.UsedPercent), Wording.LimitLine(item, _desk.AtUtc),
        Wording.LimitShort(item, _desk.AtUtc), item.UsedPercent >= _settings.BadPercent ? Tone.Danger : item.UsedPercent >= _settings.WarnPercent ? Tone.Warning : Tone.None);

    private MachineRow Machine(MachineItem item) {
        var working = _desk.Working.Count(work => string.Equals(work.Machine, item.Id, StringComparison.OrdinalIgnoreCase));
        return new(item.Id, item.IsThisPc && _desk.Machines.Count > 1 ? "this PC" : "", item.Problem ?? (working == 0 ? "idle" : working + " working"),
            item.Health == MachineHealth.Warn, item.Health == MachineHealth.Bad);
    }

    /// <summary>Changes only the rows that differ, so an update doesn't disturb hover, focus or scrolling.</summary>
    internal static void Replace<T>(ObservableCollection<T> rows, IEnumerable<T> next) {
        var index = 0;
        foreach (var row in next) {
            if (index == rows.Count) rows.Add(row);
            else if (!Equals(rows[index], row)) rows[index] = row;
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }

    // An empty name means every property: they all come from the one snapshot.
    private void Notify() => PropertyChanged?.Invoke(this, new(string.Empty));
}
