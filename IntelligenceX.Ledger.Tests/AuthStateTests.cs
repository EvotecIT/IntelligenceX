using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class AuthStateTests : IDisposable {
    private readonly string _directory = LedgerTestPaths.NewDirectory("auth-state");
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static ReporterHealth Health(DateTimeOffset at, params AuthFact[] facts) =>
        new("workstation", "workstation-watcher", "v1", at, []) { Auth = facts };

    private static AuthFact GitHub(DateTimeOffset at, string scopes, string state = "signed-in") =>
        new("github", state, at) { Facts = new() { ["account"] = "someone", ["scopes"] = scopes, ["token-source"] = "keyring" } };

    private static LedgerEvent SignIn(bool required, string reason, DateTimeOffset at, long sequence) => new() {
        EventId = Guid.NewGuid(), Epoch = new Guid("00000000-0000-0000-0000-000000000002"), Sequence = sequence, MachineId = "workstation",
        ReporterId = "workstation-watcher", ItemId = "workstation:sign-in:codex", ItemKind = "sign-in", Provider = "codex", Source = "watcher",
        ObservedAtUtc = at, SignIn = new("codex", required, reason, "codex login", at, at)
    };

    // The reason for the history: a sudden sign-out or lost scope has to be traceable to when and what changed,
    // without the first reading after a deploy flooding it.
    [Fact]
    public async Task ChangesAreRecordedAgainstThePreviousReadingWithTheAgentsSignInFoldedIn() {
        using var store = new LedgerStore(Path.Combine(_directory, "ledger.sqlite"), new(new()));
        await store.InitializeAsync();
        var codex = new AuthFact("codex", "unknown", Now) { Facts = new() { ["version"] = "0.70.0" } };
        await store.IngestAsync([SignIn(false, "signed-in", Now, 1)], Now);
        await store.UpdateReporterHealthAsync(Health(Now, GitHub(Now, "repo, workflow"), codex), now: Now);
        var expected = new Dictionary<string, string[]> { ["workstation"] = ["workstation-watcher"], ["mac"] = ["mac-watcher"] };
        var first = await store.AuthStateAsync(Now, expected, TimeSpan.FromMinutes(10), null, 50);
        Assert.Empty(first.Changes);
        Assert.Equal("signed-in", first.Machines.Single(m => m.Machine == "workstation").Providers.Single(p => p.Provider == "codex").State);
        Assert.Contains("no-auth-facts:mac", first.Coverage);

        var later = Now.AddMinutes(5);
        await store.IngestAsync([SignIn(true, "signed-out", later, 2)], later);
        await store.UpdateReporterHealthAsync(Health(later, GitHub(later, "repo"),
            codex with { CheckedAtUtc = later, Facts = new() { ["version"] = "0.70.0", ["versions"] = "0.64.0, 0.70.0" } }), now: later);
        var view = await store.AuthStateAsync(later, expected, TimeSpan.FromMinutes(10), "workstation", 50);
        var changes = view.Changes.Select(c => (c.Provider, c.Field, c.Before, c.After)).ToArray();
        Assert.Contains(("github", "scopes", "repo, workflow", "repo"), changes);
        Assert.Contains(("codex", "state", "signed-in", "signed-out"), changes);
        Assert.Contains(("codex", "agent-sign-in", "ready", "signed-out"), changes);
        Assert.Contains(("codex", "versions", null, "0.64.0, 0.70.0"), changes);
        Assert.Equal(4, changes.Length);
        var machine = Assert.Single(view.Machines);
        Assert.Equal(("healthy", "v1"), (machine.Reporter, machine.SourceVersion));
        Assert.True(Assert.Single(machine.SignIn).Required);

        // A delayed report with an older reading neither restores the old scopes nor records a reversal.
        await store.UpdateReporterHealthAsync(Health(later.AddMinutes(1), GitHub(Now, "repo, workflow")), now: later.AddMinutes(1));
        Assert.Equal(4, (await store.AuthStateAsync(later, expected, TimeSpan.FromMinutes(10), null, 50)).Changes.Length);

        // Expired changes stay out of a read even before the retention pass removes them.
        Assert.Empty((await store.AuthStateAsync(later + LedgerStore.AuthChangeRetention + TimeSpan.FromMinutes(1), expected, TimeSpan.FromMinutes(10), null, 50)).Changes);

        // An unchanged reading adds nothing.
        await store.UpdateReporterHealthAsync(Health(later.AddMinutes(1), GitHub(later.AddMinutes(1), "repo"),
            codex with { CheckedAtUtc = later, Facts = new() { ["version"] = "0.70.0", ["versions"] = "0.64.0, 0.70.0" } }), now: later.AddMinutes(1));
        Assert.Equal(4, (await store.AuthStateAsync(later, expected, TimeSpan.FromMinutes(10), null, 50)).Changes.Length);
    }

    // A sign-out and a sign-in that both happen between two reporter readings still leave their trace.
    [Fact]
    public async Task AgentSignInChangesAreRecordedWhenTheyArrive() {
        using var store = new LedgerStore(Path.Combine(_directory, "arrive.sqlite"), new(new()));
        await store.InitializeAsync();
        var codex = new AuthFact("codex", "unknown", Now);
        await store.IngestAsync([SignIn(false, "signed-in", Now, 1)], Now);
        await store.UpdateReporterHealthAsync(Health(Now, codex), now: Now);
        await store.IngestAsync([SignIn(true, "signed-out", Now.AddMinutes(2), 2)], Now.AddMinutes(2));
        await store.IngestAsync([SignIn(false, "signed-in", Now.AddMinutes(4), 3)], Now.AddMinutes(4));
        var expected = new Dictionary<string, string[]> { ["workstation"] = ["workstation-watcher"] };
        var view = await store.AuthStateAsync(Now.AddMinutes(5), expected, TimeSpan.FromMinutes(10), null, 50);
        Assert.Equal([("agent-sign-in", "signed-out", "ready", Now.AddMinutes(4)), ("state", "signed-out", "signed-in", Now.AddMinutes(4)),
                ("agent-sign-in", "ready", "signed-out", Now.AddMinutes(2)), ("state", "signed-in", "signed-out", Now.AddMinutes(2))],
            view.Changes.Select(c => (c.Field, c.Before, c.After, c.AtUtc)).ToArray());
        Assert.Equal("signed-in", Assert.Single(Assert.Single(view.Machines).Providers).State);
        // The next reporter reading adds nothing new.
        await store.UpdateReporterHealthAsync(Health(Now.AddMinutes(6), codex with { CheckedAtUtc = Now.AddMinutes(6) }), now: Now.AddMinutes(6));
        Assert.Equal(4, (await store.AuthStateAsync(Now.AddMinutes(6), expected, TimeSpan.FromMinutes(10), null, 50)).Changes.Length);
    }

    // Agent events that arrive after a newer reporter reading fold into that reading, not into each other: a sign-out
    // from the agent doesn't hold back the agent's own later sign-in.
    [Fact]
    public async Task DelayedAgentEventsFoldIntoTheReportersOwnReading() {
        using var store = new LedgerStore(Path.Combine(_directory, "delayed.sqlite"), new(new()));
        await store.InitializeAsync();
        var expected = new Dictionary<string, string[]> { ["workstation"] = ["workstation-watcher"] };
        await store.UpdateReporterHealthAsync(Health(Now.AddMinutes(5), new AuthFact("codex", "unknown", Now.AddMinutes(5))), now: Now.AddMinutes(5));
        await store.IngestAsync([SignIn(true, "signed-out", Now.AddMinutes(3), 1)], Now.AddMinutes(6));
        await store.IngestAsync([SignIn(false, "signed-in", Now.AddMinutes(4), 2)], Now.AddMinutes(7));
        var view = await store.AuthStateAsync(Now.AddMinutes(7), expected, TimeSpan.FromMinutes(10), null, 50);
        Assert.Equal("signed-in", Assert.Single(Assert.Single(view.Machines).Providers).State);
        Assert.Contains(view.Changes, c => (c.Field, c.Before, c.After) == ("state", "signed-out", "signed-in"));

        // A sign-out the reporter itself saw still outweighs an older agent sign-in.
        await store.UpdateReporterHealthAsync(Health(Now.AddMinutes(8), new AuthFact("codex", "signed-out", Now.AddMinutes(8))), now: Now.AddMinutes(8));
        Assert.Equal("signed-out", Assert.Single(Assert.Single((await store.AuthStateAsync(Now.AddMinutes(8), expected, TimeSpan.FromMinutes(10), null, 50)).Machines).Providers).State);
    }

    // A sign-in fact stored under another provider's item id never reaches either provider's state.
    [Fact]
    public async Task ASignInFactUnderTheWrongItemIsIgnored() {
        using var store = new LedgerStore(Path.Combine(_directory, "mismatch.sqlite"), new(new()));
        await store.InitializeAsync();
        var claude = SignIn(true, "signed-out", Now, 1) with { Provider = "claude", SignIn = new("claude", true, "signed-out", "claude auth login", Now, Now) };
        await store.IngestAsync([claude], Now);
        await store.UpdateReporterHealthAsync(Health(Now.AddMinutes(1), new AuthFact("claude", "unknown", Now.AddMinutes(1)), new AuthFact("codex", "unknown", Now.AddMinutes(1))), now: Now.AddMinutes(1));
        var view = await store.AuthStateAsync(Now.AddMinutes(1), new() { ["workstation"] = ["workstation-watcher"] }, TimeSpan.FromMinutes(10), null, 50);
        Assert.All(Assert.Single(view.Machines).Providers, provider => Assert.Equal("unknown", provider.State));
        Assert.Empty(view.Machines[0].SignIn);
    }

    [Theory]
    [InlineData("usage-limit", "signed-in")]
    [InlineData("expired", "signed-out")]
    [InlineData("unknown", "unknown")]
    public void AgentReasonsMapToAState(string reason, string state) {
        var merged = LedgerStore.Merge(new("claude", "unknown", Now), new("claude", true, reason, "claude auth login", Now, Now));
        Assert.Equal((state, reason), (merged.State, merged.Facts!["agent-sign-in"]));
        // Credentials the reporter sees gone outweigh an older "ready" from the agent.
        Assert.Equal("signed-out", LedgerStore.Merge(new("codex", "signed-out", Now), new("codex", false, "signed-in", "codex login", Now.AddHours(-2), Now.AddHours(-2))).State);
        // A sign-in the agent saw after that reading wins.
        Assert.Equal("signed-in", LedgerStore.Merge(new("codex", "signed-out", Now), new("codex", false, "signed-in", "codex login", Now.AddMinutes(5), Now.AddMinutes(5))).State);
        var inconclusive = LedgerStore.Merge(new("codex", "signed-in", Now), new("codex", false, "unknown", "codex login", Now, Now));
        Assert.Equal(("unknown", "unknown"), (inconclusive.State, inconclusive.Facts!["agent-sign-in"]));
        Assert.Equal("not-installed", LedgerStore.Merge(new("claude", "not-installed", Now), new("claude", false, "signed-in", "x", Now, Now)).State);
    }

    [Fact]
    public void GitHubStatusGivesAccountScopesAndTokenSourceWithoutAToken() {
        var facts = new Dictionary<string, string>();
        var state = AuthStateCollector.ParseGitHub("""
            {"hosts":{"github.com":[{"state":"success","active":true,"host":"github.com","login":"someone","tokenSource":"GH_TOKEN",
            "scopes":"workflow, repo, admin:org","gitProtocol":"https"},{"state":"success","active":false,"login":"bot"}]}}
            """, facts);
        Assert.Equal("signed-in", state);
        Assert.Equal(("someone", "GH_TOKEN", "admin:org, repo, workflow", "bot, someone"),
            (facts["account"], facts["token-source"], facts["scopes"], facts["accounts"]));

        // A token GitHub rejected is a sign-out.
        Assert.Equal("signed-out", AuthStateCollector.ParseGitHub("""{"hosts":{"github.com":[{"state":"error","active":true,"login":"someone","tokenSource":"keyring"}]}}""", facts = []));
        Assert.Equal("error", facts["check"]);
        // No readable token (a locked keychain for a background process) says nothing about the sign-in.
        Assert.Equal("unknown", AuthStateCollector.ParseGitHub("""{"hosts":{"github.com":[{"state":"error","active":true,"login":"someone","tokenSource":"default"}]}}""", facts = []));
        Assert.Equal("token-unreadable", facts["check"]);
        Assert.Equal("signed-out", AuthStateCollector.ParseGitHub("""{"hosts":{}}""", []));
        Assert.Equal("unknown", AuthStateCollector.ParseGitHub("""{"hosts":{"github.com":[{"state":"timeout","active":true}]}}""", []));
        Assert.Equal("unknown", AuthStateCollector.ParseGitHub("not json", []));
    }

    [Fact]
    public async Task CollectorListsEveryBinaryAndVersionAndRereadsOnlyWhenSomethingChanges() {
        var home = Path.Combine(_directory, "home");
        var bin = Path.Combine(_directory, "bin");
        var other = Path.Combine(_directory, "other");
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(other);
        string Tool(string folder, string name) {
            var path = Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);
            File.WriteAllText(path, folder);
            return path;
        }
        var gh = Tool(bin, "gh");
        var codexNew = Tool(bin, "codex");
        var codexOld = Tool(other, "codex");
        File.WriteAllText(Path.Combine(home, ".codex", "auth.json"), "credential-value");
        var runs = new List<string>();
        var clock = Now;
        var paths = new AuthPaths(home, (name, target) => name == "PATH" && target == EnvironmentVariableTarget.Process ? bin + Path.PathSeparator + other
            : name == "GH_TOKEN" && target == EnvironmentVariableTarget.Process ? "value-never-read-out" : null, installFolders: false);
        var collector = new AuthStateCollector(paths, (path, args, _) => {
            runs.Add(Path.GetFileName(Path.GetDirectoryName(path)) + "/" + string.Join(' ', args));
            return Task.FromResult<(int?, string)>(args[0] == "--version" ? (0, path == codexOld ? "codex-cli 0.64.0" : "codex-cli 0.70.1-alpha.2")
                : (0, """{"hosts":{"github.com":[{"state":"success","active":true,"login":"someone","scopes":"repo"}]}}"""));
        }, () => clock);

        var facts = await collector.CollectAsync(CancellationToken.None);
        var codex = facts.Single(f => f.Provider == "codex");
        Assert.Equal(("unknown", "0.70.1-alpha.2", "0.64.0, 0.70.1-alpha.2", "file"),
            (codex.State, codex.Facts!["version"], codex.Facts["versions"], codex.Facts["credentials"]));
        Assert.Equal("not-installed", facts.Single(f => f.Provider == "claude").State);
        var github = facts.Single(f => f.Provider == "github");
        Assert.Equal(("signed-in", "GH_TOKEN (process)"), (github.State, github.Facts!["env-override"]));
        Assert.DoesNotContain(facts.SelectMany(f => f.Facts!.Values), value => value.Contains("credential-value") || value.Contains("value-never-read-out"));
        Assert.True(AuthStateValidation.Valid(facts, Now));

        var count = runs.Count;
        clock = Now.AddMinutes(1);
        await collector.CollectAsync(CancellationToken.None);
        Assert.Equal(count, runs.Count);

        // Signing out of Codex removes auth.json; the next minute's check notices and reads again at once.
        File.Delete(Path.Combine(home, ".codex", "auth.json"));
        clock = Now.AddMinutes(2);
        facts = await collector.CollectAsync(CancellationToken.None);
        Assert.Equal("signed-out", facts.Single(f => f.Provider == "codex").State);
        Assert.Equal(count + 1, runs.Count); // gh status again; versions come from the cache.
    }

    // A gh check that doesn't finish keeps the last answer, so the history doesn't record every fact as removed and back.
    [Fact]
    public async Task AGitHubCheckThatDoesNotFinishKeepsTheLastAnswer() {
        var home = Path.Combine(_directory, "home-timeout");
        var bin = Path.Combine(_directory, "bin-timeout");
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "gh.exe" : "gh"), "gh");
        var finishes = false;
        var clock = Now;
        var paths = new AuthPaths(home, (name, target) => name == "PATH" && target == EnvironmentVariableTarget.Process ? bin : null, installFolders: false);
        var collector = new AuthStateCollector(paths, (_, args, _) => Task.FromResult<(int?, string)>(
            args[0] == "--version" ? (0, "gh version 2.99.0") : finishes
                ? (0, """{"hosts":{"github.com":[{"state":"success","active":true,"login":"someone","scopes":"repo","tokenSource":"keyring"}]}}""")
                : (null, "")), () => clock);

        var first = (await collector.CollectAsync(CancellationToken.None)).Single(f => f.Provider == "github");
        Assert.Equal(("unknown", "not-run"), (first.State, first.Facts!["check"]));

        finishes = true;
        clock = Now.AddMinutes(16);
        var answered = (await collector.CollectAsync(CancellationToken.None)).Single(f => f.Provider == "github");
        Assert.Equal(("signed-in", "keyring"), (answered.State, answered.Facts!["token-source"]));
        Assert.False(answered.Facts.ContainsKey("check"));

        finishes = false;
        clock = Now.AddMinutes(32);
        var kept = (await collector.CollectAsync(CancellationToken.None)).Single(f => f.Provider == "github");
        Assert.Equal(("signed-in", "someone", "repo", "keyring", "not-run", Now.AddMinutes(32)),
            (kept.State, kept.Facts!["account"], kept.Facts["scopes"], kept.Facts["token-source"], kept.Facts["check"], kept.CheckedAtUtc));
    }

    // An unknown answer that still named the account (gh couldn't read its token) keeps those facts through a timeout too.
    [Fact]
    public async Task AGitHubTimeoutAfterAnUnreadableTokenKeepsItsFacts() {
        var home = Path.Combine(_directory, "home-unreadable");
        var bin = Path.Combine(_directory, "bin-unreadable");
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "gh.exe" : "gh"), "gh");
        var finishes = true;
        var clock = Now;
        var paths = new AuthPaths(home, (name, target) => name == "PATH" && target == EnvironmentVariableTarget.Process ? bin : null, installFolders: false);
        var collector = new AuthStateCollector(paths, (_, args, _) => Task.FromResult<(int?, string)>(
            args[0] == "--version" ? (0, "gh version 2.99.0") : finishes
                ? (0, """{"hosts":{"github.com":[{"state":"error","active":true,"login":"someone","tokenSource":"default"}]}}""")
                : (null, "")), () => clock);

        var unreadable = (await collector.CollectAsync(CancellationToken.None)).Single(f => f.Provider == "github");
        Assert.Equal(("unknown", "token-unreadable", "someone"), (unreadable.State, unreadable.Facts!["check"], unreadable.Facts["account"]));

        finishes = false;
        clock = Now.AddMinutes(16);
        var kept = (await collector.CollectAsync(CancellationToken.None)).Single(f => f.Provider == "github");
        Assert.Equal(("unknown", "someone", "default", "not-run"), (kept.State, kept.Facts!["account"], kept.Facts["token-source"], kept.Facts["check"]));
    }

    [Fact]
    public void ValidationKeepsFactsSmallAndNamed() {
        var fact = new AuthFact("github", "signed-in", Now) { Facts = new() { ["scopes"] = "repo" } };
        Assert.True(AuthStateValidation.Valid([fact], Now));
        Assert.False(AuthStateValidation.Valid([fact, fact], Now));
        Assert.False(AuthStateValidation.Valid([fact with { State = "fine" }], Now));
        Assert.False(AuthStateValidation.Valid([fact with { Facts = new() { ["Not A Key"] = "x" } }], Now));
        Assert.False(AuthStateValidation.Valid([fact with { Facts = new() { ["scopes"] = new string('x', AuthStateValidation.MaximumValue + 1) } }], Now));
        Assert.False(AuthStateValidation.Valid([fact with { CheckedAtUtc = Now.AddHours(1) }], Now));
    }

    [Fact]
    public void CredentialStoreIsReadOnlyFromTheTopLevel() {
        var config = Path.Combine(_directory, "config.toml");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(config, "model = \"x\"\ncli_auth_credentials_store = \"keyring\" # here\n[profiles.a]\ncli_auth_credentials_store = \"file\"\n");
        Assert.Equal("keyring", AuthStateCollector.CredentialStore(config));
        File.WriteAllText(config, "cli_auth_credentials_store = 'keyring'\n");
        Assert.Equal("keyring", AuthStateCollector.CredentialStore(config));
        File.WriteAllText(config, "cli_auth_credentials_store = 'keyring\"\n");
        Assert.Null(AuthStateCollector.CredentialStore(config));
        File.WriteAllText(config, "[profiles.a]\ncli_auth_credentials_store = \"file\"\n");
        Assert.Null(AuthStateCollector.CredentialStore(config));
        Assert.Equal(12, AuthStateCollector.Fingerprint(config)!.Length);
    }

    public void Dispose() {
        try { Directory.Delete(_directory, recursive: true); } catch (DirectoryNotFoundException) { }
    }
}
