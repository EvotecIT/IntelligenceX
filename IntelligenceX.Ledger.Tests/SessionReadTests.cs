using DBAClientX;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

// BusyWriterDoesNotBlockEitherReadEndpoint measures the accounting deadline while the writer gate is held.
// Keep parallel test workloads from delaying the cancellation timer and its continuations.
[Collection("Ledger stability")]
public sealed class SessionReadTests : IDisposable {
    private readonly string _root = LedgerTestPaths.NewDirectory("session-reads");
    private string Database => Path.Combine(_root, "ledger.sqlite");
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
    private static readonly CoordinationPrincipal Caller = new("client", "client", "", ["sample"]) {
        RepositoryAliases = new Dictionary<string, string> { ["example/repo"] = "sample" }
    };

    private static DiscussionView Item(string project, bool notify) => new(Guid.NewGuid().ToString(), project,
        "private-proposal", new("pc", "codex", Guid.NewGuid().ToString()), new("mini", "claude", Guid.NewGuid().ToString()),
        new("private-terms", "one", "two"), "revision", 1, 0, true, false, "open", Now, Now.AddDays(1), notify);

    [Fact]
    public async Task UsefulReadsDeduplicateProjectsAndSurviveBackupWithoutPrivateMaterial() {
        var backup = Path.Combine(_root, "snapshot.sqlite");
        var target = Path.Combine(_root, "restored");
        var passive = Item("Example/Repo", false);
        var active = Item("sample", true);
        using (var store = new LedgerStore(Database, new(new()))) {
            await store.InitializeAsync();
            Task Read(string action, params DiscussionView[] rows) =>
                store.RecordHandoffReadAsync(action, new(rows), Caller, Now, default);
            await Read("inbox");
            await Read("start", passive);
            await Read("accept", active);
            Assert.Empty(await store.SessionReadsAsync(Now));
            await Read("inbox", passive, active, Item("Example/Other.git", true));
            await Task.WhenAll(Read("read", passive), Read("read", active));
            await LedgerBackup.CreateAsync(Database, backup);
        }
        var snapshot = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(backup));
        Assert.DoesNotContain(passive.Initiator.SessionId, snapshot);
        Assert.DoesNotContain(passive.Peer.SessionId, snapshot);
        Assert.DoesNotContain(passive.Topic, snapshot);
        Assert.DoesNotContain(passive.Terms.Proposal, snapshot);
        await LedgerBackup.RestoreAsync(backup, target);
        using var restored = new LedgerStore(Path.Combine(target, "ledger.sqlite"), new(new()));
        await restored.InitializeAsync();
        var counts = await restored.SessionReadsAsync(Now);
        Assert.Equal(3, counts.Count);
        Assert.Equal(new SessionReadCounts(2, 1, 2, 0), counts[""]);
        Assert.Equal(counts[""], counts["sample"]);
        Assert.Equal(new SessionReadCounts(0, 1, 0, 0), counts["example/other"]);
    }

    [Fact]
    public async Task ContextUsesOnlySuccessfulNonemptyResultsAndExactNativeRepositoryMatches() {
        using var store = new LedgerStore(Database, new(new()));
        await store.InitializeAsync();
        var id = Guid.NewGuid();
        await store.IngestAsync([new() {
            EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), Sequence = 1, MachineId = "pc", ReporterId = "reporter",
            ItemId = "item", Provider = "codex", Source = "watcher", ObservedAtUtc = Now,
            Session = new() { SourceSessionId = id, Repository = new("Example/Repo", "main", null, null,
                [], [], false, null, "observed", true) }
        }], Now);
        var catalog = new ProjectContextService(null, null, Caller.RepositoryAliases!);
        var query = new SessionContextQuery("pc", "codex", id.ToString());
        var ok = new SessionContextResult("ok", [new("plan", "private-context")]);
        await store.RecordContextReadAsync(query, new("redacted", []), catalog, Now, default);
        await store.RecordContextReadAsync(query, new("ok", []), catalog, Now, default);
        Assert.Empty(await store.SessionReadsAsync(Now));
        await store.RecordContextReadAsync(query, ok, catalog, Now, default);
        await store.RecordContextReadAsync(query with { Provider = "claude" }, ok, catalog, Now, default);
        await store.RecordContextReadAsync(query with { Machine = "mini" }, ok, catalog, Now, default);
        var counts = await store.SessionReadsAsync(Now);
        Assert.Equal(2, counts.Count);
        Assert.Equal(new SessionReadCounts(0, 0, 0, 3), counts[""]);
        Assert.Equal(new SessionReadCounts(0, 0, 0, 1), counts["sample"]);
        var runtime = new LedgerRuntime(store, new LedgerSettings { DataDirectory = _root,
            ReadToken = new('r', 32), WriteToken = new('w', 32) });
        using var owner = new OwnerService(null, runtime, store, null, projects: catalog);
        await store.RecordContextReadAsync(query, ok, catalog, DateTimeOffset.UtcNow, default);
        var scoped = await owner.ReadAsync("Example/Repo", null, default);
        Assert.True(scoped.Metrics["coordinationContextReads"] > 0);
        Assert.DoesNotContain("coordinationExchangeLimit", scoped.Metrics.Keys);
        Assert.Equal(0, (await owner.ReadAsync("Other/Repo", null, default)).Metrics["coordinationContextReads"]);
    }

    [Fact]
    public async Task BusyWriterDoesNotBlockEitherReadEndpoint() {
        using var store = new LedgerStore(Database, new(new()));
        await store.InitializeAsync();
        await store.WriterGate.WaitAsync();
        try {
            var handoff = store.RecordHandoffReadAsync("read", new([Item("sample", false)]), Caller, Now,
                default, bestEffort: true);
            var context = store.RecordContextReadAsync(new("pc", "codex", Guid.NewGuid().ToString()),
                new("ok", [new("plan", "private-context")]), new ProjectContextService(null), Now,
                default, bestEffort: true);
            await Task.WhenAll(handoff, context).WaitAsync(TimeSpan.FromSeconds(5));
        } finally { store.WriterGate.Release(); }
        Assert.Empty(await store.SessionReadsAsync(Now));
    }

    [Fact]
    public async Task RetainsThirtyUtcDaysAndDeletesExpiredBucketsOnWrite() {
        using var store = new LedgerStore(Database, new(new()));
        await store.InitializeAsync();
        Task Read(DateTimeOffset date) => store.RecordHandoffReadAsync("read", new([Item("sample", false)]), Caller, date, default);
        await Read(Now.AddDays(-29).AddTicks(-1).ToOffset(TimeSpan.FromHours(2)));
        await Read(Now.AddDays(-29).ToOffset(TimeSpan.FromHours(-2)));
        Assert.Equal(1L, (await store.SessionReadsAsync(Now))[""].Exact);
        await Read(Now);
        Assert.Equal(2L, (await store.SessionReadsAsync(Now))[""].Exact);
        Assert.Empty(await store.SessionReadsAsync(Now.AddDays(30)));
        using var sqlite = new SQLite();
        await using var db = await sqlite.OpenSessionAsync(Database, default);
        Assert.Equal(4L, Convert.ToInt64(await db.ExecuteScalarAsync("SELECT COUNT(*) FROM session_reads")));
    }

    public void Dispose() {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
