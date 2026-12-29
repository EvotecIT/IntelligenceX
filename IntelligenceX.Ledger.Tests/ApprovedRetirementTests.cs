using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Telemetry.Agents;
using Xunit;
using static IntelligenceX.Ledger.Tests.CoordinationLifecycleTests;

namespace IntelligenceX.Ledger.Tests;

public sealed class ApprovedRetirementTests {
    [Fact]
    public async Task LegacyApprovalUsesOriginalJournalTimeAndPreservesRetryProgress() {
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("approved-retirement"));
        try {
            var database = Path.Combine(root.FullName, "state.sqlite");
            using (var store = new CoordinationStore(database, Policy)) {
                await store.InitializeAsync();
                await store.ExecuteAsync((engine, state) => {
                    Initialize(engine, state);
                    var binding = Finish(engine, state);
                    foreach (var stage in new[] { "processes-released", "descendants-resolved", "archived" })
                        engine.Retire(new(binding, stage, stage), HelperHost);
                    state.Retirements["help"] = engine.RequestWorkspaceRemoval("help", Requester) with { ApprovedAtUtc = null };
                    return true;
                }, Now);
            }
            using var restarted = new CoordinationStore(database, Policy);
            await restarted.InitializeAsync();
            for (int attempt = 1; attempt <= 2; attempt++) {
                var job = await restarted.ExecuteAsync((engine, state) => {
                    var current = state.Retirements["help"];
                    var claim = engine.Retire(new(current.Binding, "deleting", "manifest", ExpectedRevision: current.Revision), HelperHost);
                    Assert.Equal("deleting", claim.DeletionStatus);
                    return engine.Retire(new(current.Binding, "waiting", "locked",
                        WaitingOn: "workspace-removal-blocked", ExpectedRevision: claim.Revision), HelperHost);
                }, Now.AddMinutes(attempt));
                Assert.Equal(Now, job.ApprovedAtUtc);
                Assert.Equal("blocked", job.DeletionStatus);
                Assert.Equal(attempt, job.ConsecutiveHolds);
            }
        } finally { root.Delete(true); }
    }

    [Fact]
    public void RepeatedHoldsSurviveRestartsAndOnlyFreshReviewExtendsApproval() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var binding = Finish(engine, state);
        CoordinationRetirement Wait(string reason) =>
            engine.Retire(new(binding, "waiting", "hold", WaitingOn: reason), HelperHost);
        Assert.True(Wait("workspace-content-review").RequiresReview);
        var approved = engine.RequestWorkspaceRemoval("help", Requester);
        Assert.Equal("approved", approved.DeletionStatus);
        Assert.Null(approved.NextRetryUtc);
        var time = Now;
        foreach (var seconds in new[] { 30, 120, 600, 1800, 3600, 3600 }) {
            engine = new(state, time);
            var held = Wait("archive-checkpoint-changed");
            Assert.Equal("reconciling", held.DeletionStatus);
            Assert.Equal(time, held.LastAttemptUtc);
            time = time.AddSeconds(seconds);
            Assert.Equal(time, held.NextRetryUtc);
        }
        var changed = Wait("workspace-changed-after-approval");
        Assert.True(changed.RequiresReview);
        Assert.Equal(1, changed.ConsecutiveHolds);
        Assert.Same(changed, engine.RequestWorkspaceRemoval("help", Requester));
        Assert.Throws<CoordinationConflictException>(() => engine.RequestWorkspaceRemoval("help", Requester, approved.Revision));
        var fresh = engine.RequestWorkspaceRemoval("help", Requester, changed.Revision);
        Assert.True(fresh.ApprovedAtUtc > approved.ApprovedAtUtc);
        Assert.Null(fresh.NextRetryUtc);
        Assert.Throws<CoordinationConflictException>(() =>
            engine.Retire(new(binding, "deleting", "claim", ExpectedRevision: fresh.Revision), HelperHost));
        Clean(engine, binding);
        Assert.Equal("deleted", state.Retirements["help"].DeletionStatus);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task JournalDatesAnUncertainNoticeWithoutSettlingIt(int generation, bool queued) {
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("notice-history"));
        var thread = Guid.NewGuid();
        try {
            using var store = new CoordinationStore(Path.Combine(root.FullName, "state.sqlite"), Policy);
            await store.InitializeAsync();
            var notice = await store.ExecuteAsync((engine, state) => {
                Initialize(engine, state);
                Finish(engine, state);
                var work = state.Work["help"];
                state.Work["help"] = work with { Request = work.Request with {
                    ReturnTo = work.Request.ReturnTo! with { Provider = "codex", SessionId = thread.ToString() } } };
                state.Questions["help#1"] = new("help", generation, 1, "notice", "status", Now.AddMinutes(-1));
                engine.RecordQuestionDelivery("help", 1, new("question", "attempt", "sending"), SourceHost);
                return engine.RecordQuestionDelivery("help", 1, new("question", "attempt", "uncertain", "queued"), SourceHost);
            }, Now);
            if (queued) {
                await store.ExecuteAsync((engine, _) => engine.RecordQuestionPickup("help", 1, new("attempt"), SourceHost),
                    Now.AddMinutes(2));
                var held = await store.CodexArchiveGuardAsync(SourceHost, thread, default);
                Assert.True(held.Pending);
                Assert.True(held.BlocksApprovedRemoval(Now.AddSeconds(1)));
                Assert.True(held.BlocksApprovedRemoval(Now.AddDays(1)));
                return;
            }
            var guard = await store.CodexArchiveGuardAsync(SourceHost, thread, default);
            Assert.True(guard.Pending);
            Assert.True(guard.BlocksApprovedRemoval(Now));
            Assert.False(guard.BlocksApprovedRemoval(Now.AddSeconds(1)));
            Assert.Equal(notice, await store.ReadAsync(state => state.Questions["help#1"]));
            await store.ExecuteAsync((engine, state) => {
                state.Questions["help#2"] = new("help", 1, 2, "notice", "next", Now.AddMinutes(1));
                return engine.RecordQuestionDelivery("help", 2, new("question", "new", "sending"), SourceHost);
            }, Now.AddMinutes(1));
            Assert.True((await store.CodexArchiveGuardAsync(SourceHost, thread, default)).BlocksApprovedRemoval(Now.AddDays(1)));
        } finally { root.Delete(true); }
    }

    [Fact]
    public void MissingOrMismatchedNoticeEvidenceCannotClearAnInputHold() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var binding = Finish(engine, state);
        var thread = Guid.NewGuid();
        var work = state.Work["help"];
        state.Work["help"] = work with { Request = work.Request with {
            ReturnTo = work.Request.ReturnTo! with { Provider = "codex", SessionId = thread.ToString() } } };
        state.Questions["help#1"] = new("help", 1, 1, "notice", "status", Now,
            Delivery: new("attempt", "uncertain", SourceHost.Id, "queued"));
        var receipt = new CoordinationChange(1, "help", "question-uncertain", Now, SourceHost.Id, 1, "queued");
        foreach (var other in new[] { receipt with { Principal = "other" }, receipt with { AtUtc = Now.AddMinutes(-1) },
            receipt with { Generation = 0 }, receipt with { EvidenceRef = "other" } }) {
            var guard = CoordinationEngine.CodexArchiveGuardFor(state, SourceHost, thread, new[] { other }.ToLookup(c => c.RequestId));
            Assert.True(guard.BlocksApprovedRemoval(Now.AddDays(1)));
        }
        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, SourceHost, thread).BlocksApprovedRemoval(Now.AddDays(1)));
        state.Questions["help#2"] = new("help", 1, 2, "notice", "status", Now,
            Delivery: new("second", "uncertain", SourceHost.Id, "queued"));
        var single = new[] { receipt }.ToLookup(c => c.RequestId);
        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, SourceHost, thread, single).BlocksApprovedRemoval(Now.AddDays(1)));
        engine.RequestWorkspaceRemoval("help", Requester);
        engine.Retire(new(binding, "archived", "archive"), HelperHost);
        var job = engine.Retire(new(binding, "waiting", "helper-input-pending-old", WaitingOn: AgentService.HelperInputPending), HelperHost);
        Assert.False(AgentService.RetirementDeferred(job, Now));
        job = engine.Retire(new(binding, "waiting", "input-including-notices-new", WaitingOn: AgentService.HelperInputPending), HelperHost);
        Assert.True(AgentService.RetirementDeferred(job, Now));
    }

    [Fact]
    public void OnlyPriorUncertainResultsAreIndependentOfApprovedRemoval() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Finish(engine, state);
        var thread = Guid.NewGuid();
        var result = state.ResultOutbox["help"];
        var uncertain = result with { ReturnTo = result.ReturnTo with { SessionId = thread.ToString(), Provider = "codex" },
            State = "uncertain", SendingAtUtc = Now, AttemptId = "send" };
        state.ResultOutbox["help"] = uncertain;
        CodexArchiveGuard Guard() => CoordinationEngine.CodexArchiveGuardFor(state, SourceHost, thread);
        var guard = Guard();
        Assert.True(guard.Pending);
        Assert.True(guard.BlocksApprovedRemoval(Now));
        var approved = Now.AddMinutes(1);
        Assert.False(AgentService.Combine(guard, new(false)).BlocksApprovedRemoval(approved));
        Assert.True(AgentService.Combine(guard, new(true)).BlocksApprovedRemoval(approved));
        Assert.True(AgentService.Combine(new(true) { UncertainResultsThroughUtc = approved }, guard).BlocksApprovedRemoval(approved));
        Assert.Same(uncertain, state.ResultOutbox["help"]);
        foreach (var unsafeResult in new[] { uncertain with { State = "sending" }, uncertain with { SendingAtUtc = null },
            uncertain with { HeldOn = "owner" }, uncertain with { Generation = 17 }, uncertain with { AttemptId = null } }) {
            state.ResultOutbox["help"] = unsafeResult;
            Assert.True(Guard().BlocksApprovedRemoval(approved));
        }
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("interrupted")]
    [InlineData("failed")]
    public async Task ReconcileOnlyAnExistingStableArchiveWithNoOtherCheckoutUser(string status) {
        var id = Guid.NewGuid();
        var checkout = Path.GetTempPath();
        var moved = false;
        var live = false;
        var changed = false;
        var count = 0;
        var queue = "archived";
        Task<JsonElement> Request(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            if (method == "thread/list") {
                var archived = parameters!["archived"]!.GetValue<bool>();
                object[] data = !archived && !live ? [] : [new { id = archived ? id : Guid.NewGuid(),
                    cwd = moved ? Path.Combine(checkout, "other") : checkout, status = new { type = "notLoaded" } }];
                return Task.FromResult(JsonSerializer.SerializeToElement(new { data, nextCursor = (string?)null }));
            }
            if (method == "thread/queue/list") {
                if (queue == "archived") throw new CodexRpcException($"session {id} is archived", -32600);
                return Task.FromResult(JsonSerializer.SerializeToElement(new { data = new[] { new { id = "pending" } }, nextCursor = (string?)null }));
            }
            Assert.Equal("thread/turns/list", method);
            Assert.Equal("notLoaded", parameters!["itemsView"]!.GetValue<string>());
            var latest = changed && ++count > 1 ? "newer" : "later";
            return Task.FromResult(JsonSerializer.SerializeToElement(new { data = new[] { new { id = latest, status, completedAt = 123 } } }));
        }
        Task<string?> Recover(long approved = 124) => CodexRunner.ApprovedArchiveAsync(Request, id, checkout,
            "original", DateTimeOffset.FromUnixTimeSeconds(approved), default);
        Assert.Equal("later", await Recover());
        await Assert.ThrowsAsync<InvalidDataException>(() => Recover(123));
        queue = "pending";
        await Assert.ThrowsAsync<InvalidDataException>(() => Recover());
        queue = "archived";
        live = true;
        Assert.Null(await Recover());
        live = false;
        moved = true;
        Assert.Null(await Recover());
        moved = false;
        changed = true;
        Assert.Null(await Recover());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApprovedTreeIncludesDirtyCheckoutsAndMarkerOnlyWorkspaces(bool content) {
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("approved-retirement"));
        try {
            var (path, binding) = Create(root);
            var outside = Path.Combine(root.FullName, "outside");
            File.WriteAllText(outside, "keep");
            if (content) {
                Directory.CreateDirectory(Path.Combine(path, ".git"));
                var file = Path.Combine(path, "unpublished");
                File.WriteAllText(file, "discard");
                File.SetAttributes(file, FileAttributes.ReadOnly);
                if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(path, "link"), outside);
            }
            var tree = AgentService.InspectApprovedWorkspace(path, binding, DateTimeOffset.UtcNow.AddMinutes(1), default);
            Assert.True(AgentService.WorkspacePresent(path));
            AgentService.RemoveApprovedWorkspace(path, binding, tree, default);
            Assert.False(AgentService.WorkspacePresent(path));
            Assert.Equal("keep", File.ReadAllText(outside));
        } finally { root.Delete(true); }
    }

    [Fact]
    public void OnlyTheStoppedClaudeOwnersOldOpenTurnCanBeIgnored() {
        var path = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var owner = new RunRecord { Workspace = path, RequestId = "task", Generation = 1, GrantId = "grant",
            ThreadId = "owner", Phase = "done", Bound = true };
        var session = new AgentSessionState { Id = "owner", WorkingDirectory = path,
            LastActivityAtUtc = Now.AddMinutes(-1), LastTurnOutcome = AgentTurnOutcome.Incomplete };
        Assert.False(DeferredCodexArchive.ClaudeSessionHolds(session, path, owner, Now));
        foreach (var active in new[] { AgentWorkState.Running, AgentWorkState.WaitingOnPerson }) {
            var resumed = session with { State = active };
            Assert.True(DeferredCodexArchive.ClaudeSessionHolds(resumed, path, owner, Now));
            Assert.True(DeferredCodexArchive.ClaudeSessionHolds(resumed, path, owner with {
                ProcessId = Environment.ProcessId, ProcessStartedUtc = DateTimeOffset.UnixEpoch }, Now));
        }
        Assert.True(DeferredCodexArchive.ClaudeSessionHolds(session with { Id = "other" }, path, owner, Now));
        Assert.True(DeferredCodexArchive.ClaudeSessionHolds(session with { LastActivityAtUtc = Now }, path, owner, Now));
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.True(DeferredCodexArchive.ClaudeSessionHolds(session, path, owner with {
            ProcessId = process.Id, ProcessStartedUtc = process.StartTime.ToUniversalTime() }, Now));
    }

    [Fact]
    public async Task ApprovedUnixEntriesIncludeNamedPipesSocketsAndExistingClaims() {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("approved-retirement"));
        try {
            var (path, binding) = Create(root);
            File.WriteAllText(Path.Combine(path, "again"), "recreated");
            var claim = OwnedDirectoryRemoval.TemporaryTree.WorkspaceEntryClaim("again");
            File.WriteAllText(Path.Combine(path, claim), "prior");
            File.WriteAllText(Path.Combine(path, OwnedDirectoryRemoval.TemporaryTree.WorkspaceEntryClaim(claim)), "earlier");
            using var pipe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mkfifo", "pipe") { WorkingDirectory = path })!;
            await pipe.WaitForExitAsync();
            Assert.Equal(0, pipe.ExitCode);
            if (File.Exists("/usr/bin/python3")) {
                using var socket = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/python3") {
                    WorkingDirectory = path, ArgumentList = { "-I", "-c", "import socket; socket.socket(socket.AF_UNIX).bind('endpoint')" }
                })!;
                await socket.WaitForExitAsync();
                Assert.Equal(0, socket.ExitCode);
            }
            var tree = AgentService.InspectApprovedWorkspace(path, binding, DateTimeOffset.UtcNow.AddMinutes(1), default);
            AgentService.RemoveApprovedWorkspace(path, binding, tree, default);
            Assert.False(AgentService.WorkspacePresent(path));
        } finally { root.Delete(true); }
    }

    [Fact]
    public void InterruptedRemovalAcceptsOnlyTheOriginalRemainingEntries() {
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("approved-retirement"));
        try {
            var (path, binding) = Create(root);
            var first = Path.Combine(path, "first");
            File.WriteAllText(first, "discard");
            File.WriteAllText(Path.Combine(path, "second"), "discard");
            var approval = DateTimeOffset.UtcNow.AddSeconds(5);
            var tree = AgentService.InspectApprovedWorkspace(path, binding, approval, default);
            var original = tree.Manifest().Split('\n').ToHashSet(StringComparer.Ordinal);
            if (OperatingSystem.IsWindows()) File.Delete(first);
            else File.Move(first, Path.Combine(path, OwnedDirectoryRemoval.TemporaryTree.WorkspaceEntryClaim("first")));
            Directory.SetLastWriteTimeUtc(path, approval.UtcDateTime.AddSeconds(1));
            File.WriteAllText(Path.Combine(path, "new"), "keep");
            Assert.Throws<InvalidDataException>(() => AgentService.InspectApprovedWorkspace(path, binding, approval, default, original));
            File.Delete(Path.Combine(path, "new"));
            var retry = AgentService.InspectApprovedWorkspace(path, binding, approval, default, original);
            AgentService.RemoveApprovedWorkspace(path, binding, retry, default);
            Assert.False(AgentService.WorkspacePresent(path));
        } finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumeUnixRootAfterFinalMarkerRemovalOnlyWithOriginalIdentity(bool lateFile) {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("approved-retirement"));
        try {
            var (path, binding) = Create(root);
            var approval = DateTimeOffset.UtcNow.AddMinutes(1);
            var initial = AgentService.InspectApprovedWorkspace(path, binding, approval, default);
            var original = initial.Manifest().Split('\n').ToHashSet(StringComparer.Ordinal);
            var claimed = path + OwnedDirectoryRemoval.WorkspaceClaim;
            Directory.Move(path, claimed);
            File.Delete(Path.Combine(claimed, AgentService.WorkspaceMarker));
            Assert.Throws<InvalidDataException>(() => AgentService.InspectApprovedWorkspace(claimed, binding, approval, default));
            if (lateFile) {
                var added = Path.Combine(claimed, "new");
                File.WriteAllText(added, "preserve");
                Assert.Equal("workspace-changed-after-approval", Assert.Throws<InvalidDataException>(() =>
                    AgentService.InspectApprovedWorkspace(claimed, binding, approval, default, original)).Message);
                Assert.Throws<InvalidDataException>(() =>
                    AgentService.InspectApprovedWorkspace(claimed, binding, approval, default, reviewedRoot: "other"));
                Assert.True(File.Exists(added));
            }
            var retry = lateFile ?
                AgentService.InspectApprovedWorkspace(claimed, binding, approval.AddMinutes(1), default, reviewedRoot: initial.RootFingerprint) :
                AgentService.InspectApprovedWorkspace(claimed, binding, approval, default, original);
            Assert.Equal(initial.RootFingerprint, retry.RootFingerprint);
            AgentService.RemoveApprovedWorkspace(claimed, binding, retry, default);
            Assert.False(AgentService.WorkspacePresent(claimed));
        } finally { root.Delete(true); }
    }

    [Fact]
    public void RefuseChangedFilesAndMissingOrForeignMarkers() {
        var root = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("approved-retirement"));
        try {
            var (path, binding) = Create(root);
            var file = Path.Combine(path, "work");
            File.WriteAllText(file, "keep");
            var approval = DateTimeOffset.UtcNow.AddMinutes(1);
            File.SetLastWriteTimeUtc(file, approval.UtcDateTime.AddMinutes(1));
            Assert.Throws<InvalidDataException>(() => AgentService.InspectApprovedWorkspace(path, binding, approval, default));
            File.SetLastWriteTimeUtc(file, approval.UtcDateTime.AddMinutes(-1));
            var tree = AgentService.InspectApprovedWorkspace(path, binding, approval, default);
            File.AppendAllText(file, " this");
            Assert.Throws<InvalidDataException>(() => AgentService.RemoveApprovedWorkspace(path, binding, tree, default));
            Assert.Throws<InvalidDataException>(() => AgentService.InspectApprovedWorkspace(path, binding with { GrantId = "other" }, approval, default));
            File.Delete(Path.Combine(path, AgentService.WorkspaceMarker));
            Assert.Throws<InvalidDataException>(() => AgentService.InspectApprovedWorkspace(path, binding, approval, default));
            Assert.Equal("keep this", File.ReadAllText(file));
        } finally { root.Delete(true); }
    }

    private static (string Path, CoordinationSessionBinding Binding) Create(DirectoryInfo root) {
        var state = CreateState();
        var binding = Finish(new(state, Now), state);
        var path = Path.Combine(root.FullName, AgentService.WorkspaceName(binding.RequestId, binding.Generation));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, AgentService.WorkspaceMarker), JsonSerializer.Serialize(new {
            requestId = binding.RequestId, generation = binding.Generation, grantId = binding.GrantId }));
        return (path, binding);
    }
}
