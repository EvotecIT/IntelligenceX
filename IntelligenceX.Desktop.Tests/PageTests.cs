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
    // Midday here, so an hour more or less stays on the same day in every time zone.
    private static readonly DateTimeOffset Now = new DateTimeOffset(new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Local)).ToUniversalTime();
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
        // The day whose log is gone keeps what was read before.
        Assert.Equal([("Claude", 7L), ("Claude", 200L), ("Codex", 30L)], after.Slices.Select(slice => (slice.Provider, slice.Tokens)).Order());
        Assert.Contains("Codex", after.Problem);
    }

    [Fact]
    public void A_day_is_the_local_one_reported_costs_stay_and_a_partial_read_takes_nothing_away() {
        var midnight = new DateTimeOffset(new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Local)).ToUniversalTime();
        UsageEventRecord Raw(string id, double minutes, long tokens) => new(id, "copilot", "test", "root", midnight.AddMinutes(minutes)) { Model = "x", TotalTokens = tokens, CostUsd = 1.25m };
        UsageTelemetrySnapshot Read(bool partial, params UsageEventRecord[] raw) => new([], Now, 1, 1, [], health: new(false, partial, 1, 1, [], 1, 1, 0, 0, null, 0), rawEvents: raw);
        var whole = UsageSource.Combine(new([]), Read(false, Raw("1", -10, 100), Raw("2", 10, 40)), Now);
        Assert.Equal([(21, 100L, 1.25m, 0m), (22, 40L, 1.25m, 0m)], whole.Slices.Select(slice => (slice.Day.Day, slice.Tokens, slice.Cost, slice.Estimated)));

        var part = UsageSource.Combine(whole, Read(true, Raw("2", 10, 5), Raw("3", 60 * 24, 7)), Now.AddDays(1));
        Assert.Equal([100, 40, 7], part.Slices.Select(slice => slice.Tokens));
        Assert.Equal(whole.ReadAtUtc, part.ReadAtUtc);
        Assert.Contains("newest logs", part.Problem);
        var cheap = UsageSource.Combine(whole, Read(true, new UsageEventRecord("4", "copilot", "test", "root", midnight.AddMinutes(10)) { Model = "x", TotalTokens = 90, CostUsd = 0.5m }), Now);
        Assert.Equal((90L, 1.25m), (cheap.Slices[1].Tokens, cheap.Slices[1].Cost));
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

        File.WriteAllText(file, "{ cut off");
        Assert.Empty((await Run(() => Scan([])))[0].Slices);
        Assert.Equal("{ cut off", File.ReadAllText(file + ".unreadable"));

        // One that can't even be set aside is never written over.
        File.WriteAllText(file, "{ cut off");
        File.Delete(file + ".unreadable");
        Directory.CreateDirectory(Path.Combine(file + ".unreadable", "in the way"));
        await Run(() => Scan([]));
        Assert.Equal("{ cut off", File.ReadAllText(file));

        // Once it can be read again, it joins what was read meanwhile.
        var today = DateOnly.FromDateTime(DateTime.Now);
        var recovered = await Run(() => {
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new UsageHistory([new(today, "Codex", "b", 9, 0, 0, 0)])));
            return Scan([new("1", "claude", "test", "root", DateTimeOffset.UtcNow) { Model = "a", TotalTokens = 5 }]);
        });
        Assert.Equal([("Claude", 5L), ("Codex", 9L)], recovered[1].Slices.Select(slice => (slice.Provider, slice.Tokens)).Order());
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
    public void Weekly_limits_for_one_model_keep_their_own_names() {
        var claude = new ProviderLimitSnapshot("claude", "Claude", "test", null, null, [new("session", "Session", 10, Now.AddHours(1), windowDuration: TimeSpan.FromHours(5)),
            new("weekly", "Weekly", 20, Now.AddDays(1), windowDuration: TimeSpan.FromDays(7)), new("opus", "Opus weekly", 30, Now.AddDays(1), windowDuration: TimeSpan.FromDays(7))], null, null, Now);
        var limit = Assert.Single(ProviderLimitsSource.Project(claude));
        Assert.StartsWith("Opus weekly", Wording.LimitLine(limit, Now));
        Assert.Equal(["5 h", "Opus weekly", "Weekly"], Assert.Single(Usage(new() { Limits = [limit] }).Accounts).Windows.Select(window => window.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Two_accounts_on_one_plan_stay_apart_and_what_a_ledger_remembers_joins_the_account_it_is_about() {
        ProviderLimitAccountSnapshot Account(string id, string mail, double used, double days, int resets) => new(id, mail, "Pro", [new("week", "Week", used, Now.AddDays(days))], null, null, Now) {
            ResetCredits = ChatGptResetCredits.FromJson(JsonLite.Parse("{\"rate_limit_reset_credits\":{\"available_count\":" + resets + "}}")!.AsObject()!)
        };
        ProviderLimitSnapshot codex = new("codex", "Codex", "test", null, null, [], null, null, Now, [Account("one", "alex@example.com", 40, 1, 2), Account("two", "sam@example.com", 60, 2, 1)]);
        DeskPart asked = new() { Limits = ProviderLimitsSource.Project(codex).ToArray(), Resets = ProviderLimitsSource.Resets([codex], Now).ToArray() };
        DeskPart Ledger(double days, double used = 38) => new() { Limits = [new("ledger:codex:", "Codex", used) { Remembered = "codex", ResetsAtUtc = Now.AddDays(days) }], Resets = [new("ledger:codex:", "Codex", 3)] };

        var same = DeskMerge.Merge([asked, Ledger(1)], Now, TimeSpan.FromDays(7));
        Assert.Equal(["Codex · sam", "Codex · alex"], same.Limits.Select(limit => limit.Name));
        Assert.Equal([("Codex · alex", 2L), ("Codex · sam", 1L)], same.Resets.Select(reset => (reset.Account, reset.Count)));
        // Another account on this PC, for all anyone knows: it isn't hidden.
        var other = DeskMerge.Merge([asked, Ledger(3)], Now, TimeSpan.FromDays(7));
        Assert.Equal((3, 3), (other.Limits.Count, other.Resets.Count));
        // Never hidden behind a smaller number, in any of its windows.
        var ledger = Ledger(1);
        ledger = ledger with { Limits = [ledger.Limits[0] with { Others = [new("ledger:codex:", "Codex", 95) { ResetsAtUtc = Now.AddHours(3) }] }] };
        Assert.Equal(3, DeskMerge.Merge([asked, ledger], Now, TimeSpan.FromDays(7)).Limits.Count);
        Assert.Equal(95, DeskMerge.Merge([asked, Ledger(1, 95)], Now, TimeSpan.FromDays(7)).Limits[0].UsedPercent);
    }

    [Fact]
    public void Saved_resets_leave_one_by_one_when_they_expire() {
        var credits = ChatGptResetCredits.FromJson(JsonLite.Parse("""{"rate_limit_reset_credits":{"available_count":2}}""")!.AsObject()!);
        ProviderLimitAccountSnapshot account = new("one", null, "Pro", [new("week", "Week", 95, Now.AddDays(1))], null, null, Now) { ResetCredits = credits };
        var read = ProviderLimitsSource.Resets([new("codex", "Codex", "test", null, null, [], null, null, Now, [account])], Now).ToArray();
        var saved = Assert.Single(read);
        Assert.Equal(("Codex", 2L), (saved.Account, saved.Count));
        Assert.Contains("nearly used up", saved.Note);
        DeskPart two = new() { Resets = [new("a", "Codex", 2) { Expires = [Now.AddDays(1), Now.AddDays(5)] }, new("b", "Claude", 0)] };
        IReadOnlyList<ResetItem> Left(double days) => DeskMerge.Merge([two], Now.AddDays(days), TimeSpan.FromDays(7)).Resets;
        Assert.Equal((2L, Now.AddDays(1)), (Assert.Single(Left(0)).Count, Left(0)[0].ExpiresAtUtc));
        Assert.Equal((1L, Now.AddDays(5)), (Assert.Single(Left(2)).Count, Left(2)[0].ExpiresAtUtc));
        Assert.Empty(Left(6));
    }

    private sealed class Reader(Func<GitHubReading> read, bool fromEnvironment = false) : IGitHubReader {
        public bool FromEnvironment => fromEnvironment;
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
    public async Task Stopping_GitHub_says_so_when_the_choice_cannot_be_saved() {
        var file = Path.Combine(_folder, "github.json");
        // Windows doesn't delete a read-only file; elsewhere it goes and there is nothing to say.
        var source = new GitHubSource(file, _ => Task.FromResult<IGitHubReader?>(new Reader(() => new(new(), []))), new Actions());
        await Walk(source, desk => desk.Allow!(true),
            desk => { File.SetAttributes(file, FileAttributes.ReadOnly); desk.Allow!(false); },
            desk => { Assert.Equal(GitHubState.Off, desk.State); Assert.Equal(File.Exists(file), desk.Problem is not null); });
        if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
    }

    private sealed class Endless(Action started) : IGitHubReader {
        public async Task<GitHubReading> ReadAsync(CancellationToken token) { started(); await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException(); }
        public void Dispose() { }
    }

    [Fact]
    public async Task Stopping_GitHub_ends_a_read_that_is_under_way() {
        var file = Path.Combine(_folder, "github.json");
        GitHubDesk? shown = null;
        var source = new GitHubSource(file, _ => Task.FromResult<IGitHubReader?>(new Endless(() => shown!.Allow!(false))), new Actions());
        await Walk(source, desk => { shown = desk; desk.Allow!(true); }, desk => Assert.Equal(GitHubState.Off, desk.State));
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
    public async Task GitHub_is_not_read_when_someone_stops_it_during_the_sign_in_and_a_refused_token_is_named() {
        var file = Path.Combine(_folder, "github.json");
        File.WriteAllText(file, "{}");
        GitHubDesk? shown = null;
        var (stop, reads) = (false, 0);
        GitHubReading Refuse() { reads++; throw new InvalidOperationException("GitHub GraphQL request failed (401): no"); }
        var source = new GitHubSource(file, _ => { if (stop) shown!.Allow!(false); return Task.FromResult<IGitHubReader?>(new Reader(Refuse, true)); }, new Actions());
        await Walk(source,
            desk => {
                Assert.Equal((GitHubState.SignedOut, true, 1), (desk.State, desk.TokenRefused, reads));
                var page = new GitHubPage(_ => { });
                page.Apply(DeskMerge.Merge([new() { GitHub = desk }], Now, TimeSpan.FromDays(7)));
                Assert.False(page.CanSignIn);
                Assert.Contains("GITHUB_TOKEN", page.SignInNote);
                (shown, stop) = (desk, true);
                desk.Again!();
            },
            desk => Assert.Equal((GitHubState.Off, 1), (desk.State, reads)));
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
        // Someone mentioned the person there after the merge.
        Assert.Equal(["You were mentioned", "Merged"], GitHubSource.Events(new(new() { Merged = [merged] }, [new("1", "contoso/portal", "One", "PullRequest", "mention", true, Now, null, "https://example.com", Pull.Url)])).Select(item => item.What));
    }

    internal sealed class Actions : ILocalActions {
        public List<string> Done { get; } = [];
        public Task<bool> OpenSessionAsync(string provider, string id, string? folder, CancellationToken token) { Done.Add("open " + provider + " " + id); return Task.FromResult(true); }
        public bool OpenFolder(string folder) { Done.Add("folder " + folder); return true; }
        public bool SignIn(string provider) { Done.Add("sign in " + provider); return true; }
    }
}
