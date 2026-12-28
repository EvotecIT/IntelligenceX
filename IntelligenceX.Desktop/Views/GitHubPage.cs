using System.Collections.ObjectModel;
using System.Windows.Input;
using DesktopForgeX.Charts;
using IntelligenceX.Desktop.Chat;
using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Desktop.Views;

/// <summary>One open pull request. The command is left out of comparing, so an unchanged row stays in place.</summary>
internal sealed record PullRow(string Url, string Title, string Meta, string? Waits, bool WaitsIsGood, string Checks, bool ChecksGood, bool ChecksBad, bool ChecksWarn, string? Review, bool ReviewGood, bool ReviewBad, string Age) {
    public required RowLink Open { get; init; }
    public string Label => Title + ", " + Meta + ", " + (Waits ?? Checks);
}

internal sealed record EventRow(string Title, string Meta, string Age) {
    public required RowLink Open { get; init; }
}

/// <summary>Opens a page. Two of them for the same page are equal.</summary>
internal sealed class RowLink(string? url, Action<string> open) : ICommand, IEquatable<RowLink> {
    private readonly string? _url = url;
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => _url is not null;
    public void Execute(object? parameter) { if (_url is not null) open(_url); }
    public bool Equals(RowLink? other) => other is not null && _url == other._url;
    public override bool Equals(object? other) => Equals(other as RowLink);
    public override int GetHashCode() => _url?.GetHashCode() ?? 0;
}

/// <summary>The GitHub page: what waits for the person first, then their other pull requests and what happened lately.</summary>
internal sealed class GitHubPage : Bindable {
    private readonly Action<string> _openLink;
    private GitHubDesk? _desk;
    private DateTimeOffset _now;
    // A click shows at once; the source reports a moment later.
    private bool _asked;
    private string? _signInNote;

    public GitHubPage(Action<string> openLink) {
        _openLink = openLink;
        Connect = new Command(() => Ask(desk => desk.Allow?.Invoke(true)));
        Again = new Command(() => Ask(desk => desk.Again?.Invoke()));
        Disconnect = new Command(() => _desk?.Allow?.Invoke(false));
        SignIn = new Command(() => {
            _signInNote = _desk?.SignIn?.Invoke() == true ? "Finish signing in in the terminal, then try again." : "The terminal didn't open. Run gh auth login in one, then try again.";
            Notify();
        });
    }

    public ICommand Connect { get; }
    public ICommand Again { get; }
    public ICommand Disconnect { get; }
    public ICommand SignIn { get; }

    public ObservableCollection<PullRow> Waiting { get; } = [];
    public ObservableCollection<PullRow> Others { get; } = [];
    public ObservableCollection<EventRow> Events { get; } = [];
    public IReadOnlyList<HeatCell> Days { get; private set; } = [];

    private GitHubState State => _desk?.State ?? GitHubState.Reading;
    public bool IsOff => State == GitHubState.Off && !_asked;
    public bool IsSignedOut => State == GitHubState.SignedOut && !_asked;
    public bool IsReady => State == GitHubState.Ready;
    public bool HasFailed => State == GitHubState.Reading && !_asked && _desk?.Problem is not null;
    public bool IsLoading => !IsReady && !IsOff && !IsSignedOut && !HasFailed;
    public string? Problem => _desk?.Problem is { } problem ? problem + (IsReady && _desk.ReadAtUtc is { } at ? " This is from " + Wording.Ago(at, _now) + "." : "") : null;
    public bool HasProblem => (IsReady || IsOff) && Problem is not null;
    public bool CanSignIn => _desk?.TokenRefused != true;
    public string SignInNote => _desk?.TokenRefused == true ? "GitHub doesn't accept the token set in GITHUB_TOKEN, GH_TOKEN or INTELLIGENCEX_GITHUB_TOKEN. Renew or remove it, then restart IntelligenceX."
        : _signInNote ?? "There is no working GitHub sign-in on this PC. IntelligenceX uses the one of the GitHub CLI.";
    public string Headline => !IsReady ? "GitHub" : Waiting.Count switch {
        0 => "Nothing waits for you", 1 => "One pull request waits for you", var count => count + " pull requests wait for you"
    };
    public string Subline => State switch {
        GitHubState.Ready => (_desk!.Inbox.Login is { Length: > 0 } login ? login + " · " : "") + Wording.Count(_desk.Inbox.Open.Count + _desk.Inbox.OpenNotListed, "open pull request") +
            (_asked ? " · reading again…" : _desk.ReadAtUtc is { } at ? " · read " + Wording.Ago(at, _now) : ""),
        _ => "Your pull requests, the reviews asked of you and what happened lately."
    };
    public bool HasWaiting => Waiting.Count > 0;
    public bool HasOthers => Others.Count > 0;
    public bool HasNoPulls => IsReady && Waiting.Count + Others.Count == 0 && NotListed is null;
    public string? NotListed => _desk?.Inbox.OpenNotListed is > 0 and var more ? more == 1 ? "One more pull request isn't listed." : more + " more pull requests aren't listed." : null;
    public bool HasEvents => Events.Count > 0;
    public bool HasNoEvents => Events.Count == 0;
    public string? EventsProblem => _desk?.EventsProblem;
    public bool HasDays => Days.Count > 0;
    public string DaysTitle { get; private set; } = "";

