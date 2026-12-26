using System.Text.Json;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class ProjectContextTests : IDisposable {
    private readonly string _root = LedgerTestPaths.NewDirectory("context");
    private readonly Clock _clock = new();
    private string CatalogPath => Path.Combine(_root, "catalog.json");

    public ProjectContextTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task SearchReturnsCitedRejectedExperimentAndIsolatesProjectSources() {
        var rejected = Source("rejected", "# Rejected experiment\r\nBuffered encoding reduced one case but increased other allocations.", "rejected");
        var other = Source("other", "# Other experiment\nBuffered encoding is a private result belonging to a different project.");
        Save(Project("first", rejected), Project("second", other));
        var service = new ProjectContextService(CatalogPath, _clock);

        var result = await service.SearchAsync("first", "buffered encoding");

        var hit = Assert.Single(result!.Hits);
        Assert.Equal("first", hit.ProjectId);
        Assert.Equal("rejected", hit.Outcome);
        Assert.Equal("Rejected experiment", hit.Section);
        Assert.Contains("increased other allocations", hit.Excerpt);
        Assert.Equal("https://example.test/source/rejected", hit.SourceRef);
        Assert.Equal(64, hit.Revision.Length);
        Assert.DoesNotContain("different project", hit.Excerpt);
        Assert.Null(await service.SearchAsync("unknown", "buffered"));
    }

    [Fact]
    public async Task KnowledgeUsesUniqueEnrollmentWithoutRemappingCoordinationAccess() {
        var guide = Project("widget-docs", Source("guide", "Check heartbeat freshness.")) with { Repository = "example/app.git" };
        Save(guide, Project("dispatch"));
        var context = new ProjectContextService(CatalogPath, _clock,
            new Dictionary<string, string> { ["Example/App"] = "dispatch" });
        Assert.Equal("widget-docs", (await context.ProjectAsync("EXAMPLE/APP", null))!.Id);
        Assert.Equal("widget-docs", Assert.Single((await context.SearchAsync("example/app", "heartbeat"))!.Hits).ProjectId);
        Assert.Equal("dispatch", (await context.RepositoryAliasesAsync(default)).Aliases["example/app"]);
        Save(guide, Project("dispatch") with { Repository = "Example/App" });
        _clock.Now += TimeSpan.FromMinutes(1);
        await Assert.ThrowsAsync<AmbiguousProjectException>(() => context.ProjectAsync("example/app", null));
        await Assert.ThrowsAsync<AmbiguousProjectException>(() => context.SearchAsync("example/app", "heartbeat"));
        Assert.Equal("widget-docs", (await context.ProjectAsync("widget-docs", null))!.Id);
        Assert.Equal("dispatch", (await context.RepositoryAliasesAsync(default)).Aliases["example/app"]);
    }

    [Theory]
    [InlineData("example/app")]
    [InlineData("Example/App.git")]
    public async Task PortableSnapshotResolvesQualifiedRepositoryAndRejectsTamperingOrAmbiguity(string repository) {
        var source = Source("guide", "# Operations\nCheck heartbeat freshness.");
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source.Path)));
        Directory.CreateDirectory(Path.Combine(_root, "knowledge"));
        var relative = $"knowledge/{digest}.md";
        var path = Path.Combine(_root, relative);
        File.Move(source.Path, path);
        var project = Project("legacy", source with { Path = relative, Sha256 = digest }) with { Repository = repository };
        Save(project);
        var context = new ProjectContextService(CatalogPath, _clock);
        var hit = Assert.Single((await context.SearchAsync("Example/App", "heartbeat"))!.Hits);
        Assert.Equal("legacy", hit.ProjectId);
        Assert.Equal(digest, hit.Revision);
        File.AppendAllText(path, "Unreviewed change");
        _clock.Now += TimeSpan.FromMinutes(1);
        var changed = await context.ProjectAsync("EXAMPLE/APP", "heartbeat");
        Assert.Empty(changed!.Knowledge);
        Assert.Contains("legacy:source-mismatch:guide", changed.Coverage);
        Save(project, Project("app"));
        _clock.Now += TimeSpan.FromMinutes(1);
        await Assert.ThrowsAsync<AmbiguousProjectException>(() => context.SearchAsync("example/app", "heartbeat"));
    }

    [Fact]
    public async Task ExcerptIncludesTheDecisionAfterALongMeasurementTable() {
        Save(Project("first", Source("one", "# Export experiment\n" +
            string.Concat(Enumerable.Repeat("| Plain export | timing | 25 ms |\n", 50)) +
            "The plain export target was 50 percent; the measured result falls short. Keep the current default.")));
        var result = await new ProjectContextService(CatalogPath, _clock).SearchAsync("first", "plain export target");
        var hit = Assert.Single(result!.Hits);
        Assert.Contains("falls short", hit.Excerpt);
        Assert.Contains("Keep the current default", hit.Excerpt);
        Assert.True(hit.Excerpt.Length <= 480);
    }

    [Fact]
    public async Task SourceChangesDeletionAndSupersessionRefreshAcrossClockCorrection() {
        var source = Source("current", "# Trial\nFirst algorithm retained the original result.");
        var superseded = Source("old", "# Trial\nFirst algorithm should be retried.") with { SupersededBy = "current" };
        Save(Project("first", source, superseded));
        var service = new ProjectContextService(CatalogPath, _clock);
        var first = Assert.Single((await service.SearchAsync("first", "algorithm"))!.Hits);
        File.WriteAllText(source.Path, "# Trial\nSecond algorithm has a corrected result.");
        _clock.Now += TimeSpan.FromSeconds(31);

        var corrected = Assert.Single((await service.SearchAsync("first", "algorithm"))!.Hits);

        Assert.NotEqual(first.Revision, corrected.Revision);
        Assert.Contains("corrected result", corrected.Excerpt);
        File.Delete(source.Path);
        _clock.Now -= TimeSpan.FromMinutes(1);
        var unavailable = await service.SearchAsync("first", "algorithm");
        Assert.Empty(unavailable!.Hits);
        Assert.Contains("first:source-unavailable:current", unavailable.Coverage);
    }

    [Fact]
    public async Task InvalidCatalogFailsClosedAndDoesNotRetainPreviouslyReadableSources() {
        Save(Project("first", Source("one", "# Evidence\nRetained experiment.")));
        var service = new ProjectContextService(CatalogPath, _clock);
        Assert.Single((await service.SearchAsync("first", "experiment"))!.Hits);
        File.WriteAllText(CatalogPath, "{\"schemaVersion\":99,\"projects\":null}");
        _clock.Now += TimeSpan.FromSeconds(31);

        var directory = await service.ProjectsAsync();
        Assert.Empty(directory.Projects);
        Assert.Contains("project-directory-unavailable", directory.Coverage);
        await Assert.ThrowsAsync<ProjectDirectoryUnavailableException>(() => service.SearchAsync("first", "experiment"));
    }

    [Fact]
    public async Task CatalogOutageDefersWatchAndRefusesClaimsUntilTheAliasIsConfirmed() {
        var definition = Project("legacy") with { Repository = "Example/Dynamic" };
        Save(definition);
        var context = new ProjectContextService(CatalogPath, _clock);
        var policy = new CoordinationPolicy(1, [new("node", 1, 1, 1, 512, ["test"])]);
        var caller = new CoordinationPrincipal("client", "client", "", ["legacy"], "node") {
            RepositoryAliases = (await context.RepositoryAliasesAsync(default)).Aliases
        };
        var host = new CoordinationPrincipal("host", "host", "", ["legacy"], "node");
        using var store = new CoordinationStore(Path.Combine(_root, "coordination.sqlite"), policy,
            [caller with { RepositoryAliases = null }, host]) { ProjectContext = context };
        await store.InitializeAsync();
        var watch = new ProjectWatch("legacy", 0, 1, "codex", "thread-a");
        var first = await store.WatchProjectAsync(caller, watch, _clock.Now, default);
        _clock.Now += TimeSpan.FromMinutes(1);
        await store.ApplyTimersAsync(_clock.Now, default);
        Assert.Equal("due", await store.ReadAsync(s => s.Wakes[first.Id].State));
        File.Delete(CatalogPath);
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Empty(await store.ExecuteAsync((e, _) => e.WakesToDeliver(host, 0).Items, _clock.Now));
        await Assert.ThrowsAsync<CoordinationConflictException>(() => store.ExecuteAsync((e, _) =>
            e.RecordWakeDelivery(first.Id, new("attempt", "sending"), host), _clock.Now));
        Assert.Equal("due", await store.ReadAsync(s => s.Wakes[first.Id].State));
        // A timer sweep during a long outage cannot spend the remaining pickup window.
        _clock.Now += TimeSpan.FromDays(4);
        await store.ApplyTimersAsync(_clock.Now, default);
        Save(definition);
        _clock.Now += TimeSpan.FromMinutes(1);
        await store.ApplyTimersAsync(_clock.Now, default);
        var resumed = Assert.Single(await store.ExecuteAsync((e, _) => e.WakesToDeliver(host, 0).Items, _clock.Now));
        Assert.Equal(first.Id, resumed.Id);
        Assert.DoesNotContain("example/dynamic", resumed.Prompt);
        Assert.DoesNotContain("legacy", resumed.Prompt);
        Assert.Equal(_clock.Now.AddMinutes(-1), resumed.DueAtUtc);
        await store.ApplyTimersAsync(_clock.Now.AddHours(policy.Ask.WakeExpiryHours).AddMinutes(-1), default);
        Assert.Equal("refused", await store.ReadAsync(s => s.Wakes[first.Id].State));
        var replacement = host with { Id = "replacement", Projects = [] };
        var retained = await store.ExecuteAsync((e, _) => e.WakeStatus(first.Id, replacement),
            _clock.Now.AddHours(policy.Ask.WakeExpiryHours));
        Assert.DoesNotContain("example/dynamic", retained.Prompt);
    }

    [Fact]
    public async Task MissingCatalogCannotAdmitNewWorkUnderAnAliasOfAnExistingRepository() {
        Save(Project("legacy") with { Repository = "Example/Dynamic" });
        var service = new ProjectContextService(CatalogPath, _clock, new Dictionary<string, string> {
            ["Example/Static"] = "configured-project"
        });
        var caller = new CoordinationPrincipal("client", "client", "unused", ["legacy"]);
        async Task<CoordinationPrincipal> ScopeAsync() {
            var snapshot = await service.RepositoryAliasesAsync(default);
            return caller with { RepositoryAliases = snapshot.Aliases, RepositoryCatalogAvailable = snapshot.CatalogAvailable };
        }

        Assert.Equal("legacy", (await ScopeAsync()).ProjectKeyForSubmission("Example/Dynamic"));
        File.Delete(CatalogPath);
        _clock.Now += TimeSpan.FromSeconds(31);
        var offline = await ScopeAsync();
        var rejected = Assert.Throws<CoordinationConflictException>(() => offline.ProjectKeyForSubmission("Example/Dynamic"));
        Assert.Equal("project-directory-unavailable", rejected.Message);
        Assert.Equal("configured-project", offline.ProjectKeyForSubmission("Example/Static"));
        Assert.Equal("legacy", offline.ProjectKeyForSubmission("legacy"));
    }

    [Fact]
    public void ConflictingRepositoryAliasesAreRejectedOnStartup() {
        var settings = new LedgerSettings {
            DataDirectory = _root, ReadToken = new('r', 32), WriteToken = new('w', 32),
            ExpectedReporters = new() { ["machine"] = ["reporter"] },
            CoordinationRepositoryProjects = new() { ["Owner/Repo"] = "First", ["owner/REPO.git"] = "Second" }
        };
        var file = Path.Combine(_root, "settings.json");
        File.WriteAllText(file, JsonSerializer.Serialize(settings, LedgerJson.Options));

        var error = Assert.Throws<InvalidDataException>(() => LedgerSettings.Load(file));

        Assert.Equal("Conflicting coordination repository aliases.", error.Message);
    }

    [Fact]
    public async Task OversizedSourceAndStaleDirectoryRemainExplicitCoverage() {
        var source = Source("large", new string('a', 1024 * 1024 + 1));
        Save(Project("first", source));
        _clock.Now += TimeSpan.FromMinutes(11);
        var service = new ProjectContextService(CatalogPath, _clock);

        var project = await service.ProjectAsync("first", "a");

        Assert.Empty(project!.Knowledge);
        Assert.Contains("first:source-unavailable:large", project.Coverage);
        Assert.Contains("directory-source-stale", project.Coverage);
        Assert.Equal(_clock.Now.AddMinutes(-11), project.AsOfUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("???")]
    public async Task SearchRejectsQueriesWithoutSearchableTerms(string query) {
        Save(Project("first", Source("one", "# Evidence\nExperiment.")));
        var service = new ProjectContextService(CatalogPath, _clock);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SearchAsync("first", query));
    }

    [Fact]
    public void GeneratedClientContractReadsWorkWithoutReflection() {
        var now = _clock.Now;
        var view = JsonSerializer.Deserialize("""
            {"asOfUtc":"2026-01-12T12:00:00Z","rulesVersion":2,"machines":[],
             "counts":{"working":1},"items":[],"coverage":["synthetic-coverage"],"truncated":false}
            """, LedgerReadJson.Default.LedgerWorkView);
        Assert.Equal(now, view!.AsOfUtc);
        Assert.Equal(1, view.Counts["working"]);
        Assert.Equal("synthetic-coverage", Assert.Single(view.Coverage));
    }

    [Theory]
    [InlineData("http://192.0.2.1/")]
    [InlineData("https://example.test/path")]
    [InlineData("https://user@example.test/")]
    [InlineData("https://example.test/?token=value")]
    public void ClientRejectsUnsafeOrAmbiguousCredentialDestinations(string endpoint) {
        Assert.Throws<InvalidDataException>(() => new LedgerClientSettings { Endpoint = endpoint, ReadToken = new('r', 32) }.Validate());
    }

    private KnowledgeSource Source(string id, string content, string outcome = "reference") {
        var path = Path.Combine(_root, id + ".md");
        File.WriteAllText(path, content);
        return new() { Id = id, Title = "Synthetic " + id, Path = path, SourceRef = "https://example.test/source/" + id, Outcome = outcome };
    }

    private static ProjectDefinition Project(string id, params KnowledgeSource[] sources) =>
        new() { Id = id, Name = "Synthetic " + id, Repository = "example/" + id, Sources = sources };

    private void Save(params ProjectDefinition[] projects) => File.WriteAllText(CatalogPath,
        JsonSerializer.Serialize(new ProjectCatalog { ObservedAtUtc = _clock.Now, Projects = projects }, LedgerJson.Options));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Clock : TimeProvider {
        internal DateTimeOffset Now = new(2026, 1, 12, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
