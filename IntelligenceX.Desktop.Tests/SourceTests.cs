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
    public async Task Partial_ledger_failure_preserves_work_and_refreshes_decisions_until_recovery() {
        await using var source = new LedgerSource(new LedgerReadClient(new LedgerClientSettings {
            Endpoint = "http://127.0.0.1:7348", ReadToken = new string('a', 32)
        }), "desk");
        var work = new LedgerWorkView(Now, 1, [new("desk", "healthy", Now, null, [])], [], [], [], false);
        var owner = new OwnerDashboard(Now, Now, [], false, [], [], [], new() { ["waitingOnOwner"] = 1 });
        var budget = Task.FromResult(new BudgetStatus([], 0));
        Assert.Null((await source.ReadPartsAsync(Task.FromResult(work), Task.FromResult(owner), budget, default)).Problem);
        var changed = owner with { Metrics = new() { ["waitingOnOwner"] = 2 } };
        var degraded = await source.ReadPartsAsync(Task.FromException<LedgerWorkView>(new IOException()),
            Task.FromResult(changed), budget, default);
        Assert.Single(degraded.Machines);
        Assert.Equal(2, degraded.NeedsNotListed);
        Assert.Contains("work and machines", degraded.Problem);
        var recovered = await source.ReadPartsAsync(Task.FromResult(work with { Machines = [] }),
            Task.FromResult(changed), budget, default);
        Assert.Empty(recovered.Machines);
        Assert.Null(recovered.Problem);
    }

    [Fact]
    public void A_ledger_adds_machines_and_decisions_and_joins_local_sessions_by_their_native_id() {
        var id = Guid.NewGuid();
        LedgerWorkRow Row(string verdict, string reason, Guid session) => new("Fix search", null, new(session.ToString("N"), "session", "desk", "claude", verdict, reason,
            Now, "source-event", Now, 1, [], false, null, [], [], [], null, [], session));
        var work = new LedgerWorkView(Now, 1, [new("desk", "healthy", Now, null, []), new("builder", "reporter-silent", Now.AddDays(-2), null, [])], [],
            [Row("working", "active", id), Row("stuck", "wait-review", Guid.NewGuid()), Row("stuck", "unknown", Guid.NewGuid()), Row("idle", "idle", Guid.NewGuid()) with { Open = true }, Row("idle", "idle", Guid.NewGuid()) with { Open = true }], [], false) { OpenCount = 10 };
        var card = new OwnerCard("topic:one", "1", "Keep the export?", "contoso/reports", "question", "waiting", "It has two users.", "https://example.com/1", Now, null, null, 0, 0) { Answers = ["Yes"] };
        var dashboard = new OwnerDashboard(Now, Now, [], true,
            [card, card with { Id = "topic:two", Merged = true }, card with { Id = "topic:three", Receipt = "answered" },
                card with { Id = "topic:four", Receipt = "snoozed" }], [], [], new() { ["waitingOnOwner"] = 57 });
        var budget = new BudgetStatus([], 0) { Accounts = [new("codex", "test", Now) { Machine = "builder", UsedPercent = 51, WindowMinutes = 10080 },
            new("claude", "test", Now) { Machine = "desk", UsedPercent = 20, ShortUsedPercent = 80, ShortResetsAtUtc = Now.AddHours(1) },
            new("copilot", "test", Now) { Machine = "desk", UsedPercent = 90, ResetsAtUtc = Now.AddMinutes(-5), ShortUsedPercent = 50, ShortResetsAtUtc = Now.AddHours(1) }] };

        var part = LedgerSource.Project(work, dashboard, budget, "desk");

        Assert.Equal("claude:" + id, part.Work.Single(item => item.Working).Key);
        // The two open rows are part of the ten; the three that are current work are not.
        Assert.Equal((8, 56), (part.IdleNotListed, part.NeedsNotListed));
        // The stuck session without a reason stays out; the connection can't send answers, so none are offered.
        Assert.Equal(["Fix search", "Keep the export?"], part.Needs.Select(need => need.Title));
        Assert.All(part.Needs, need => Assert.Empty(need.Answers));
        Assert.Equal([("Codex · builder", 51d), ("Claude", 80d), ("GitHub Copilot", 50d)], part.Limits.Select(limit => (limit.Name, limit.UsedPercent!.Value)));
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
        var readings = new Readings();
        double? Take(LimitItem limit, DateTimeOffset now) => Assert.Single(readings.Take([limit], now)).UsedPercent;
        var missing = new LimitItem("a", "A", null);
        Take(new("a", "A", 51) { ResetsAtUtc = Now.AddMinutes(30) }, Now);
        Assert.Equal(51, Take(missing, Now.AddMinutes(20)));
        Assert.Null(Take(missing, Now.AddMinutes(40)));
        Take(new("a", "A", 5), Now);
        Assert.Equal(5, Take(missing, Now.AddMinutes(50)));
        // Keeping it at the last check doesn't start another hour.
        Assert.Null(Take(missing, Now.AddMinutes(70)));
    }

    [Fact]
    public void A_reading_that_is_repeated_grows_old_and_ends_with_its_window() {
        var said = new LimitItem("a", "A", 51) { ObservedAtUtc = Now, ResetsAtUtc = Now.AddHours(5) };
        Assert.Equal(51, Readings.Current(said, Now.AddHours(4)).UsedPercent);
        Assert.Null(Readings.Current(said, Now.AddHours(6)).UsedPercent);
        Assert.Null(Readings.Current(said with { ResetsAtUtc = null }, Now.AddDays(2)).UsedPercent);
    }

    [Fact]
    public void Another_window_takes_over_when_the_tightest_starts_again() {
        var part = new DeskPart { Limits = [new("a", "A", 90) { ResetsAtUtc = Now.AddMinutes(1), Others = [new("a", "A", 50) { ResetsAtUtc = Now.AddDays(1) }] }] };
        double? Shown(DateTimeOffset now) => Assert.Single(DeskMerge.Merge([part], now, TimeSpan.FromDays(1)).Limits).UsedPercent;
        Assert.Equal([90, 50, null], [Shown(Now), Shown(Now.AddMinutes(2)), Shown(Now.AddDays(2))]);
    }

    [Fact]
    public async Task Limits_run_out_while_a_source_can_not_be_reached() {
        var clock = new Clock();
        await using var source = new Failing(clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var seen = new List<(double?, double?, string?)>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.RunAsync(part => {
            seen.Add((part.Limits[0].UsedPercent, part.Limits[1].UsedPercent, part.Problem));
            clock.Now += TimeSpan.FromMinutes(25);
            if (seen.Count == 4) stop.Cancel();
        }, stop.Token));
        Assert.Equal([(90, 40, null), (90, 40, "Away"), (null, 40, "Away"), (null, null, "Away")], seen);
    }

    private sealed class Clock : TimeProvider {
        public DateTimeOffset Now = SourceTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Failing(Clock clock) : PolledSource(TimeSpan.FromMilliseconds(1), clock) {
        private bool _read;
        protected override Task<DeskPart> ReadAsync(CancellationToken token) {
            if (_read) throw new IOException("away");
            _read = true;
            return Task.FromResult(new DeskPart {
            Limits = [new("a", "A", 90) { ResetsAtUtc = SourceTests.Now.AddMinutes(40) }, new("b", "B", 40)] });
        }
        protected override string Explain(Exception error) => "Away";
    }

    [Fact]
    public async Task An_account_that_misses_a_check_keeps_its_reading_beside_one_that_does_not() {
        await using var source = new ProviderLimitsSource(null!, []);
        var readings = new Readings();
        ProviderLimitSnapshot Snapshot(params ProviderLimitWindow[] home) => new("claude", "Claude", "test", null, null, [], null, null, Now, [
            new("team", null, "team", [new("week", "Week", 64, null)], null, null, Now), new("home", null, "home", home, null, null, Now)]);
        readings.Take(source.Read([Snapshot(new ProviderLimitWindow("week", "Week", 30, null))]).Limits, Now);
        var missed = source.Read([Snapshot()]);
        Assert.Equal([64d, 30d], readings.Take(missed.Limits, Now.AddMinutes(10)).Select(limit => limit.UsedPercent));
        Assert.NotNull(missed.Problem);
    }

    [Fact]
    public async Task A_provider_that_stops_answering_keeps_its_limits_for_an_hour_and_is_named() {
        await using var source = new ProviderLimitsSource(null!, []);
        ProviderLimitSnapshot Snapshot(string id, params ProviderLimitWindow[] windows) => new(id, id, "test", null, null, windows, null, null, Now);
        ProviderLimitSnapshot[] read = [Snapshot("copilot", new ProviderLimitWindow("month", "Month", 40, null)), Snapshot("claude")], failed = [Snapshot("copilot"), Snapshot("claude")];

        var readings = new Readings();
        double? Shown(DeskPart part, int minutes) => Assert.Single(readings.Take(part.Limits, Now.AddMinutes(minutes))).UsedPercent;
        var first = source.Read(read);
        Assert.Equal((40d, (string?)null), (Shown(first, 0), first.Problem));
        var missed = source.Read(failed);
        Assert.Equal((40d, null), (Shown(missed, 10), Shown(missed, 120)));
        Assert.StartsWith("GitHub Copilot didn't", missed.Problem);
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
