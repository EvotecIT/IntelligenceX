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
internal sealed class NeedRow : Bindable {
    private readonly Func<NeedItem, string, Task<bool>> _answer;
    private bool _busy;

    public NeedRow(NeedItem item, Func<NeedItem, string, Task<bool>> answer, Action<string> openLink) {
        (Item, _answer) = (item, answer);
        Answers = item.Answers.Select(text => new AnswerRow(text, new Command(() => _ = SendAsync(text, "Sent: " + text, "That answer may not have arrived. The request changed, or its source can't be reached.")))).ToArray();
        Open = new Command(() => {
            if (item.Url is { } url) openLink(url);
            else if (item.Action is { } action) _ = SendAsync(action, null, "That didn't open from here. Open " + (item.Kind == NeedKind.Problem ? "a terminal and sign in there." : "the session in its own app."));
        });
    }

    public NeedItem Item { get; }
    public IReadOnlyList<AnswerRow> Answers { get; }
    public ICommand Open { get; }
    /// <summary>What became of a click: on its way, delivered, or why not.</summary>
    public string? Outcome { get; private set; }
    public bool HasOutcome => Outcome is not null;
    public bool Failed { get; private set; }
    public bool IsFree => !_busy;
    public string Meta { get; private set; } = "";
    public bool Divided { get; private set; }

    public NeedRow With(string meta, bool divided) {
        if ((meta, divided) != (Meta, Divided)) { (Meta, Divided) = (meta, divided); Notify(); }
        return this;
    }

    /// <summary>One answer at a time, and none after it was taken: the request goes away with the next reading.</summary>
    internal async Task SendAsync(string answer, string? done, string failed) {
        if (_busy) return;
        (_busy, Failed, Outcome) = (true, false, done is null ? "Opening…" : "Sending…");
        Notify();
        bool taken;
        try { taken = await _answer(Item, answer); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Answer not delivered: " + error.Message); taken = false; }
        (_busy, Failed, Outcome) = (taken && done is not null, !taken, taken ? done : failed);
        Notify();
    }

    public bool Shows(NeedItem other) => Item with { Answers = [] } == other with { Answers = [] } && Item.Answers.SequenceEqual(other.Answers);

    public string Mark => Item.Kind switch { NeedKind.Question => "?", NeedKind.Ready => "✓", _ => "!" };
    public bool IsBad => Item.Kind == NeedKind.Problem;
    public bool IsWarn => Item.Kind == NeedKind.Decision;
    public bool IsGood => Item.Kind == NeedKind.Ready;
    public bool HasAnswers => Answers.Count > 0;
    public bool HasAction => Item.Action is not null;
}

/// <summary>One working agent. The row stays while its session works, so it keeps the focus and what became of a click.</summary>
internal sealed class WorkRow : Bindable {
    private bool _busy;

    public WorkRow(WorkItem item) => (Item, Open) = (item, new Command(() => _ = OpenAsync()));

    public WorkItem Item { get; private set; }
    public string Title => Item.Title ?? Item.Project ?? "Untitled session";
    public string? Project => Item.Title is null ? null : Item.Project;
    public string Time { get; private set; } = "";
    public bool CanOpen => Item.Open is not null;
    public ICommand Open { get; }
    public string? Outcome { get; private set; }
    public bool HasOutcome => Outcome is not null;

    public WorkRow With(WorkItem item, string time) {
        // Each reading brings its own way to open, which is no change to show.
        var same = time == Time && CanOpen == item.Open is not null && Item with { Open = null } == item with { Open = null };
        (Item, Time) = (item, time);
        if (!same) Notify();
        return this;
    }

    internal async Task OpenAsync() {
        if (_busy || Item.Open is not { } open) return;
        (_busy, Outcome) = (true, "Opening…");
        Notify();
        bool opened;
        try { opened = await open(); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Not opened: " + error.Message); opened = false; }
        (_busy, Outcome) = (false, opened ? null : "That didn't open from here. Open it in its own app.");
        Notify();
    }
}

/// <summary>A project agents work in. A click shows only its agents; another click, or "All", shows everything again.</summary>

/// <summary>One limit on a ring. <see cref="Tone"/> says how close it is: warning past the warn mark, danger past the bad one.</summary>
internal sealed record LimitRow(string Name, double? Percent, string Value, string Line, string Short, Tone Tone) {
    /// <summary>How full the ring is, 0 to 1; null for no reading.</summary>
    public double? Share => Percent / 100;
    public string Number => Percent is { } value ? Math.Round(value).ToString("0") : Wording.NoReading;
    public string Label => Name + ", " + (Percent is null ? "no recent reading" : Value + " used, " + Line);
}

internal sealed record MachineRow(string Name, string Tag, string Note, bool IsWarn, bool IsBad);

/// <summary>How the providers are signed in on one machine.</summary>
internal sealed record SignInGroup(string Machine, IReadOnlyList<SignInRow> Rows) {
    public bool Equals(SignInGroup? other) => other is not null && Machine == other.Machine && Rows.SequenceEqual(other.Rows);
    public override int GetHashCode() => Machine.GetHashCode();
}

internal sealed record SignInRow(string Provider, string State, string? Detail, bool IsWarn, bool IsBad);

internal sealed record ChangeRow(string Text, string Meta, bool IsWarn, bool IsBad);

internal sealed class ProjectRow(string? project, Action<string?> pick) : Bindable {
    public string? Project => project;
    public string Name => project ?? "All";
    public int Count { get; private set; }
    public bool IsOn { get; private set; }
    public ICommand Pick { get; } = new Command(() => pick(project));

