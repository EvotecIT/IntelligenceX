using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class HousekeepingTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("ix-housekeeping-").FullName;
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);
    private static readonly string C = new('c', 64);
    private const string Day = "2026-03-24";
    private string Config => Path.Combine(_root, "agent.json");

    private AgentSettings Agent => new() {
        ReporterConfig = Path.Combine(_root, "reporter.json"), StateDirectory = _root, MachineId = "host",
        WorkspaceRoot = _root, CoordinationConfig = Path.Combine(_root, "coordination.json"), Capabilities = []
    };

    private void Save(string file, object data) => LocalFiles.WriteAtomic(Path.Combine(_root, file),
        JsonSerializer.Serialize(data, LedgerJson.Options));

    private PrDeliveryQueue.Job Job(string digest) => new(Path.Combine(_root, digest + ".private"), digest,
        "private-leases", Config, DateTimeOffset.UtcNow, "waiting", 12, 9);

    [Fact]
    public void RetainedWaitsAreAdditiveEvenWhenJobsHaveStopped() {
        Save($"pr-delivery/{A}.job", Job(A));
        Save($"pr-delivery/{A}.json", new PrProgress(A, "waiting"));
        Save($"pr-delivery/{B}.job", Job(B) with { Next = null, State = "held-IOException" });
        Save($"pr-delivery/{B}.json", new PrProgress(B, "waiting"));
        Save($"pr-delivery/{C}.job", Job(C) with { Steps = 3, QuietWaits = 0 });
        Save($"pr-delivery/{C}.json", new PrProgress(C, "settling"));
        File.WriteAllText(Job(A).Plan + ".pause", "");
        var result = HousekeepingMetrics.Delivery(_root, Config);
        Assert.False(result.Partial);
        Assert.Equal(27, result.Steps);
        Assert.Equal(18, result.QuietWaits);
        Assert.Equal(3, result.Jobs);
        Assert.Equal(3, result.Receipts);
        Assert.Equal(1, result.States["waiting"]);
        Assert.Equal(1, result.States["failed"]);
        Assert.Equal(1, result.States["paused"]);
        Assert.DoesNotContain(_root, JsonSerializer.Serialize(result));
    }

    [Fact]
    public void FailedCleanupIsVisibleAfterMergeUnlessCompletedOrUnconfirmed() {
        foreach (var digest in new[] { A, B, C })
            Save($"pr-delivery/{digest}.job", Job(digest) with { Next = null, State = "held-HttpRequestException" });
        Save($"pr-delivery/{A}.json", new PrProgress(A, "merged"));
        Save($"pr-delivery/{B}.json", new PrProgress(B, "complete"));
        Save($"pr-delivery/{C}.json", new PrProgress(C, "merged", Pending: "remote-delete"));
        var result = HousekeepingMetrics.Delivery(_root, Config);
        Assert.Equal(1, result.States["failed"]);
        Assert.Equal(1, result.States["complete"]);
        Assert.Equal(1, result.States["unconfirmed"]);
        Assert.Equal(1, result.Unconfirmed);
        Assert.False(result.States.ContainsKey("merged"));
    }

    [Fact]
    public void MissingMalformedOrMismatchedQueueEvidenceCannotLookHealthy() {
        Save($"pr-delivery/{A}.job", Job(A) with { Steps = 2 });
        Save($"pr-delivery/{B}.job", Job(B));
        Save($"pr-delivery/{C}.json", new PrProgress(A, "complete"));
        Save("pr-delivery/other.json", new { secret = "untrusted" });
        var result = HousekeepingMetrics.Delivery(_root, Config);
        Assert.True(result.Partial);
        Assert.Equal(1, result.MissingReceipts);
        Assert.Equal(3, result.Invalid);
        Assert.Equal(9, result.QuietWaits);
        Assert.Empty(HousekeepingMetrics.Delivery(_root, "unrelated").States);
    }

    [Fact]
    public void ForegroundReceiptAloneDoesNotImplyBackgroundActivityOrSavings() {
        Save($"pr-delivery/{A}.json", new PrProgress(A, "waiting"));
        Save($"pr-delivery/{B}.json", new PrProgress(B, "waiting", QueueStopped: true));
        Save($"pr-delivery/{C}.json", new PrProgress(C, "reconcile-merge", Pending: "merge"));
        var result = HousekeepingMetrics.Delivery(_root, Config);
        Assert.Equal(0, result.Jobs);
        Assert.Equal(0, result.QuietWaits);
        Assert.Equal(1, result.States["foregroundWaiting"]);
        Assert.Equal(1, result.States["held"]);
        Assert.Equal(1, result.Unconfirmed);
    }

    [Fact]
    public void TopicArchiveAndWorktreeOutcomesStaySeparate() {
        Save($"topic-closeout/{A}.job", new TopicJob(Config, Job(A).Plan, A));
        Save($"topic-closeout/{A}.json", new TopicReceipt(A, "topic:sample", "retry", "board"));
        Save($"topic-closeout/{B}.json", new TopicReceipt(B, "topic:sample", "complete", CompletedAtUtc: DateTimeOffset.UtcNow));
        var topics = HousekeepingMetrics.Topics(_root, Config);
        Assert.Equal(1, topics.Unconfirmed);
        Assert.Equal(1, topics.States["complete"]);
        Assert.True(HousekeepingMetrics.Archives(Agent).Unavailable);
        Save("reporter.json", new ReporterSettings { MachineId = "host", Endpoint = "unused", Token = "unused",
            ReporterId = "reporter", SpoolDirectory = _root });
        var thread = Guid.NewGuid();
        var target = new ArchiveCleanupRegistration(thread, "host", "root", DateTimeOffset.UtcNow, _root, null, []);
        Save($"deferred-archives/{thread:D}.json", new DeferredArchiveRequest(Guid.NewGuid(), target, "turn", null, "archived") {
            DeleteWorktree = true, WorktreeCleanup = "waiting-native-worktree"
        });
        Assert.Equal(1, HousekeepingMetrics.Archives(Agent).States["cleanupPending"]);
        var id = Guid.NewGuid();
        Save($"scratch-cleanup/{id:N}.json", new ScratchCleanupReceipt(id, "host", _root, "deleted", "none"));
        Assert.Equal(1, HousekeepingMetrics.Scratch(Agent).States["deleted"]);
        foreach (var state in new[] { "temporary", "temporary-claim" }) {
            var pending = Guid.NewGuid();
            Save($"scratch-cleanup/{pending:N}.json", new ScratchCleanupReceipt(pending, "host", _root, state, "none"));
        }
        Assert.Equal(2, HousekeepingMetrics.Scratch(Agent).States["waiting"]);
    }

    [Fact]
    public void AggregateLimitationsDoNotBecomeZeroCostOrZeroUsage() {
        HousekeepingCommand.DailyUsage Read(CoordinationUsageTotal? value) =>
            HousekeepingCommand.UsageSummary(Day, new(Day, [], []) { Total = value });
        var measured = new CoordinationUsageTotal("all", 2, 1, 0, 1, 2, 0.02) { SyntheticCount = 0, UnknownCostCount = 0 };
        Assert.Null(Read(null).Records);
        Assert.Null(Read(measured with { UnknownCostCount = 2, CostUsd = 0 }).KnownCostUsd);
        Assert.Null(Read(measured with { UnknownCostCount = null }).KnownCostUsd);
        Assert.False(Read(measured with { SyntheticCount = 1 }).ObservedCostsComplete);
        Assert.False(Read(measured with { UnknownCostCount = 1 }).ObservedCostsComplete);
        Assert.True(Read(measured).ObservedCostsComplete);
        Assert.Equal(0.02, Read(measured).KnownCostUsd);
    }

    [Fact]
    public async Task OfflineRunDoesNotRequireCoordinationCredentials() {
        Save("agent.json", Agent);
        Save("reporter.json", new ReporterSettings { MachineId = "host", Endpoint = "unused", Token = "unused",
            ReporterId = "reporter", SpoolDirectory = _root });
        Assert.Equal(0, await HousekeepingCommand.RunAsync(["--config", Config, "--local-only"]));
        Assert.Equal(2, await HousekeepingCommand.RunAsync(["--config", Config, "--day", "yesterday"]));
        Assert.Equal(1, await HousekeepingCommand.RunAsync(["--config", Config]));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
