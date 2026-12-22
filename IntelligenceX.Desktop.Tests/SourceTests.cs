using IntelligenceX.Desktop.Model;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Limits;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public class SourceTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static AgentSessionState Session(string id, AgentWorkState state) => new() { Provider = "claude", Id = id, State = state, Title = id, LastActivityAtUtc = Now };

    [Fact]
    public void Local_sessions_count_once_and_only_a_blocking_question_asks_for_the_person() {
        var part = LocalAgentsSource.Project(new AgentWorkSnapshot { Sessions = [
            Session("running", AgentWorkState.Running), Session("asking", AgentWorkState.WaitingOnPerson), Session("quiet", AgentWorkState.Idle),
            Session("stopped", AgentWorkState.Idle) with { LastTurnOutcome = AgentTurnOutcome.Interrupted },
            Session("helper", AgentWorkState.Running) with { ParentSessionId = "running" },
            Session("archived", AgentWorkState.Idle) with { IsArchived = true }
        ] }, "desk");

        Assert.Equal(["claude:running"], part.Work.Where(item => item.Working).Select(item => item.Key));
        Assert.Equal(4, part.Work.Count);
        var need = Assert.Single(part.Needs);
        Assert.Equal("asking", need.Title);
        Assert.Empty(need.Answers);
    }

    [Fact]
    public void A_ledger_adds_machines_and_decisions_and_joins_local_sessions_by_their_native_id() {
        var id = Guid.NewGuid();
        LedgerWorkRow Row(string verdict, string reason, Guid session) => new("Fix search", null, new(session.ToString("N"), "session", "desk", "claude", verdict, reason,
            Now, "source-event", Now, 1, [], false, null, [], [], [], null, [], session));
        var work = new LedgerWorkView(Now, 1, [new("desk", "healthy", Now, null, []), new("builder", "reporter-silent", Now.AddDays(-2), null, [])], [],
            [Row("working", "active", id), Row("stuck", "wait-review", Guid.NewGuid()), Row("stuck", "unknown", Guid.NewGuid())], [], false) { OpenCount = 10 };
        var card = new OwnerCard("topic:one", "1", "Keep the export?", "contoso/reports", "question", "waiting", "It has two users.", "https://example.com/1", Now, null, null, 0, 0) { Answers = ["Yes"] };
        var dashboard = new OwnerDashboard(Now, Now, [], true, [card], [], [], new() { ["waitingOnOwner"] = 57 });
        var budget = new BudgetStatus([], 0) { Accounts = [new("codex", "test", Now) { Machine = "builder", UsedPercent = 51, WindowMinutes = 10080 },
            new("claude", "test", Now) { Machine = "desk", UsedPercent = 20, ShortUsedPercent = 80, ShortResetsAtUtc = Now.AddHours(1) }] };

        var part = LedgerSource.Project(work, dashboard, budget, "desk");

        Assert.Equal("claude:" + id, part.Work.Single(item => item.Working).Key);
        Assert.Equal((7, 56), (part.IdleNotListed, part.NeedsNotListed));
        // The stuck session without a reason stays out; the connection can't send answers, so none are offered.
        Assert.Equal(["Fix search", "Keep the export?"], part.Needs.Select(need => need.Title));
        Assert.All(part.Needs, need => Assert.Empty(need.Answers));
        Assert.Equal([("Codex · builder", 51d), ("Claude", 80d)], part.Limits.Select(limit => (limit.Name, limit.UsedPercent!.Value)));
        Assert.Equal([(true, MachineHealth.Good), (false, MachineHealth.Warn)], part.Machines.Select(machine => (machine.IsThisPc, machine.Health)));
    }

    [Fact]
    public void Each_account_shows_its_tightest_window_and_an_unreadable_one_stays_visible() {
        ProviderLimitAccountSnapshot Account(string id, params ProviderLimitWindow[] windows) => new(id, null, id, windows, null, null, Now);
        var limits = ProviderLimitsSource.Project(new("claude", "Claude", "test", null, null, [], null, null, Now, [
            Account("team", new("5h", "5 h", 12, null), new("week", "Week", 64, Now.AddDays(1), windowDuration: TimeSpan.FromDays(7))), Account("home")])).ToArray();
        Assert.Equal([("Claude · team", 64d), ("Claude · home", null)], limits.Select(limit => (limit.Name, limit.UsedPercent)));
    }

    [Fact]
    public void A_missed_check_keeps_the_last_reading_until_it_is_old_or_reset() {
        var readings = new Dictionary<string, (LimitItem, DateTimeOffset)>();
        var missing = new LimitItem("a", "A", null);
        LedgerSource.Steady(readings, new("a", "A", 51) { ResetsAtUtc = Now.AddMinutes(30) }, Now);
        Assert.Equal(51, LedgerSource.Steady(readings, missing, Now.AddMinutes(20)).UsedPercent);
        Assert.Null(LedgerSource.Steady(readings, missing, Now.AddMinutes(40)).UsedPercent);
        LedgerSource.Steady(readings, new("a", "A", 5), Now);
        Assert.Null(LedgerSource.Steady(readings, missing, Now.AddHours(2)).UsedPercent);
    }

    [Theory]
    [InlineData("contoso/portal", "portal")]
    [InlineData("C:\\Work\\reports\\", "reports")]
    [InlineData("D:\\Scratch\\0123456789abcdef01234567", null)]
    [InlineData(null, null)]
    public void A_project_is_named_after_its_folder_unless_the_folder_is_generated(string? path, string? expected) => Assert.Equal(expected, Providers.Leaf(path));

    [Fact]
    public void Settings_survive_a_round_trip_and_a_broken_file_falls_back_to_defaults() {
        var path = Path.Combine(Path.GetTempPath(), "ix-desk-" + Guid.NewGuid().ToString("N"), "settings.json");
        try {
            new DeskSettings { Edge = NotchEdge.Left, MaxRings = 40 }.Save(path);
            Assert.Equal((NotchEdge.Left, 8), (DeskSettings.Load(path).Edge, DeskSettings.Load(path).MaxRings));
            File.WriteAllText(path, "{ nope");
            Assert.True(DeskSettings.Load(path).ShowNotch);
        } finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }
}
