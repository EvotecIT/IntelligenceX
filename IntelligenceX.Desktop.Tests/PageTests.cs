using IntelligenceX.Desktop.Model;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;
using IntelligenceX.Json;
using IntelligenceX.OpenAI.Usage;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.GitHub;
using IntelligenceX.Telemetry.Limits;
using IntelligenceX.Telemetry.Usage;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public sealed class PageTests : IDisposable {
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Directory.CreateTempSubdirectory("ix-desktop-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static UsageEventRecord Event(string provider, string model, double hoursAgo, long tokens) =>
        new(Guid.NewGuid().ToString("N"), provider, "test", "root", Now.AddHours(-hoursAgo)) { Model = model, InputTokens = tokens, TotalTokens = tokens };

    private static UsageTelemetrySnapshot Scan(IReadOnlyList<UsageEventRecord> events, params string[] errors) => new(events, Now, 1, 1, errors);

    [Fact]
    public void Usage_adds_up_by_day_and_model_and_a_provider_that_failed_keeps_what_was_known() {
        var before = UsageSource.Combine(new([]), Scan([Event("claude", "a", 0, 100), Event("claude", "a", 1, 50), Event("claude", "a", 48, 7), Event("codex", "b", 0, 30), Event("claude", "old", 24 * 200, 9)]), Now);
        Assert.Equal([7, 150], before.Slices.Where(slice => slice.Provider == "Claude").Select(slice => slice.Tokens));
        Assert.DoesNotContain(before.Slices, slice => slice.Model == "old");
        Assert.Null(before.Problem);

        var after = UsageSource.Combine(before, Scan([Event("claude", "a", 0, 200)], "codex: scan failed - locked"), Now);
        Assert.Equal([("Claude", 200L), ("Codex", 30L)], after.Slices.Select(slice => (slice.Provider, slice.Tokens)).Order());
        Assert.Contains("Codex", after.Problem);
    }

    [Fact]
    public async Task Usage_shows_the_last_result_at_once_after_a_restart_and_through_a_failed_read() {
        var file = Path.Combine(_folder, "usage.json");
        async Task<List<UsageHistory>> Run(Func<UsageTelemetrySnapshot> scan) {
            var seen = new List<UsageHistory>();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var source = new UsageSource((_, _) => Task.FromResult(scan()), file);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.RunAsync(part => { seen.Add(part.Usage!); if (seen.Count == 2) stop.Cancel(); }, stop.Token));
            return seen;
        }
        var first = await Run(() => Scan([new("1", "claude", "test", "root", DateTimeOffset.UtcNow) { Model = "a", TotalTokens = 5 }]));
        Assert.Empty(first[0].Slices);
        Assert.NotNull(first[0].Reading);
        Assert.Equal(5, Assert.Single(first[1].Slices).Tokens);

        var second = await Run(() => throw new IOException("away"));
        Assert.Equal(5, Assert.Single(second[0].Slices).Tokens);
        Assert.Equal(5, Assert.Single(second[1].Slices).Tokens);
        Assert.Contains("last known", second[1].Problem);
    }

    private static UsagePage Usage(DeskPart part, bool off = false) {
        var page = new UsagePage();
        page.Apply(DeskMerge.Merge([part], Now, TimeSpan.FromDays(7)), new(), off);
        return page;
    }

    [Fact]
    public void The_usage_page_tells_reading_empty_failed_and_switched_off_apart() {
        static (bool, bool, bool) State(UsagePage page) => (page.IsLoading, page.IsEmpty, page.HasHistory);
        Assert.Equal((true, false, false), State(Usage(new())));
        Assert.Equal((true, false, false), State(Usage(new() { Usage = new([]) { Reading = "Reading" } })));
        Assert.Equal((false, true, false), State(Usage(new() { Usage = new([]) { ReadAtUtc = Now } })));
        Assert.Equal("Usage couldn't be read", Usage(new() { Usage = new([]) { Problem = "Away" } }).EmptyTitle);
        Assert.True(Usage(new(), off: true).IsOff);
    }

    [Fact]
    public void A_range_counts_only_its_own_days_and_says_what_has_no_price() {
        var today = DateOnly.FromDateTime(Now.ToLocalTime().DateTime);
        var page = Usage(new() { Usage = new([new(today.AddDays(-20), "Codex", "b", 1_000, 5, 5, 0), new(today, "Claude", "a", 2_000, 3, 3, 0), new(today, "LM Studio", "c", 500, 0, 0, 500)]) });
        Assert.Equal(("$8.00", "4K", "$3.00"), (page.Cost, page.Tokens, page.Today));
        Assert.Contains("500 tokens", page.CostNote);
        page.Ranges[0].Pick.Execute(null);
        Assert.Equal("$3.00", page.Cost);
        Assert.Equal(7, page.Chart.Count);
        Assert.Equal(["a", "c"], page.Models.Select(model => model.Name));
        Assert.Equal("no price", page.Models[1].Cost);
    }

    [Fact]
    public void Every_window_shows_its_reset_and_only_a_settled_pace() {
        LimitItem Limit(double used, double hoursLeft) => new("a", "A", used) { Window = TimeSpan.FromHours(10), ResetsAtUtc = Now.AddHours(hoursLeft) };
        WindowRow Row(double used, double hoursLeft) => Assert.Single(Assert.Single(Usage(new() { Limits = [Limit(used, hoursLeft)] }).Accounts).Windows);
        Assert.True(Row(80, 5).RunsOut);
        Assert.False(Row(40, 5).RunsOut);
        Assert.Null(Row(5, 9.8).Pace);
        Assert.Equal("used up", Row(100, 5).Pace);
        var two = Usage(new() { Limits = [Limit(80, 5) with { Others = [new("a", "A", 20) { Window = TimeSpan.FromDays(7), ResetsAtUtc = Now.AddDays(2) }] }] });
        Assert.Equal(["10 h", "week"], two.Accounts[0].Windows.Select(window => window.Name));
        var unread = Assert.Single(Usage(new() { Limits = [new("a", "A", null)] }).Accounts);
        Assert.Empty(unread.Windows);
        Assert.Equal("No recent reading.", unread.Note);
    }

    [Fact]
    public void Saved_resets_come_from_the_provider_before_the_ledger_and_leave_when_they_expire() {
        var credits = ChatGptResetCredits.FromJson(JsonLite.Parse("""{"rate_limit_reset_credits":{"available_count":2}}""")!.AsObject()!);
        ProviderLimitAccountSnapshot account = new("one", null, "Pro", [new("week", "Week", 95, Now.AddDays(1))], null, null, Now) { ResetCredits = credits };
        var read = ProviderLimitsSource.Resets([new("codex", "Codex", "test", null, null, [], null, null, Now, [account])], Now).ToArray();
        var saved = Assert.Single(read);
        Assert.Equal(("Codex", 2L), (saved.Account, saved.Count));
        Assert.Contains("nearly used up", saved.Note);
        var merged = DeskMerge.Merge([new() { Resets = read }, new() { Resets = [new("Codex", 1), new("Codex · builder", 1) { ExpiresAtUtc = Now.AddDays(1) }] }], Now, TimeSpan.FromDays(7));
        Assert.Equal([("Codex · builder", 1L), ("Codex", 2L)], merged.Resets.Select(reset => (reset.Account, reset.Count)));
        Assert.Empty(DeskMerge.Merge([new() { Resets = [new("Codex", 1) { ExpiresAtUtc = Now }] }], Now, TimeSpan.FromDays(7)).Resets);
    }

    private sealed class Reader(Func<GitHubReading> read) : IGitHubReader {
        public Task<GitHubReading> ReadAsync(CancellationToken token) => Task.FromResult(read());
        public void Dispose() { }
    }

    private static readonly GitHubInboxPullRequest Pull = new() { Url = "https://example.com/1", Title = "One", Repository = "contoso/portal", Number = 1, Checks = AgentCheckState.Success };

    /// <summary>Runs the source and hands each state it reports to the next step.</summary>
    private static async Task Walk(GitHubSource source, params Action<GitHubDesk>[] steps) {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var at = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.RunAsync(part => { steps[at++](part.GitHub!); if (at == steps.Length) stop.Cancel(); }, stop.Token));
        Assert.Equal(steps.Length, at);
    }

    [Fact]
    public async Task GitHub_is_asked_nothing_until_someone_allows_it_and_nothing_after_they_stop() {
        var file = Path.Combine(_folder, "github.json");
        var asked = 0;
        GitHubSource Source() => new(file, _ => { asked++; return Task.FromResult<IGitHubReader?>(new Reader(() => new(new() { Login = "alex", Open = [Pull] }, null))); }, new Actions());
        await Walk(Source(),
            desk => { Assert.Equal((GitHubState.Off, 0), (desk.State, asked)); desk.Allow!(true); },
            desk => { Assert.Equal((GitHubState.Ready, "alex"), (desk.State, desk.Inbox.Login)); Assert.NotNull(desk.EventsProblem); });
        // The choice outlives a restart.
        await Walk(Source(), desk => { Assert.Equal(GitHubState.Ready, desk.State); desk.Allow!(false); }, desk => Assert.Equal(GitHubState.Off, desk.State));
        asked = 0;
        await Walk(Source(), desk => Assert.Equal((GitHubState.Off, 0), (desk.State, asked)));
    }

    [Fact]
    public async Task GitHub_keeps_the_last_list_through_a_failure_and_asks_for_a_sign_in_when_it_is_refused() {
        var file = Path.Combine(_folder, "github.json");
        File.WriteAllText(file, "{}");
        string? error = null;
        var source = new GitHubSource(file, _ => Task.FromResult<IGitHubReader?>(new Reader(() => error is null ? new(new() { Open = [Pull] }, []) : throw new InvalidOperationException(error))), new Actions());
        await Walk(source,
            desk => { Assert.Null(desk.Problem); error = "away"; desk.Again!(); },
            desk => { Assert.Equal((GitHubState.Ready, 1), (desk.State, desk.Inbox.Open.Count)); Assert.NotNull(desk.Problem); error = "GitHub GraphQL request failed (401): no"; desk.Again!(); },
            desk => { Assert.Equal(GitHubState.SignedOut, desk.State); Assert.Empty(desk.Inbox.Open); });
    }

    [Fact]
    public void Pull_requests_wait_for_the_person_only_when_the_next_step_is_theirs() {
        Assert.Null(GitHubDesk.WaitsFor(Pull));
        Assert.Null(GitHubDesk.WaitsFor(Pull with { IsDraft = true, Checks = AgentCheckState.Failure }));
        Assert.Null(GitHubDesk.WaitsFor(Pull with { Review = GitHubReviewState.Approved, Checks = AgentCheckState.Pending }));
        Assert.Contains("ready to merge", GitHubDesk.WaitsFor(Pull with { Review = GitHubReviewState.Approved }));
        Assert.Contains("Conflicts", GitHubDesk.WaitsFor(Pull with { Review = GitHubReviewState.Approved, HasConflicts = true }));
        Assert.Equal("Checks failed", GitHubDesk.WaitsFor(Pull with { Checks = AgentCheckState.Failure }));
        Assert.Contains("review", GitHubDesk.WaitsFor(Pull with { ReviewRequested = true, Checks = AgentCheckState.Failure }));
    }

    [Fact]
    public void A_click_shows_on_the_GitHub_page_before_the_answer_and_a_merge_is_told_once() {
        var allowed = false;
        var page = new GitHubPage(_ => { });
        void Show(GitHubDesk desk) => page.Apply(DeskMerge.Merge([new() { GitHub = desk }], Now, TimeSpan.FromDays(7)));
        Show(new(GitHubState.Off) { Allow = on => allowed = on });
        Assert.True(page.IsOff);
        page.Connect.Execute(null);
        Assert.True(allowed && page.IsLoading && !page.IsOff);
        var merged = Pull with { MergedAtUtc = Now.AddHours(-1) };
        GitHubNotificationThread note = new("1", "contoso/portal", "One", "PullRequest", "state_change", true, Now, null, "https://example.com", Pull.Url);
        Show(new(GitHubState.Ready) { Inbox = new() { Open = [Pull] }, Events = GitHubSource.Events(new(new() { Merged = [merged] }, [note])) });
        Assert.True(page.IsReady && !page.IsLoading);
        Assert.StartsWith("Merged", Assert.Single(page.Events).Meta);
        Assert.Empty(page.Waiting);
        Assert.Single(page.Others);
    }

    internal sealed class Actions : ILocalActions {
        public List<string> Done { get; } = [];
        public Task<bool> OpenSessionAsync(string provider, string id, string? folder, CancellationToken token) { Done.Add("open " + provider + " " + id); return Task.FromResult(true); }
        public bool OpenFolder(string folder) { Done.Add("folder " + folder); return true; }
        public bool SignIn(string provider) { Done.Add("sign in " + provider); return true; }
    }
}
