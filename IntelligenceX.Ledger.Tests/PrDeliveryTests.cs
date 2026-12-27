using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class PrDeliveryTests {
    private static readonly string Head = new('a', 40), Base = new('b', 40);
    private static readonly PrDeliveryPlan Plan = new("example/repo", Path.GetTempPath(), "feature/sample", "main",
        Head, Base, "Change", "Body", "holder", "lease", "task", "test receipt", DateTimeOffset.MaxValue,
        Merge: new("owner", "pass", "no changes", "resolved", 90, "squash", true, true, true, true),
        Cleanup: new("owner", RemoteBranch: true));

    [Fact]
    public void BranchRetirementRequiresFreshScansFromEveryExpectedMachine() {
        var now = DateTimeOffset.UtcNow;
        var activity = new RepositoryActivity("", Plan.Repo, [], [], []) {
            Checkouts = [], ExpectedCheckoutMachines = ["owner", "peer"],
            CheckoutScans = [new("owner", now), new("peer", now)]
        };
        bool Covered(RepositoryActivity value) => PrDeliveryHost.HasOwnershipCoverage(value, "owner", now);
        Assert.True(Covered(activity));
        Assert.Equal("checkout-scans-missing", PrDeliveryHost.OwnershipHold(
            activity with { CheckoutScans = null, Checkouts = null }, "owner", now));
        Assert.Equal("checkout-inventory-incomplete", PrDeliveryHost.OwnershipHold(
            activity with { Checkouts = null }, "owner", now));
        Assert.False(Covered(activity with { ExpectedCheckoutMachines = null }));
        Assert.False(Covered(activity with { CheckoutScans = [new("owner", now)] }));
        Assert.False(Covered(activity with { CheckoutScans = [new("owner", now), new("peer", now.AddMinutes(-21))] }));
        Assert.False(Covered(activity with { CheckoutScans = [new("owner", now), new("peer", now, true)] }));
        foreach (var gap in new[] { "repository-metadata-missing", "repository-metadata-unobserved:peer",
                     "reporter-not-enrolled:peer", "reporter-silent:peer" })
            Assert.False(Covered(activity with { Coverage = [gap] }), gap);
    }

    [Fact]
    public void OpenCandidateUsesLiveBaseAndRefusesMissingOrRetargetedBranches() {
        var repo = new { full_name = Plan.Repo };
        var row = System.Text.Json.JsonSerializer.SerializeToElement(new {
            number = 7, state = "open", merged = false, draft = false, title = "Change", body = "Body", updated_at = "now",
            head = new { @ref = Plan.Branch, sha = Head, repo },
            @base = new { @ref = Plan.Base, sha = new string('c', 40), repo }
        });
        Assert.Equal(Base, PrDeliveryHost.ParseCandidate(Plan, 7, row, Base).Base);
        Assert.Equal("base-unavailable", Assert.Throws<PrHold>(() => PrDeliveryHost.ParseCandidate(Plan, 7, row, null)).Message);
        Assert.Equal("pr-identity-changed", Assert.Throws<PrHold>(() =>
            PrDeliveryHost.ParseCandidate(Plan with { Base = "other" }, 7, row, Base)).Message);
    }

    [Fact]
    public async Task RefusalBeforeSendingLeavesNoIntentAndShortLeaseBoundsSleep() {
        var host = new Host { RefusePush = true };
        await Assert.ThrowsAsync<PrHold>(() => host.Run());
        Assert.Null(host.Receipt.Pending);
        Assert.Empty(host.Writes);
        host.RefusePush = false;
        await host.Run();
        Assert.Equal("push", host.Writes.First());
        var now = host.Clock.GetUtcNow();
        Assert.Equal(TimeSpan.FromSeconds(15), PrDeliveryHost.WatchDelay(now.AddSeconds(30), now));
        Assert.Equal(TimeSpan.FromSeconds(65), PrDeliveryHost.WatchDelay(now.AddHours(1), now));
    }

    private sealed class Host : IPrDeliveryHost {
        internal readonly FakeTimeProvider Clock = new();
        internal readonly List<string> Writes = [];
        internal string? Remote;
        internal PrCandidate? Candidate;
        internal PrProgress Receipt = new("digest");
        internal bool LoseMergeResponse, LoseCreateResponse, Stale;
        internal string Checks = "green";
        internal int Threads;
        internal string? Discussion;
        internal Task<PrProgress> Run(PrDeliveryPlan? plan = null) =>
            new PrDelivery(plan ?? Plan, Receipt, this, value => Receipt = value, Clock).StepAsync();

        internal bool LostLease, PreflightExpired, RefusePush, CancelBefore, CancelAfter;
        public Task VerifyLeaseAsync() => LostLease ? throw new PrHold("lease-lost") : Task.CompletedTask;
        public Task VerifyOwnerAsync() => Task.CompletedTask;
        public Task<string?> RemoteHeadAsync() => Task.FromResult(Remote);
        public Task<PrCandidate?> LookupAsync(int? number) => Task.FromResult(Candidate);
        public Task PushAsync(Action sending) {
            if (RefusePush) throw new PrHold("paused");
            sending();
            Assert.Equal("push", Receipt.Pending);
            Writes.Add("push");
            Remote = Head;
            return Task.CompletedTask;
        }
        public Task PublishAsync(int? number, Action sending) {
            sending();
            Assert.Equal("create", Receipt.Pending);
            Writes.Add("create");
            Candidate = new(7, Head, Base, "open", null, Plan.Title, Plan.Body, "initial", false);
            if (LoseCreateResponse) throw new IOException();
            return Task.CompletedTask;
        }
        public Task SubscribeAsync(PrSubscription subscription, int number, string id) {
            Writes.Add("watch");
            return Task.CompletedTask;
        }
        public Task<PullRequestReadiness> ReadAsync(int number) => Task.FromResult(new PullRequestReadiness {
            Repo = Plan.Repo, HeadRepository = Plan.Repo, HeadBranch = Plan.Branch, BaseBranch = Plan.Base,
            Pr = number, HeadSha = Head, BaseSha = Base, CheckedAtUtc = Clock.GetUtcNow().AddMinutes(Stale ? -2 : 0),
            RecheckedAfterObservedHead = true, State = "open", Draft = false, Checks = Checks, CheckCount = 1,
            Mergeable = "mergeable", MergeState = "clean", Verdict = "ready", UnresolvedThreads = Threads
        });
        public Task<string?> DiscussionAsync(int number) => Task.FromResult(Discussion);
        public Task PreflightAsync(PrCandidate target) => Task.CompletedTask;
        public Task MergeAsync(PrCandidate target) {
            Assert.Equal("merge", Receipt.Pending);
            if (PreflightExpired) throw new PrHold("preflight-expired");
            if (CancelBefore) PrDeliveryHost.CheckMergeActive(() => throw new OperationCanceledException());
            Writes.Add("merge");
            if (CancelAfter) throw new OperationCanceledException();
            if (LoseMergeResponse) throw new IOException();
            Candidate = target with { State = "merged", Merged = new('c', 40) };
            return Task.CompletedTask;
        }
        public Task<PrProgress> CleanupAsync(PrProgress state, Action<PrProgress> save) {
            Assert.Equal(Candidate!.Merged, state.MergeCommit);
            Writes.Add("cleanup");
            return Task.FromResult(state with { State = "complete" });
        }
    }

    [Fact]
    public async Task RealGitOnlyRetiresThePublishedTipAndPreservesCheckedOutBranches() {
        var root = LedgerTestPaths.NewDirectory("pr-delivery");
        var remote = Path.Combine(root, "origin.git");
        async Task<string> Git(params string[] args) =>
            (await ReporterWorkspaceCache.GitAsync(root, args, default, TimeSpan.FromSeconds(20)) ??
                throw new IOException(args[0])).Trim();
        try {
            Directory.CreateDirectory(root);
            await Git("init", "--initial-branch=main");
            await Git("init", "--bare", remote);
            await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "commit", "--no-gpg-sign", "--allow-empty", "-m", "base");
            var first = await Git("rev-parse", "HEAD");
            await Git("switch", "-c", Plan.Branch);
            var prior = new PrBranch(root, remote, Plan.Reference, first);
            await prior.PushAsync(null);
            Assert.Equal("checked-out", await prior.RetireLocalAsync());
            await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "commit", "--no-gpg-sign", "--allow-empty", "-m", "next");
            var second = await Git("rev-parse", "HEAD");
            var updated = new PrBranch(root, remote, Plan.Reference, second);
            await updated.PushAsync(first);
            await Assert.ThrowsAsync<PrHold>(() => prior.DeleteRemoteAsync());
            Assert.StartsWith(second, await Git("ls-remote", remote, Plan.Reference));
            await Git("switch", "main");
            Assert.Equal("changed", await prior.RetireLocalAsync());
            await updated.DeleteRemoteAsync();
            Assert.Empty(await Git("ls-remote", remote, Plan.Reference));
            Assert.Equal("retained-by-git", await updated.RetireLocalAsync());
            Assert.Equal(first, await Git("rev-parse", "HEAD"));
            await Git("merge", "--ff-only", Plan.Branch);
            var key = "branch." + Plan.Branch;
            await Git("config", "--local", key + ".remote", "stale");
            await Git("config", "--local", key + ".other.remote", "keep");
            var configLock = Path.Combine(root, ".git", "config.lock");
            File.WriteAllText(configLock, "");
            var locked = await Assert.ThrowsAsync<PrHold>(() => updated.RetireLocalAsync());
            Assert.Equal("git-config-unconfirmed", locked.Message);
            File.Delete(configLock);
            Assert.Equal(second, await Git("rev-parse", Plan.Reference));
            Assert.Equal("stale", await Git("config", "--local", key + ".remote"));
            var interrupted = await Assert.ThrowsAsync<PrHold>(() => updated.WithPreparedDeletionAsync(async () => {
                await Assert.ThrowsAsync<IOException>(() => Git("-c", "core.filesRefLockTimeout=0",
                    "update-ref", Plan.Reference, first, second));
                throw new PrHold("interrupted");
            }));
            Assert.Equal("interrupted", interrupted.Message);
            Assert.Equal(second, await Git("rev-parse", Plan.Reference));
            Assert.Equal("absent", await updated.RetireLocalAsync());
            Assert.Equal("absent", await updated.RetireLocalAsync());
            Assert.Equal("keep", await Git("config", "--local", key + ".other.remote"));
            Assert.DoesNotContain(key + ".remote", await Git("config", "--local", "--name-only", "--list"));
        } finally {
            if (OperatingSystem.IsWindows())
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            await LedgerTestPaths.DeleteServedDirectoryAsync(root);
        }
    }

    [Fact]
    public async Task BackgroundRestartHonorsTerminalReceiptUntilExplicitEnqueue() {
        var host = new Host { Threads = 1 };
        var dir = Directory.CreateTempSubdirectory("ix-terminal-");
        try {
            var path = Path.Combine(dir.FullName, "digest.json");
            var job = PrDeliveryQueue.Enqueue(dir.FullName, "plan", "digest", "leases", "agent");
            var due = File.ReadAllText(job);
            void Save(PrProgress value) {
                host.Receipt = value;
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(value, LedgerJson.Options));
            }
            Task<PrProgress> Restart() => new PrDelivery(Plan,
                System.Text.Json.JsonSerializer.Deserialize<PrProgress>(File.ReadAllText(path), LedgerJson.Options)!,
                host, Save, host.Clock).StepAsync(background: true);
            Save(host.Receipt);
            Assert.Equal("agent-required", (await Restart()).State);
            host.Threads = 0;
            Assert.Equal(due, File.ReadAllText(job)); // Crash before the queue file was updated.
            Assert.Equal("agent-required", (await Restart()).State);
            Assert.Equal(["push", "create"], host.Writes);
            var foreground = new PrDelivery(Plan, host.Receipt, host, Save, host.Clock);
            Assert.Equal("settling", (await foreground.StepAsync()).State);
            Assert.True(host.Receipt.QueueStopped);
            host.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal("explicit-enqueue-required", (await Restart()).State);
            Assert.DoesNotContain("merge", host.Writes);
            PrDeliveryQueue.Enqueue(dir.FullName, "plan", "digest", "leases", "agent");
            Assert.Equal("complete", (await Restart()).State);
        } finally { dir.Delete(true); }
    }

    [Fact]
    public async Task APreSendRefusalRemainsStoppedAfterRestart() {
        var host = new Host { RefusePush = true };
        Task<PrProgress> Run() => new PrDelivery(Plan, host.Receipt, host, value => host.Receipt = value, host.Clock)
            .StepAsync(background: true);
        Assert.Equal("paused", (await Run()).State);
        Assert.True(host.Receipt.QueueStopped);
        host.RefusePush = false;
        Assert.Equal("paused", (await Run()).State);
        Assert.Empty(host.Writes);
    }

    [Fact]
    public async Task OnlyCancellationProvenBeforeSendClearsMergeIntent() {
        var host = new Host { CancelBefore = true };
        await host.Run();
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("waiting", (await host.Run()).State);
        Assert.Null(host.Receipt.Pending);
        Assert.DoesNotContain("merge", host.Writes);
        host.CancelBefore = false;
        host.CancelAfter = true;
        Assert.Equal("settling", (await host.Run()).State);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.Run());
        Assert.Equal("merge", host.Receipt.Pending);
        Assert.False(host.Receipt.QueueStopped);
        var resumed = new PrDelivery(Plan, host.Receipt, host, value => host.Receipt = value, host.Clock);
        Assert.Equal("reconcile-merge", (await resumed.StepAsync(background: true)).State);
        Assert.True(host.Receipt.QueueStopped);
        Assert.Equal(["push", "create", "merge"], host.Writes);
    }

    [Fact]
    public async Task ResumesLostPublicationAndRestartsSettlementWhenFeedbackChanges() {
        var host = new Host { LoseCreateResponse = true };
        var plan = Plan with { Subscription = new("repo", "codex", Guid.NewGuid().ToString(), Path.GetTempPath()) };
        await Assert.ThrowsAsync<IOException>(() => host.Run(plan));
        Assert.Equal("settling", (await host.Run(plan)).State);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        host.Candidate = host.Candidate! with { Updated = "reply" };
        Assert.Equal("settling", (await host.Run(plan)).State);
        host.Clock.Advance(TimeSpan.FromSeconds(89));
        Assert.Equal("settling", (await host.Run(plan)).State);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("complete", (await host.Run(plan)).State);
        await host.Run(plan);
        Assert.Equal(["push", "create", "watch", "merge", "cleanup"], host.Writes);
    }

    [Fact]
    public async Task AmbiguousMergeNeverResendsAndCleanupWaitsForProof() {
        var host = new Host { LoseMergeResponse = true };
        await host.Run();
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<IOException>(() => host.Run());
        Assert.Equal("reconcile-merge", (await host.Run()).State);
        Assert.Equal(["push", "create", "merge"], host.Writes);
        host.Candidate = host.Candidate! with { State = "merged", Merged = new('c', 40) };
        Assert.Equal("complete", (await host.Run()).State);
        Assert.Equal(["push", "create", "merge", "cleanup"], host.Writes);
    }

    [Fact]
    public async Task ExpiredPreflightBeforeSendRequiresFreshSettlementInsteadOfAmbiguousMerge() {
        var host = new Host { PreflightExpired = true };
        await host.Run();
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("waiting", (await host.Run()).State);
        Assert.Null(host.Receipt.Pending);
        host.PreflightExpired = false;
        Assert.Equal("settling", (await host.Run()).State);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("complete", (await host.Run()).State);
        Assert.Equal(["push", "create", "merge", "cleanup"], host.Writes);
    }

    [Fact]
    public async Task LeaseLostDuringPreflightPreventsMergeIntent() {
        var host = new Host();
        await host.Run();
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        host.LostLease = true;
        await Assert.ThrowsAsync<PrHold>(() => host.Run());
        Assert.Null(host.Receipt.Pending);
        Assert.Equal(["push", "create"], host.Writes);
    }

    [Fact]
    public async Task NoMergeAuthorityStopsAtReadyAndCannotAuthorizeCleanup() {
        var host = new Host();
        await Assert.ThrowsAsync<PrHold>(() => host.Run(Plan with { Merge = null }));
        await Assert.ThrowsAsync<PrHold>(() => host.Run(Plan with { Merge = Plan.Merge! with { ReviewSatisfied = false } }));
        Assert.Empty(host.Writes);
        Assert.Equal("ready", (await host.Run(Plan with { Merge = null, Cleanup = null })).State);
        Assert.Equal(["push", "create"], host.Writes);
    }

    [Theory]
    [InlineData("remote", "remote-head-changed")]
    [InlineData("base", "closed-draft-or-base-changed")]
    [InlineData("discussion", "discussion-changed")]
    [InlineData("late", "agent-required")]
    [InlineData("stale", "waiting")]
    [InlineData("failure", "agent-required")]
    [InlineData("retitled", "description-changed")]
    public async Task ChangedOrIncompleteEvidenceCannotAdvanceToMerge(string scenario, string expected) {
        var host = new Host();
        await host.Run();
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        switch (scenario) {
            case "remote": host.Remote = new('d', 40); break;
            case "base": host.Candidate = host.Candidate! with { Base = new('d', 40) }; break;
            case "discussion": host.Discussion = "unread"; break;
            case "late": host.Threads = 1; break;
            case "stale": host.Stale = true; break;
            case "failure": host.Checks = "failing"; break;
            case "retitled": host.Candidate = host.Candidate! with { Title = "Revised" }; break;
        }
        Assert.Equal(expected, (await host.Run()).State);
        Assert.Null(host.Receipt.GreenSince);
        Assert.Equal(["push", "create"], host.Writes);
    }
}
