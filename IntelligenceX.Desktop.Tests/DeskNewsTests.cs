using IntelligenceX.Desktop.Model;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;
using IntelligenceX.Telemetry.Agents;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public class DeskNewsTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private readonly DeskNews _news = new();

    private static DeskSnapshot At(double minutes, params DeskPart[] parts) => DeskMerge.Merge(parts, Now.AddMinutes(minutes), TimeSpan.FromDays(7));
    private string[] Take(DeskSnapshot desk) => _news.Take(desk, new()).Select(notice => notice.Title).ToArray();
    private static NeedItem Need(string key, double minutes) => new(key, NeedKind.Question, "Ask " + key, "Claude") { SinceUtc = Now.AddMinutes(minutes) };
    private static DeskPart Needs(params NeedItem[] needs) => new() { Needs = needs };
    private static DeskPart Used(double? used, double resetMinutes = 60, string key = "codex") => new() { Limits = [new(key, "Codex", used) { ResetsAtUtc = Now.AddMinutes(resetMinutes) }] };

    [Fact]
    public void A_request_is_told_once_when_it_comes_up_and_again_only_when_it_is_asked_again() {
        Assert.Empty(Take(DeskSnapshot.Starting));
        Assert.Empty(Take(At(0, Needs(Need("old", -30)))));
        // A second source starts later and brings what was waiting all along.
        Assert.Empty(Take(At(1, Needs(Need("old", -30), Need("other", -5)))));
        Assert.Equal(["Ask new"], Take(At(3, Needs(Need("old", -30), Need("new", 2)))));
        Assert.Empty(Take(At(4, Needs(Need("new", 2)))));
        Assert.Empty(Take(At(5, Needs())));
        Assert.Empty(Take(At(6, Needs(Need("new", 2)))));
        Assert.Empty(Take(At(7, Needs())));
        Assert.Equal(["Ask new"], Take(At(9, Needs(Need("new", 8)))));
        Assert.Equal(["2 new things need you"], Take(At(12, Needs(Need("a", 11), Need("b", 11)))));
    }

    [Fact]
    public void A_limit_is_told_when_it_is_nearly_used_up_and_when_it_starts_again() {
        Assert.Empty(Take(At(0, Used(80))));
        Assert.Equal(["Codex is nearly used up"], Take(At(1, Used(91))));
        Assert.Empty(Take(At(2, Used(null))));
        Assert.Empty(Take(At(3, Used(89))));
        Assert.Empty(Take(At(4, Used(95))));
        // Another window of the account is still rather full, but the one that ran out started again.
        Assert.Equal(["Codex can be used again"], Take(At(61, Used(85, 600))));
        Assert.Empty(Take(At(62, Used(85, 600))));
        Assert.Equal(["Codex has run out"], Take(At(63, Used(100, 600))));
        // Two sources on one account: the one that is behind doesn't make it go back and forth.
        Assert.Empty(Take(At(64, Used(100, 600), Used(3, 900, "ledger"))));
        Assert.Equal(["Codex can be used again"], Take(At(65, Used(5, 900), Used(3, 900, "ledger"))));
    }

    [Fact]
    public void A_limit_that_was_full_at_the_start_is_told_only_when_it_starts_again() {
        Assert.Empty(Take(At(0, Used(97))));
        Assert.Equal(["Codex can be used again"], Take(At(1, Used(2, 600))));
    }

    [Fact]
    public void Agents_can_be_shown_by_project_until_that_project_is_done() {
        static WorkItem Work(string key, string? project) => new(key, "Claude", true) { Title = key, Project = project };
        var desk = new DeskViewModel(new(), (_, _) => Task.FromResult(true), _ => { });
        void Show(params WorkItem[] work) => desk.Apply(At(0, new DeskPart { Work = work }));
        string[] Titles() => desk.Work.Select(row => row.Title).ToArray();

        Show(Work("a", "portal"), Work("b", null));
        Assert.False(desk.HasProjects);
        Show(Work("a", "portal"), Work("b", "Portal"), Work("c", "reports"), Work("d", null));
        Assert.True(desk.HasProjects);
        Assert.Equal([("All", 4), ("portal", 2), ("reports", 1)], desk.Projects.Select(row => (row.Name, row.Count)));
        var kept = desk.Work[2];
        desk.Projects[2].Pick.Execute(null);
        Assert.Equal(["c"], Titles());
        Assert.Same(kept, desk.Work[0]);
        Assert.Equal(4, desk.WorkingCount);
        Show(Work("a", "portal"), Work("c", "reports"), Work("e", "reports"));
        Assert.Equal(["c", "e"], Titles());
        desk.Projects[0].Pick.Execute(null);
        Assert.Equal(3, desk.Work.Count);
        desk.Projects.Single(row => row.Name == "reports").Pick.Execute(null);
        Show(Work("a", "portal"), Work("f", "gateway"));
        Assert.Equal(["a", "f"], Titles());
    }

    [Fact]
    public async Task A_working_agent_opens_its_session_or_folder_and_is_no_button_without_either() {
        var actions = new PageTests.Actions();
        var folder = Path.GetTempPath();
        var id = Guid.NewGuid().ToString();
        AgentSessionState Session(string provider, string id, string? folder) => new() { Provider = provider, Id = id, Title = provider, State = AgentWorkState.Running, WorkingDirectory = folder };
        var work = LocalAgentsSource.Project(new() { Sessions = [Session("claude", id, folder), Session("copilot", "x", folder), Session("copilot", "y", @"\\server\share"), Session("copilot", "z", null)] }, "desk", actions).Work;
        Assert.Equal([true, true, false, false], work.Select(item => item.Open is not null));
        await new WorkRow(work[0]).OpenAsync();
        await new WorkRow(work[1]).OpenAsync();
        Assert.Equal(["open claude " + id, "folder " + folder], actions.Done);

        var failing = new WorkRow(work[0] with { Open = () => Task.FromResult(false) });
        await failing.OpenAsync();
        Assert.Contains("didn't open", failing.Outcome);
    }
}