    public void Apply(DeskSnapshot desk) {
        _now = desk.AtUtc;
        var next = desk.GitHub;
        if (!ReferenceEquals(next, _desk)) {
            _asked = false;
            _signInNote = next?.State == GitHubState.SignedOut ? _signInNote : null;
            if (next?.Inbox.Contributions != _desk?.Inbox.Contributions) Calendar(next?.Inbox.Contributions);
            _desk = next;
        }
        var pulls = next?.Inbox.Open ?? [];
        DeskViewModel.Replace(Waiting, pulls.Where(pull => GitHubDesk.WaitsFor(pull) is not null).Select(Row));
        DeskViewModel.Replace(Others, pulls.Where(pull => GitHubDesk.WaitsFor(pull) is null).Select(Row));
        DeskViewModel.Replace(Events, (next?.Events ?? []).Select(item => new EventRow(item.Title, item.What + " · " + item.Repository, Wording.Ago(item.AtUtc, _now)) { Open = new(item.Url, _openLink) }));
        Notify();
    }

    private void Ask(Action<GitHubDesk> what) {
        if (_desk is null || _asked) return;
        _asked = true;
        what(_desk);
        Notify();
    }

    private PullRow Row(GitHubInboxPullRequest pull) {
        var total = pull.ChecksPassed + pull.ChecksFailed + pull.ChecksRunning;
        var (checks, good, bad, warn) = pull.Checks switch {
            AgentCheckState.Failure => (pull.ChecksFailed > 0 ? pull.ChecksFailed + " of " + total + " checks failed" : "checks failed", false, true, false),
            AgentCheckState.Pending => (pull.ChecksRunning > 0 ? pull.ChecksRunning + " of " + total + " checks running" : "checks running", false, false, true),
            AgentCheckState.Success => (total > 0 ? Wording.Count(total, "check") + " passed" : "checks passed", true, false, false),
            _ => ("no checks", false, false, false)
        };
        var review = pull.IsDraft ? "draft" : pull.Review switch {
            GitHubReviewState.Approved => "approved", GitHubReviewState.ChangesRequested => "changes asked", GitHubReviewState.Required => "review needed", _ => null
        };
        return new(pull.Url, pull.Title, pull.Repository + " #" + pull.Number + (pull is { ReviewRequested: true, Author: { } author } ? " · by " + author : ""),
            GitHubDesk.WaitsFor(pull), pull is { ReviewRequested: false, Review: GitHubReviewState.Approved, HasConflicts: false } && pull.Checks != AgentCheckState.Failure,
            checks, good, bad, warn, review, review == "approved", review == "changes asked", pull.UpdatedAtUtc is { } at ? Wording.Ago(at, _now) : "") { Open = new(pull.Url, _openLink) };
    }

    private void Calendar(IReadOnlyDictionary<DateTime, int>? days) {
        Days = (days ?? new Dictionary<DateTime, int>()).OrderBy(day => day.Key).Select(day => new HeatCell(DateOnly.FromDateTime(day.Key), day.Value, Wording.Count(day.Value, "contribution"))).ToArray();
        DaysTitle = ((int)Days.Sum(day => day.Value)).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " contributions in the last year";
    }
}
