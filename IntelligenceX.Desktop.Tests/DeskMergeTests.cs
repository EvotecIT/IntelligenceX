using IntelligenceX.Desktop.Model;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public class DeskMergeTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static DeskSnapshot Merge(params DeskPart?[] parts) => DeskMerge.Merge(parts, Now, TimeSpan.FromDays(7));

    [Fact]
    public void A_session_seen_by_two_sources_is_one_row_with_what_each_knows() {
        var desk = Merge(
            new() { Work = [new("codex:a", "Codex", false) { Project = "portal", Machine = "desk" }] },
            new() { Work = [new("CODEX:A", "Codex", true) { Title = "Fix search", Machine = "other name" }] });

        var row = Assert.Single(desk.Working);
        Assert.Equal(("Fix search", "portal", "desk"), (row.Title, row.Project, row.Machine));
        Assert.Equal(0, desk.Idle);
    }

    [Fact]
    public void The_tightest_limit_leads_and_a_missing_reading_goes_last() {
        var desk = Merge(new DeskPart { Limits = [new("a", "A", null), new("b", "B", 10), new("c", "C", 80)] });
        Assert.Equal(["C", "B", "A"], desk.Limits.Select(limit => limit.Name));
    }

    [Fact]
    public void Old_requests_are_folded_and_never_reported_as_all_clear() {
        var desk = Merge(new DeskPart {
            Needs = [new("x", NeedKind.Decision, "Old one", "repo") { SinceUtc = Now.AddDays(-20) }], NeedsNotListed = 52
        });
        Assert.Empty(desk.Fresh);
        Assert.Equal("Nothing new", Wording.Headline(desk));
        Assert.Contains("53 older decisions", Wording.Subline(desk, 90));
        Assert.Equal("53 more are waiting", Wording.OlderLine(desk));
        Assert.Equal("1 older request", Wording.OlderLine(desk with { NeedsNotListed = 0 }));
    }

    [Fact]
    public void Nothing_is_claimed_before_the_first_source_reports() {
        var desk = Merge(null, null);
        Assert.False(desk.Ready);
        Assert.NotEqual("All clear", Wording.Headline(desk));
        Assert.Equal("All clear", Wording.Headline(Merge(DeskPart.Empty, null)));
    }

    [Fact]
    public void Unread_limits_show_a_dash_and_thresholds_follow_the_settings() {
        var view = new DeskViewModel(new() { WarnPercent = 20, BadPercent = 50 }, (_, _) => Task.FromResult(false), _ => { });
        view.Apply(Merge(new DeskPart { Limits = [new("a", "A", null), new("b", "B", 30), new("c", "C", 50)] }));
        Assert.Equal(["50%", "30%", "–"], view.Limits.Select(limit => limit.Value));
        Assert.Equal([(false, true), (true, false), (false, false)], view.Limits.Select(limit => (limit.IsWarn, limit.IsBad)));
    }

    [Fact]
    public void An_update_replaces_only_the_rows_that_changed() {
        var rows = new System.Collections.ObjectModel.ObservableCollection<string> { "a", "b", "c" };
        var changes = 0;
        rows.CollectionChanged += (_, _) => changes++;
        DeskViewModel.Replace(rows, ["a", "x"]);
        Assert.Equal(["a", "x"], rows);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task An_answer_goes_to_the_source_that_asked_and_one_failing_source_does_not_stop_the_rest() {
        await using var hub = new DeskHub([new Broken(), new SampleSource("typical", Now)], TimeSpan.FromDays(3650));
        var seen = new System.Collections.Concurrent.ConcurrentQueue<DeskSnapshot>();
        var changed = new SemaphoreSlim(0);
        hub.Changed += snapshot => { seen.Enqueue(snapshot); changed.Release(); };
        hub.Start();
        async Task<DeskSnapshot> Until(Func<DeskSnapshot, bool> wanted) {
            while (true) {
                Assert.True(await changed.WaitAsync(TimeSpan.FromSeconds(20)));
                if (seen.TryDequeue(out var snapshot) && wanted(snapshot)) return snapshot;
            }
        }
        var before = await Until(snapshot => snapshot.Fresh.Count == 4 && snapshot.Problems.Count == 1);
        Assert.True(await hub.AnswerAsync(before.Fresh.Single(need => need.Key == "1"), "3, then fail"));
        await Until(snapshot => snapshot.Fresh.Count == 3 && snapshot.Fresh.All(need => need.Key != "1"));
    }

    [Fact]
    public void A_machine_keeps_the_worst_that_any_source_says_about_it() {
        var desk = Merge(new() { Machines = [new("builder", MachineHealth.Good) { IsThisPc = true }] }, new() { Machines = [new("BUILDER", MachineHealth.Bad) { Problem = "Codex signed out" }] });
        var machine = Assert.Single(desk.Machines);
        Assert.Equal((MachineHealth.Bad, "Codex signed out", true), (machine.Health, machine.Problem, machine.IsThisPc));
    }

    [Fact]
    public void A_request_keeps_its_row_while_only_its_age_moves() {
        var view = new DeskViewModel(new(), (_, _) => Task.FromResult(false), _ => { });
        DeskSnapshot At(int minutes, string title) => DeskMerge.Merge([new() { Needs = [new("x", NeedKind.Question, title, "repo") { SinceUtc = Now, Answers = ["Yes", "No"] }] }], Now.AddMinutes(minutes), TimeSpan.FromDays(7));
        view.Apply(At(5, "Merge?"));
        var row = view.Needs[0];
        view.Apply(At(6, "Merge?"));
        Assert.Same(row, view.Needs[0]);
        Assert.EndsWith("6 min ago", row.Meta);
        view.Apply(At(7, "Merge now?"));
        Assert.Equal("Merge now?", view.Needs[0].Item.Title);
    }

    [Fact]
    public async Task Snapshots_arrive_in_the_order_they_were_made() {
        var seen = new List<DateTimeOffset>();
        await using var hub = new DeskHub([new SampleSource("quiet", Now)], TimeSpan.FromDays(7));
        hub.Changed += snapshot => { Thread.Yield(); seen.Add(snapshot.AtUtc); };
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => { for (var index = 0; index < 50; index++) hub.Refresh(); })));
        Assert.Equal(400, seen.Count);
        Assert.Equal(seen.Order(), seen);
    }

    private sealed class Broken : IDeskSource {
        public Task RunAsync(Action<DeskPart> report, CancellationToken token) => throw new InvalidOperationException("broken");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