    public ProjectRow With(int count, bool on) {
        if ((count, on) != (Count, IsOn)) { (Count, IsOn) = (count, on); Notify(); }
        return this;
    }
}

/// <summary>What the views bind to. The notch, the glance panel and the pages share one instance, so they can't disagree.</summary>
internal sealed class DeskViewModel(DeskSettings settings, Func<NeedItem, string, Task<bool>> answer, Action<string> openLink) : INotifyPropertyChanged {
    private DeskSnapshot _desk = DeskSnapshot.Starting;
    private DeskSettings _settings = settings;
    private bool _showOlder;
    private string? _project;
    private readonly DeskNews _news = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the UI thread for each change that deserves a notification.</summary>
    public event Action<DeskNotice>? News;

    public UsagePage Usage { get; } = new();
    public GitHubPage GitHub { get; } = new(openLink);

    public bool HasLedger => _desk.Ledger is not null;
    public string? LedgerState => _desk.Ledger?.State;
    public string? LedgerDetail => _desk.Ledger?.Detail;
    public string? LedgerProblem => _desk.Ledger?.Problem;
    public bool LedgerIsWarn => _desk.Ledger?.Health == MachineHealth.Warn;
    public bool LedgerIsBad => _desk.Ledger?.Health == MachineHealth.Bad;
    public bool HasChanges => Changes.Count > 0;
    public bool HasSignIns => SignIns.Count > 0;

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
    /// <summary>With a single project there is nothing to choose.</summary>
    public bool HasProjects => Projects.Count > 2;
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
    public ObservableCollection<SignInGroup> SignIns { get; } = [];
    public ObservableCollection<ChangeRow> Changes { get; } = [];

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
        ShowWork();
        Replace(Limits, limits.Take(_settings.GlanceLimits));
        Replace(NotchRings, limits.Take(_settings.MaxRings));
        Replace(Machines, desk.Machines.Select(Machine));
        Replace(SignIns, (desk.Ledger?.SignIns ?? []).GroupBy(item => item.Machine).Select(group => new SignInGroup(group.Key,
            group.Select(item => new SignInRow(item.Provider, item.State, item.Detail, item.Health == MachineHealth.Warn, item.Health == MachineHealth.Bad)).ToArray())));
        Replace(Changes, (desk.Ledger?.Changes ?? []).Select(item => new ChangeRow(item.Text, item.Machine + " · " + Wording.Ago(item.AtUtc, desk.AtUtc),
            item.Health == MachineHealth.Warn, item.Health == MachineHealth.Bad)));
        // The sources of both pages belong to the coding agents.
        var off = _settings.Off.Contains("coding-agents", StringComparer.OrdinalIgnoreCase);
        Usage.Apply(desk, _settings, off);
        GitHub.Apply(desk);
        Notify();
        foreach (var notice in _news.Take(desk, _settings)) News?.Invoke(notice);
    }

    private void ShowWork() {
        var projects = _desk.Working.Select(item => item.Project).OfType<string>().GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        // A project whose last agent finished would leave an empty list behind.
        if (projects.Length < 2 || projects.All(group => !Same(group.Key, _project))) _project = null;
        ProjectRow Row(string? name, int count) => (Projects.FirstOrDefault(row => row.Project == name) ?? new(name, Pick)).With(count, Same(name, _project));
        Replace(Projects, projects.Length == 0 ? [] : projects.Select(group => Row(group.Key, group.Count())).Prepend(Row(null, _desk.Working.Count)).ToArray());
        Replace(Work, _desk.Working.Where(item => _project is null || Same(item.Project, _project)).Select(item => (Work.FirstOrDefault(row => row.Item.Key == item.Key) ?? new(item))
            .With(item, item.SinceUtc is { } since ? Wording.Elapsed(since, _desk.AtUtc) : "")).ToArray());
    }

    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private void Pick(string? project) { _project = Same(project, _project) ? null : project; ShowWork(); Notify(); }

    private Dictionary<string, NeedRow> _rows = [];

    private NeedRow Need(NeedItem item, int index) {
        var row = _rows.TryGetValue(item.Key, out var known) && known.Shows(item) ? known
            : new NeedRow(item, answer, openLink);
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
