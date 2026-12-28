using System.Diagnostics;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CheckoutCensusTests : IDisposable {
    private readonly string _directory = LedgerTestPaths.NewDirectory("checkout-census");
    private static readonly DateTimeOffset Now = new(2026, 1, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Repo = "synthetic/repository";

    [Fact]
    public async Task UnbornCheckoutKeepsStagedAndUntrackedFilesInTheCensus() {
        var root = Path.Combine(_directory, "repositories");
        var main = Path.Combine(root, "repository");
        Directory.CreateDirectory(main);
        await GitAsync(main, "init", "-b", "main");
        await GitAsync(main, "remote", "add", "origin", "https://github.com/Synthetic/Repository.git");
        await File.WriteAllTextAsync(Path.Combine(main, "staged.txt"), "staged");
        await File.WriteAllTextAsync(Path.Combine(main, "untracked.txt"), "untracked");
        await GitAsync(main, "add", "staged.txt");

        var row = Assert.Single((await CheckoutScanner.ScanAsync([root], Now, CancellationToken.None, gitTimeout: LedgerTestLimits.Hang)).Checkouts);

        Assert.Equal(("observed", 1, 1), (row.State, row.ChangedFiles, row.UntrackedFiles));
        Assert.Null(row.Commit);
        Assert.Null(row.UnpushedCommits);
    }

    [Fact]
    public async Task ScanFindsWorktreesUnpushedBranchesAndStashesButNotLineEndingNoise() {
        var root = Path.Combine(_directory, "repositories");
        var origin = Path.Combine(_directory, "origin.git");
        var main = Path.Combine(root, "repository");
        var worktree = Path.Combine(_directory, "worktrees", "feature");
        Directory.CreateDirectory(root);
        await GitAsync(_directory, "init", "--bare", "-b", "main", origin);
        await GitAsync(root, "clone", origin, main);
        await File.WriteAllTextAsync(Path.Combine(main, "line-endings.txt"), "one\ntwo\n");
        await CommitAsync(main, "Synthetic base");
        await GitAsync(main, "push", "origin", "main");
        // The scanner names the repository from its remote, so point origin at a GitHub address after pushing.
        await GitAsync(main, "remote", "set-url", "origin", "https://github.com/Synthetic/Repository.git");

        await GitAsync(main, "branch", "feature/pushed-elsewhere");
        await GitAsync(main, "worktree", "add", "-b", "feature/local", worktree);
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.cs"), "synthetic");
        await CommitAsync(worktree, "Synthetic local work");
        await File.WriteAllTextAsync(Path.Combine(worktree, "work.cs"), "synthetic change");
        await File.WriteAllTextAsync(Path.Combine(worktree, "new.cs"), "synthetic");
        // A new folder counts its files, not itself.
        Directory.CreateDirectory(Path.Combine(worktree, "added"));
        foreach (var name in new[] { "a.cs", "b.cs" }) await File.WriteAllTextAsync(Path.Combine(worktree, "added", name), "synthetic");

        await File.WriteAllTextAsync(Path.Combine(main, "stashed.txt"), "synthetic");
        await GitAsync(main, "stash", "push", "--include-untracked", "-m", "synthetic");
        // Same text with Windows line endings: status calls it modified, but it is not work anyone would lose.
        await File.WriteAllTextAsync(Path.Combine(main, "line-endings.txt"), "one\r\ntwo\r\n");

        var census = await CheckoutScanner.ScanAsync([root], Now, CancellationToken.None, gitTimeout: LedgerTestLimits.Hang);

        Assert.False(census.Truncated);
        Assert.Equal(2, census.Checkouts.Length);
        var primary = census.Checkouts[0];
        Assert.True(primary.Primary);
        Assert.Equal((Repo, "observed", "main", 0, 0, 1), (primary.Repo, primary.State, primary.Branch, primary.ChangedFiles, primary.Ahead, primary.Stashes));
        Assert.Equal(["feature/local"], primary.UnpushedBranches!);
        var feature = census.Checkouts[1];
        Assert.False(feature.Primary);
        Assert.Equal(("observed", "feature/local", 1, 3), (feature.State, feature.Branch, feature.ChangedFiles, feature.UntrackedFiles));
        Assert.Null(feature.UnpushedBranches);
        Assert.Null(feature.Upstream);
    }

    [Theory]
    [InlineData("https://github.com/Synthetic/Repository.git", "synthetic/repository")]
    [InlineData("git@github.com:Synthetic/Repository.git", "synthetic/repository")]
    [InlineData("ssh://git@github.com/Synthetic/Repository", "synthetic/repository")]
    [InlineData("https://example.test/group/Repository.git", "example.test/group/repository")]
    [InlineData("git@example.test:team-a/shared/Repository.git", "example.test/team-a/shared/repository")]
    [InlineData("C:\\synthetic\\origin.git", null)]
    [InlineData("/synthetic/origin.git", null)]
    public void RemoteNamesTheRepositoryAndLocalPathsAreSkipped(string url, string? expected) =>
        Assert.Equal(expected, CheckoutScanner.RepoFromRemote(url));

    [Fact]
    public async Task RepoActivityListsEveryScannedMachineAndIgnoresAnOlderScan() {
        using var store = new LedgerStore(Path.Combine(_directory, "ledger.sqlite"), new(new()));
        await store.InitializeAsync();
        var work = new CheckoutObservation(Repo, "C:\\repos\\repository", "observed", true, "main", ChangedFiles: 0,
            UnpushedBranches: ["feature/local"], Stashes: 1);
        await store.UpdateReporterHealthAsync(Health("workstation", Now, new(Now, ["C:\\repos"], [work, work with {
            Path = "D:\\worktrees\\feature", Primary = false, Branch = "feature/local", ChangedFiles = 2, UnpushedBranches = null, Stashes = null }])), now: Now);
        await store.UpdateReporterHealthAsync(Health("mac", Now, new(Now, ["/repos"],
            [new("synthetic/other", "/repos/other", "observed", true, "main")])), now: Now);
        // A scan taken before the stored one arrives late and must not bring back what the newer scan replaced.
        await store.UpdateReporterHealthAsync(Health("workstation", Now.AddMinutes(1), new(Now.AddMinutes(-15), ["C:\\repos"], [])), now: Now);

        var activity = await store.RepositoryActivityAsync(Repo, Now.AddMinutes(1));

        Assert.Equal(["mac", "workstation"], activity.CheckoutScans!.Select(scan => scan.Machine));
        Assert.Equal(2, activity.Checkouts!.Length);
        Assert.All(activity.Checkouts, row => Assert.Equal("workstation", row.Machine));
        Assert.Contains("Checkouts: mac 0, workstation 2.", activity.Summary);
        Assert.Contains("workstation repository (unpushed feature/local, 1 stash)", activity.Summary);
        Assert.Contains("workstation feature (2 changed)", activity.Summary);
        // The compact answer leaves out zero counts.
        Assert.Null(activity.Checkouts[0].Checkout.ChangedFiles);
    }

    [Fact]
    public async Task IncompleteScansAndOtherReportersNeverEraseCheckouts() {
        using var store = new LedgerStore(Path.Combine(_directory, "ledger.sqlite"), new(new()));
        await store.InitializeAsync();
        var row = new CheckoutObservation(Repo, "/repos/repository", "observed", true, "main", UnpushedBranches: [], Stashes: 0, ChangedFiles: 0);
        var other = row with { Repo = "synthetic/other", Path = "/repos/other" };
        await store.UpdateReporterHealthAsync(Health("mac", Now, new(Now, ["/repos"], [row, other])), now: Now);
        // A second reporter on the same machine scanning another folder adds to the first one's rows.
        await store.UpdateReporterHealthAsync(new ReporterHealth("mac", "reporter-second", "synthetic", Now, []) {
            Checkouts = new(Now, ["/elsewhere"], [row with { Path = "/elsewhere/repository", Primary = false, State = "partial" }]) }, now: Now);
        // A later scan that could not read everything reports only another clone of the same repository; the unread one must stay.
        await store.UpdateReporterHealthAsync(Health("mac", Now.AddMinutes(15), new(Now.AddMinutes(15), ["/repos"],
            [row with { Path = "/repos/clone" }], Truncated: true)), now: Now);

        var activity = await store.RepositoryActivityAsync(Repo, Now.AddMinutes(15), details: true);

        var checkouts = Assert.IsType<RepositoryCheckout[]>(activity.Checkouts);
        Assert.Equal(["/repos/clone", "/repos/repository", "/elsewhere/repository"], checkouts.Select(c => c.Checkout.Path));
        Assert.Equal(Now, checkouts[1].ObservedAtUtc);
        var scan = Assert.Single(activity.CheckoutScans!);
        Assert.True(scan.Truncated);
        Assert.Contains("Not fully read: mac repository (partial).", activity.Summary);
        Assert.DoesNotContain("Nothing unpushed", activity.Summary);
        Assert.Contains("Scan old or incomplete on mac.", activity.Summary);
    }

    [Fact]
    public async Task CompactAnswerDropsCleanCheckoutsFirstAndSaysHowMany() {
        using var store = new LedgerStore(Path.Combine(_directory, "ledger.sqlite"), new(new()));
        await store.InitializeAsync();
        var main = new CheckoutObservation(Repo, "/repos/repository", "observed", true, "main", UnpushedBranches: ["feature/kept"], Stashes: 0, ChangedFiles: 0);
        var clean = Enumerable.Range(0, 40).Select(i => main with {
            Path = "/worktrees/a-fairly-long-synthetic-worktree-folder-name-" + i, Primary = false, Branch = "feature/clean-" + i, UnpushedBranches = null, Stashes = null });
        await store.UpdateReporterHealthAsync(Health("mac", Now, new(Now, ["/repos"], [main, .. clean])), now: Now);

        var compact = await store.RepositoryActivityAsync(Repo, Now);

        Assert.True(compact.CheckoutsOmitted > 0);
        Assert.Equal(41, compact.Checkouts!.Length + compact.CheckoutsOmitted);
        Assert.Contains(compact.Checkouts, row => row.Checkout.UnpushedBranches is ["feature/kept"]);
        Assert.InRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(compact, LedgerReadJson.Default.RepositoryActivity).Length, 1, 3000);
    }

    [Fact]
    public void ServiceRejectsScansOutsideTheReporterBounds() {
        var valid = new CheckoutCensus(Now, ["C:\\repos"], [new(Repo, "C:\\repos\\repository", "observed", true)]);
        Assert.True(LedgerStore.ValidCheckoutCensus(valid, Now));
        Assert.True(LedgerStore.ValidCheckoutCensus(null, Now));
        Assert.False(LedgerStore.ValidCheckoutCensus(valid with { ObservedAtUtc = Now.AddMinutes(5) }, Now));
        Assert.False(LedgerStore.ValidCheckoutCensus(valid with { Checkouts = [valid.Checkouts[0] with { State = "unknown" }] }, Now));
        Assert.False(LedgerStore.ValidCheckoutCensus(valid with { Checkouts = [valid.Checkouts[0] with { Branch = "bad\nbranch" }] }, Now));
        Assert.False(LedgerStore.ValidCheckoutCensus(valid with { Checkouts = [valid.Checkouts[0] with { Ahead = -1 }] }, Now));
        Assert.False(LedgerStore.ValidCheckoutCensus(valid with {
            Checkouts = Enumerable.Repeat(valid.Checkouts[0], CheckoutScanner.MaximumCheckouts + 1).ToArray() }, Now));
    }

    private static ReporterHealth Health(string machine, DateTimeOffset at, CheckoutCensus census) =>
        new(machine, "reporter-" + machine, "synthetic", at, []) { Checkouts = census };

    private static async Task CommitAsync(string directory, string message) {
        await GitAsync(directory, "add", "--all");
        await GitAsync(directory, "-c", "user.name=Synthetic", "-c", "user.email=synthetic@example.test",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", message);
    }

    private static async Task GitAsync(string directory, params string[] arguments) {
        using var process = new Process { StartInfo = new("git") { WorkingDirectory = directory,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        process.StartInfo.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        process.StartInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await output;
        Assert.True(process.ExitCode == 0, string.Join(' ', arguments) + ": " + await error);
    }

    public void Dispose() {
        if (!Directory.Exists(_directory)) return;
        foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_directory, true);
    }
}
