using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CoordinationStoreTests : IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ix-coordination-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly CoordinationPolicy Policy = new(1, [new("machine", 2, 1, 4, 4096, ["build"])]);
    private static readonly CoordinationPrincipal Client = new("client", "client", "unused", ["sample"]);
    private static CoordinationRequest Request(string id) => new(id, "goal", "build", "build", "machine", null,
        new(BuildSlots: 1, CpuUnits: 2), new("sample", "feature/" + id, new string('a', 40), null, "checkpoint", "build"), [], 1, "authorization");

    [Fact]
    public async Task DriveWarningsFollowCommittedHostTimeEvenWhenRequestsFinishOutOfOrder() {
        using var store = new CoordinationStore(Path.Combine(_directory, "coordination.sqlite"), Policy);
        await store.InitializeAsync();
        async Task Publish(DateTimeOffset time, bool warning) {
            var host = new CoordinationHost("machine", "boot", time, ["build"]) { DriveNotResponding = warning };
            await store.ExecuteAsync((e, _) => { e.ObserveHost(host, new("host", "host", "unused", [], "machine")); return true; }, time);
            store.RecordPulse("machine", time, null, driveWarning: warning ? time : null);
        }
        await Publish(Now, true);
        store.RecordPulse("machine", Now.AddSeconds(1), null, driveWarning: Now.AddSeconds(-1));
        Assert.True((await store.ReadAgentStatusAsync("machine", Now.AddSeconds(1), default)).DriveNotResponding);
        await Publish(Now.AddSeconds(2), false);
        store.RecordPulse("machine", Now.AddSeconds(3), null, driveWarning: Now);
        Assert.False((await store.ReadAgentStatusAsync("machine", Now.AddSeconds(3), default)).DriveNotResponding);
    }

    [Fact]
    public async Task RestartPreservesRequestIdentityJournalAndUncertainOccupancy() {
        var path = Path.Combine(_directory, "coordination.sqlite");
        string grant;
        using (var store = new CoordinationStore(path, Policy)) {
            await store.InitializeAsync();
            await store.ExecuteAsync((e, _) => e.SetGoal(new("goal", "", 0, false, false, "authorization", ["criterion"]), Client, 0), Now);
            await store.ExecuteAsync((e, _) => { e.ObserveHost(new("machine", "boot", Now, ["build"]), new("host", "host", "unused", [], "machine")); return true; }, Now);
            grant = (await store.ExecuteAsync((e, _) => e.Submit(Request("first"), Client), Now)).GrantId!;
            Assert.Throws<IOException>(() => { using var competing = new CoordinationStore(path, Policy); competing.InitializeAsync().GetAwaiter().GetResult(); });
        }
        using var restarted = new CoordinationStore(path, Policy);
        await restarted.InitializeAsync();
        var retry = await restarted.ExecuteAsync((e, _) => e.Submit(Request("first"), Client), Now.AddSeconds(1));
        Assert.Equal(grant, retry.GrantId);
        await restarted.ExecuteAsync((e, _) => e.Submit(Request("second"), Client), Now.AddSeconds(1));
        var summary = await restarted.ExecuteAsync((e, _) => { e.Schedule(); return e.Summary("sample"); }, Now.AddMinutes(3));
        Assert.Equal(1, summary.Counts["reconcile"]);
        Assert.Equal(1, summary.Counts["queued"]);
        var journal = await restarted.ChangesAsync(0, 100);
        Assert.Single(journal, c => c.RequestId == "first" && c.Stage == "requested");
        Assert.Single(journal, c => c.RequestId == "first" && c.Stage == "admitted");
        Assert.Single(journal, c => c.RequestId == "first" && c.Stage == "reconciliation-required");
    }

    [Fact]
    public async Task RejectedTransactionRollsBackProjectionAndJournal() {
        using var store = new CoordinationStore(Path.Combine(_directory, "coordination.sqlite"), Policy);
        await store.InitializeAsync();
        await Assert.ThrowsAsync<CoordinationConflictException>(() => store.ExecuteAsync<bool>((e, _) => {
            e.SetGoal(new("goal", "", 0, false, false, "authorization", ["criterion"]), Client, 0);
            throw new CoordinationConflictException("injected-command-failure");
        }, Now));
        Assert.False(await store.ExecuteAsync((_, s) => s.Goals.ContainsKey("goal"), Now));
        Assert.Empty(await store.ChangesAsync(0, 100));
    }

    internal static DiscussionRecord Discussion(string id) {
        var view = new DiscussionView(id, "sample", "Release", new("machine", "codex", "37c1087a-74cd-452d-9055-cf8088c8ed61"),
            new("machine", "claude", "fd0a4ad7-8fa5-4243-8e98-33098a2dcd93"), new("Test first", "Build", "Review"),
            "revision", 1, 0, true, false, "pending", Now, Now.AddHours(1), true);
        return new(view, "first-key", null, new() { ["start"] = "received" }, [view], "peer-" + id);
    }

    [Fact]
    public async Task PruningRetiresTheIdAcrossRestartAndRejectsLateMessagesInTheSameTransaction() {
        var path = Path.Combine(_directory, "coordination.sqlite");
        var record = Discussion("release");
        using (var store = new CoordinationStore(path, Policy)) {
            await store.InitializeAsync();
            await store.ExecuteAsync((_, s) => s.Discussions.TryAdd("release", record), Now);
            Assert.Equal("received", await store.ReadAsync(s => s.Discussions["release"].Receipts["start"]));
            Assert.Equal(record.View, Assert.Single(await store.ReadDiscussionsAsync(default)));
            Assert.False(await store.DiscussionAsync("release", e => e.DiscussionIdRetired, Now, default));
            Assert.True(await store.ExecuteAsync((_, s) => s.Discussions.Remove("release"), Now));
        }
        using var restarted = new CoordinationStore(path, Policy);
        await restarted.InitializeAsync();
        Assert.True(await restarted.DiscussionAsync("release", e => e.DiscussionIdRetired, Now, default));
        var error = await Assert.ThrowsAsync<CoordinationConflictException>(() => restarted.ExecuteAsync((e, state) => {
            state.Discussions.Add("release", record);
            return e.SendThreadMessage(new(record.MessageId!, "sample", "machine", "codex", record.View.Initiator.SessionId,
                "Late notice", "queue", "claude", record.View.Peer.SessionId), Client with { MachineId = "machine" },
                idRetired: false, discussion: true);
        }, Now));
        Assert.Equal("discussion-id-retired", error.Message);
        Assert.Empty(await restarted.ReadAsync(state => state.Discussions));
        Assert.Empty(await restarted.ExecuteAsync((_, state) => state.ThreadMessages, Now));
        Assert.Empty(await restarted.ChangesAsync(0, 100));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
