using System.Text.Json;
using System.Text.Json.Nodes;
using DBAClientX;
using IntelligenceX.Codex;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class ArchiveCleanupTests : IDisposable {
    private readonly string _root = LedgerTestPaths.NewDirectory("archive-cleanup");
    private static readonly DateTimeOffset ReadyAt = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly SessionArchiveCache _archives = new();

    static ArchiveCleanupTests() => ArchiveCheckout.GitTimeout = LedgerTestLimits.Hang;

    [Fact]
    public void ReporterWaitsForMatchingArchiveThenObservesNativeRemovalWithoutTouchingTargets() {
        var local = NewChat();
        var scratch = CreateDirectory("scratch");
        var sentinel = Path.Combine(scratch, "keep.txt");
        File.WriteAllText(sentinel, "owned scratch");
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        var native = OperatingSystem.IsWindows()
            ? local with { WorkingDirectory = @"\\?\" + local.WorkingDirectory }
            : local;
        store.Register(id, native, local.WorkingDirectory, [scratch], ReadyAt);
        Assert.Null(store.Read(id).Receipt);

        var unrelated = local with { SourceRootId = "other-profile", IsArchived = true };
        Capture(store, unrelated, ReadyAt.AddSeconds(1));
        Assert.Equal("archive-state-unavailable", store.Read(id).Receipt!.State);

        Capture(store, local, ReadyAt.AddSeconds(2));
        Assert.Equal("waiting-for-archive", store.Read(id).Receipt!.State);

        var archived = local with { IsArchived = true };
        var archiveSeen = ReadyAt.AddSeconds(3);
        Capture(store, archived, archiveSeen);
        var retained = store.Read(id).Receipt!;
        Assert.Equal("retained", retained.State);
        Assert.Equal(archiveSeen, retained.ArchiveObservedAtUtc);
        Assert.All(retained.Paths, path => Assert.Equal("directory-present", path.State));
        Assert.Equal("owned scratch", File.ReadAllText(sentinel));

        File.Delete(Path.Combine(local.WorkingDirectory!, ".git"));
        Directory.Delete(local.WorkingDirectory!);
        Capture(store, archived, ReadyAt.AddSeconds(4));
        Assert.Collection(store.Read(id).Receipt!.Paths,
            worktree => Assert.Equal(new ArchiveCleanupPath(local.WorkingDirectory!, "absent"), worktree),
            folder => Assert.Equal(new ArchiveCleanupPath(scratch, "directory-present"), folder));

        File.Delete(sentinel);
        Directory.Delete(scratch);
        Capture(store, archived, ReadyAt.AddSeconds(5));
        var verified = store.Read(id).Receipt!;
        Assert.Equal("verified-absent", verified.State);
        Assert.Equal(archiveSeen, verified.ArchiveObservedAtUtc);
    }

    [Fact]
    public void OpenTurnHoldsAnArchiveAndReopeningExpiresTheRegistration() {
        var local = NewChat();
        var scratch = CreateDirectory("scratch");
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        store.Register(id, local, null, [scratch], ReadyAt);

        var archivedOpen = local with { IsArchived = true, TurnOpen = true };
        Capture(store, archivedOpen, ReadyAt.AddSeconds(1));
        var firstArchive = store.Read(id).Receipt!;
        Assert.Equal("chat-binding-unconfirmed", firstArchive.State);
        Assert.Empty(firstArchive.Paths);

        Capture(store, local, ReadyAt.AddSeconds(2));
        Capture(store, local with { IsArchived = true }, ReadyAt.AddSeconds(3));
        var reopened = store.Read(id).Receipt!;
        Assert.Equal("reopened", reopened.State);
        Assert.Equal(firstArchive.ArchiveObservedAtUtc, reopened.ArchiveObservedAtUtc);
        Assert.Empty(reopened.Paths);
        Assert.True(Directory.Exists(scratch));
    }

    [Fact]
    public void RegistrationRejectsActiveCheckoutContentAndPreservesTheFirstRegistration() {
        var local = NewChat();
        var scratch = CreateDirectory("scratch");
        var child = Directory.CreateDirectory(Path.Combine(local.WorkingDirectory!, "child")).FullName;
        var store = NewStore();
        var id = Guid.Parse(local.Id);

        Assert.Throws<InvalidDataException>(() => store.Register(id, local, null, [child], ReadyAt));
        var parent = Path.GetDirectoryName(local.WorkingDirectory!)!;
        var caseAlias = Path.Combine(parent, Path.GetFileName(local.WorkingDirectory!).ToUpperInvariant(), "child");
        if (Directory.Exists(caseAlias))
            Assert.Throws<InvalidDataException>(() => store.Register(id, local, null, [caseAlias], ReadyAt));
        Assert.Throws<InvalidDataException>(() => store.Register(id, local, scratch, [], ReadyAt));
        Assert.Throws<InvalidDataException>(() => store.Register(id, local with { IsArchived = true }, null, [scratch], ReadyAt));
        Assert.Throws<InvalidDataException>(() => store.Register(id, local with { SessionSource = "cli" }, null, [scratch], ReadyAt));
        Assert.Throws<InvalidDataException>(() => store.Register(id, local with { SessionSource = null }, null, [scratch], ReadyAt));
        Assert.Null(store.Read(id).Registration);

        store.Register(id, local, null, [scratch], ReadyAt);
        Assert.Throws<IOException>(() => store.Register(id, local, local.WorkingDirectory, [], ReadyAt.AddSeconds(1)));
        var registration = store.Read(id).Registration!;
        Assert.Null(registration.Worktree);
        Assert.Equal(scratch, Assert.Single(registration.Scratch));
    }

    [Theory]
    [InlineData(false, "desktop", "user", "waiting-for-new-archive")]
    [InlineData(true, "subagent", "user", "chat-binding-unconfirmed")]
    [InlineData(true, "vscode", "automation", "chat-binding-unconfirmed")]
    [InlineData(true, "vscode", null, "chat-binding-unconfirmed")]
    public void StaleArchiveAndNonHumanSessionsCannotReconcilePaths(bool newArchive, string origin, string? threadSource, string expected) {
        var local = NewChat();
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        store.Register(id, local, local.WorkingDirectory, [], ReadyAt);
        Capture(store, local with { IsArchived = true, SessionSource = origin, ThreadSource = threadSource },
            newArchive ? ReadyAt.AddSeconds(1) : ReadyAt.AddSeconds(-1));
        var receipt = store.Read(id).Receipt!;
        Assert.Equal(expected, receipt.State);
        Assert.Empty(receipt.Paths);
    }

    [Fact]
    public void LinkedWorkspaceCannotRegisterScratchInsideTheRealCheckout() {
        var local = NewChat();
        var child = Directory.CreateDirectory(Path.Combine(local.WorkingDirectory!, "child")).FullName;
        var link = Path.Combine(_root, "workspace-alias");
        try { Directory.CreateSymbolicLink(link, local.WorkingDirectory!); }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException) { return; }
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        var rejected = Assert.Throws<InvalidDataException>(() =>
            store.Register(id, local with { WorkingDirectory = link }, null, [child], ReadyAt));
        Assert.Contains("linked path components", rejected.Message, StringComparison.Ordinal);
        Assert.Null(store.Read(id).Registration);
    }

    [Fact]
    public void OldTurnWorkspaceCannotOverrideTheNativeArchivedWorkspace() {
        var local = NewChat();
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        store.Register(id, local, local.WorkingDirectory, [], ReadyAt);
        var archivedAt = ReadyAt.AddSeconds(1);
        _archives.Observe([local with { IsArchived = true, WorkingDirectory = CreateDirectory("other-workspace") }], archivedAt);
        store.Observe([local with { IsArchived = true }], _archives, archivedAt, archivedAt);
        var receipt = store.Read(id).Receipt!;
        Assert.Equal("chat-binding-unconfirmed", receipt.State);
        Assert.Empty(receipt.Paths);
    }

    [Fact]
    public void NewArchiveCannotUseTurnStateFromBeforeItsMetadataRead() {
        var local = NewChat();
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        store.Register(id, local, local.WorkingDirectory, [], ReadyAt);
        var archived = local with { IsArchived = true };
        var archivedAt = ReadyAt.AddSeconds(2);
        _archives.Observe([archived], archivedAt);

        store.Observe([archived], _archives, archivedAt, ReadyAt.AddSeconds(1));
        Assert.Null(store.Read(id).Receipt);

        store.Observe([archived with { TurnOpen = true }], _archives, archivedAt, archivedAt);
        var receipt = store.Read(id).Receipt!;
        Assert.Equal("chat-binding-unconfirmed", receipt.State);
        Assert.Empty(receipt.Paths);
    }

    [Fact]
    public void MatchingArchiveDoesNotResolveAnAmbiguousChat() {
        var local = NewChat();
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        store.Register(id, local, local.WorkingDirectory, [], ReadyAt);
        var archivedAt = ReadyAt.AddSeconds(1);
        var archived = local with { IsArchived = true };
        _archives.Observe([archived], archivedAt);
        store.Observe([archived, archived with { WorkingDirectory = CreateDirectory("other-workspace") }], _archives, archivedAt, archivedAt);
        var receipt = store.Read(id).Receipt!;
        Assert.Equal("archive-state-unavailable", receipt.State);
        Assert.Empty(receipt.Paths);
    }

    [Fact]
    public async Task RelocatedRolloutWaitsForAnExplicitDesktopArchiveFlag() {
        var local = NewChat();
        var id = Guid.Parse(local.Id);
        var source = new SourceRootRecord("desktop-fixture", "codex", UsageSourceKind.LocalLogs, CreateDirectory("codex"));
        var sessions = Directory.CreateDirectory(Path.Combine(source.Path, "sessions")).FullName;
        var archived = Directory.CreateDirectory(Path.Combine(source.Path, "archived_sessions")).FullName;
        var filename = $"rollout-2030-01-01T00-00-00-{id:D}.jsonl";
        var rollout = Path.Combine(sessions, filename);
        var events = new object[] {
            new { timestamp = ReadyAt.AddSeconds(-3), type = "session_meta", payload = new { id, cwd = local.WorkingDirectory, source = "desktop", thread_source = "user" } },
            new { timestamp = ReadyAt.AddSeconds(-2), type = "event_msg", payload = new { type = "task_started", turn_id = "turn" } },
            new { timestamp = ReadyAt.AddSeconds(-1), type = "event_msg", payload = new { type = "task_completed", turn_id = "turn" } }
        };
        await File.WriteAllLinesAsync(rollout, events.Select(entry => JsonSerializer.Serialize(entry)));
        var databasePath = Path.Combine(source.Path, "state_5.sqlite");
        using var database = new SQLite();
        await using (var writer = await database.OpenSessionAsync(databasePath)) {
            await writer.ExecuteNonQueryAsync("CREATE TABLE threads(id TEXT PRIMARY KEY, cwd TEXT, archived INTEGER, thread_source TEXT, source TEXT)");
            await writer.ExecuteNonQueryAsync("INSERT INTO threads VALUES (@id, @cwd, 0, 'user', 'desktop')",
                new Dictionary<string, object?> { ["id"] = local.Id, ["cwd"] = local.WorkingDirectory });
        }

        var store = NewStore();
        var scratch = CreateDirectory("scratch");
        var initialMetadata = await CodexAgentSessionMetadataReader.ReadAsync(source);
        store.Register(id, Assert.Single(initialMetadata), null, [scratch], ReadyAt);
        File.Move(rollout, Path.Combine(archived, filename));

        async Task ObserveAsync(DateTimeOffset now) {
            var metadata = await CodexAgentSessionMetadataReader.ReadAsync(source);
            _archives.Observe(metadata, now);
            var snapshot = LocalAgentWorkStateService.ReadLocal([source], nowUtc: now, codexMetadata: metadata,
                options: new AgentWorkOptions { ActiveWithin = null });
            store.Observe(snapshot.Sessions, _archives, now, now);
        }

        await ObserveAsync(ReadyAt.AddSeconds(1));
        Assert.Equal("waiting-for-archive", store.Read(id).Receipt!.State);
        await using (var writer = await database.OpenSessionAsync(databasePath)) {
            await writer.ExecuteNonQueryAsync("UPDATE threads SET archived = 1 WHERE id = @id",
                new Dictionary<string, object?> { ["id"] = local.Id });
        }
        var archiveObservedAt = ReadyAt.AddSeconds(2);
        await ObserveAsync(archiveObservedAt);
        var receipt = store.Read(id).Receipt!;
        Assert.Equal("retained", receipt.State);
        Assert.Equal(archiveObservedAt, receipt.ArchiveObservedAtUtc);
        Assert.Equal(new ArchiveCleanupPath(scratch, "directory-present"), Assert.Single(receipt.Paths));
        Assert.True(Directory.Exists(scratch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopenRemainsTerminalWhenReceiptWritesFail(bool failFirstArchiveWrite) {
        var local = NewChat();
        var archived = local with { IsArchived = true };
        var blockReceipt = false;
        var store = NewStore((path, receipt) => {
            if (blockReceipt) throw new IOException("Simulated receipt write failure");
            LocalFiles.WriteAtomic(path, receipt);
        });
        var id = Guid.Parse(local.Id);
        store.Register(id, local, local.WorkingDirectory, [], ReadyAt);
        blockReceipt = failFirstArchiveWrite;
        Capture(store, archived, ReadyAt.AddSeconds(1));
        var persistedArchive = failFirstArchiveWrite ? null : "retained";
        Assert.Equal(persistedArchive, store.Read(id).Receipt?.State);

        blockReceipt = true;
        var reopenedAt = ReadyAt.AddSeconds(2);
        Capture(store, local, reopenedAt);
        Assert.Equal(persistedArchive, store.Read(id).Receipt?.State);

        blockReceipt = false;
        Capture(store, archived, ReadyAt.AddSeconds(3));
        var receipt = store.Read(id).Receipt!;
        Assert.Equal("reopened", receipt.State);
        Assert.Equal(reopenedAt, receipt.ObservedAtUtc);
        Assert.Empty(receipt.Paths);

        Capture(store, archived, ReadyAt.AddSeconds(4));
        Assert.Equal(reopenedAt, store.Read(id).Receipt!.ObservedAtUtc);
        Assert.True(Directory.Exists(local.WorkingDirectory));
    }

    [Fact]
    public void FreshNativeReadConfirmsANewlyRegisteredArchiveEvenWhenTheReporterMissedReopening() {
        var local = NewChat();
        var archived = local with { IsArchived = true };
        var store = NewStore();
        var id = Guid.Parse(local.Id);
        _archives.Observe([archived], ReadyAt.AddSeconds(-2));
        store.Register(id, local, local.WorkingDirectory, [], ReadyAt);

        // A metadata read spanning registration could have saved an obsolete archive flag.
        _archives.Observe([archived], ReadyAt.AddSeconds(1), readStartedAtUtc: ReadyAt.AddSeconds(-1));
        store.Observe([archived], _archives, ReadyAt.AddSeconds(1), ReadyAt.AddSeconds(1));
        var held = store.Read(id).Receipt!;
        Assert.Equal("waiting-for-new-archive", held.State);
        Assert.Empty(held.Paths);

        var freshRead = ReadyAt.AddSeconds(2);
        _archives.Observe([archived], freshRead.AddSeconds(1), readStartedAtUtc: freshRead);
        store.Observe([archived], _archives, freshRead.AddSeconds(1), freshRead.AddSeconds(1));
        var receipt = store.Read(id).Receipt!;
        Assert.Equal("retained", receipt.State);
        Assert.Equal(freshRead, receipt.ArchiveObservedAtUtc);

        Capture(store, archived, ReadyAt.AddSeconds(4));
        Assert.Equal(freshRead, store.Read(id).Receipt!.ArchiveObservedAtUtc);
        Assert.Equal(ReadyAt.AddSeconds(-2), _archives.For(archived)!.ObservedAtUtc);
    }

    [Theory]
    [InlineData("automation")]
    [InlineData(null)]
    public void RegistrationRequiresEvidenceOfAManuallyStartedChat(string? threadSource) {
        var desktop = NewChat() with { SessionSource = "vscode", ThreadSource = threadSource };
        var store = NewStore();
        var id = Guid.Parse(desktop.Id);
        Assert.Throws<InvalidDataException>(() => store.Register(id, desktop, desktop.WorkingDirectory, [], ReadyAt));
        Assert.Null(store.Read(id).Registration);
    }

    [Fact]
    public async Task DeferredArchiveRetainsWriterHoldAndUncertainAttemptAcrossRestarts() {
        var local = NewChat() with { WorkingDirectory = CreateDirectory("non-repository") };
        var id = Guid.Parse(local.Id);
        var store = new DeferredArchiveStore(Settings());
        var job = await store.EnqueueAsync(id, local, "completed-turn", null, [], CancellationToken.None);

        await store.SweepAsync((_, attempt) => {
            attempt.RecordSending();
            return Task.FromResult("waiting-for-writer");
        }, ReadyAt, CancellationToken.None);
        var restored = new DeferredArchiveStore(Settings());
        var held = await restored.EnqueueAsync(id, local, "completed-turn", null, [], CancellationToken.None);
        Assert.Equal(job.RequestId, held.RequestId);
        Assert.Equal("waiting-for-writer", held.State);
        await restored.SweepAsync((_, attempt) => {
            attempt.RecordSending();
            throw new IOException("Connection lost after request");
        }, ReadyAt.AddMinutes(1), CancellationToken.None);

        var restarted = new DeferredArchiveStore(Settings());
        Assert.Throws<InvalidDataException>(() => restarted.Cancel(id, job.RequestId));
        var unavailableSource = new DeferredCodexArchive("unused", (_, _) => Task.FromResult(false), (_, _) => false);
        await restarted.SweepAsync(unavailableSource.ProcessAsync, ReadyAt.AddMinutes(2), CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => restarted.Cancel(id, job.RequestId));
        await restarted.SweepAsync((pending, _) => {
            Assert.True(pending.MayHaveSent);
            Assert.Equal("archive-unconfirmed", pending.State);
            Assert.Equal(job.RequestId, pending.RequestId);
            return Task.FromResult("archived");
        }, ReadyAt.AddMinutes(3), CancellationToken.None);
        var receipt = JsonSerializer.SerializeToElement(restarted.Status(id), LedgerJson.Options).GetProperty("request");
        Assert.Equal("archived", receipt.GetProperty("state").GetString());
        Assert.Equal(job.RequestId, receipt.GetProperty("requestId").GetGuid());
        Assert.Equal(JsonValueKind.String, receipt.GetProperty("archivedAtUtc").ValueKind);
    }

    [Fact]
    public async Task NativeAttachmentOwnershipMatchesTheExactCheckoutAcrossPages() {
        var target = CreateDirectory("target-checkout");
        var unrelated = CreateDirectory("unrelated-checkout");
        var owner = Guid.NewGuid();
        var attempt = new DeferredArchiveAttempt(CancellationToken.None, () => { }, () => { });
        Task<JsonElement> Request(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) {
            Assert.Equal("thread/attachment/list", method);
            Assert.Equal(owner.ToString("D"), parameters!["threadId"]!.GetValue<string>());
            var isFirst = parameters["cursor"] is null;
            var result = new {
                data = new[] { new { attachmentType = "worktree", identityKey = isFirst ? unrelated : target,
                    payload = new { managed = isFirst } } },
                nextCursor = isFirst ? "next-page" : null
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result, LedgerJson.Options));
        }

        Assert.False(await DeferredCodexArchive.HasNativeWorktreeAsync(Request, owner, target, false, attempt));
        Assert.True(await DeferredCodexArchive.HasNativeWorktreeAsync(Request, owner, target, true, attempt));
        Assert.True(await DeferredCodexArchive.HasNativeWorktreeAsync(Request, owner, unrelated, false, attempt));
        Task<JsonElement> MissingCursor(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken token) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DeferredCodexArchive.HasNativeWorktreeAsync(MissingCursor, owner, target, true, attempt));
    }

    [Fact]
    public async Task CheckoutAssessmentHoldsBackupRefsAndNestedSubmoduleContentAndIgnoresFalseParents() {
        var token = CancellationToken.None;
        var repo = CreateDirectory("assessment");
        async Task<string> Git(params string[] args) =>
            (await ReporterWorkspaceCache.GitAsync(repo, args, token, LedgerTestLimits.Hang) ??
                throw new InvalidOperationException(args[0])).Trim();
        async Task Commit() => await Git("-c", "user.name=Ledger Test", "-c", "user.email=ledger@example.invalid",
            "commit", "--allow-empty", "-m", "Fixture");
        await Git("init", "--initial-branch=main");
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "private.txt\n");
        await Git("add", ".gitignore");
        await Commit();
        var parent = await Git("rev-parse", "HEAD");
        await Commit();
        var checkout = await ArchiveCheckout.CaptureAsync(repo, token);
        Assert.NotNull(checkout);
        await Git("update-ref", "refs/original/refs/heads/backup", parent);
        Assert.Equal("held:local-refs", await checkout.AssessAsync(token));
        await Git("update-ref", "-d", "refs/original/refs/heads/backup");

        // A graft hides the real parent. Even a graft present while Git is running cannot change this check.
        var grafts = Path.Combine(repo, ".git", "info", "grafts");
        Directory.CreateDirectory(Path.GetDirectoryName(grafts)!);
        File.WriteAllText(grafts, checkout.Head + "\n");
        Assert.Equal("", await ReporterWorkspaceCache.OriginalHistoryAsync(repo,
            ["merge-base", "--is-ancestor", parent, checkout.Head], token, LedgerTestLimits.Hang));
        File.Delete(grafts);

        var nested = Path.Combine(repo, "nested");
        await Git("clone", "--no-local", repo, nested);
        await Git("update-index", "--add", "--cacheinfo", "160000," + checkout.Head + ",nested");
        await Commit();
        File.WriteAllText(Path.Combine(nested, "private.txt"), "preserve");
        var containing = await ArchiveCheckout.CaptureAsync(repo, token);
        Assert.Equal("held:submodule-content-unconfirmed", await containing!.AssessAsync(token));
    }

    [Fact]
    public async Task WorktreeCleanupPreservesIgnoredFilesAndCanRestoreTheRecycledCheckout() {
        var token = CancellationToken.None;
        var repository = CreateDirectory("git-primary");
        var worktree = Path.Combine(_root, "git-linked");
        async Task Git(params string[] args) =>
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(repository, args, token, LedgerTestLimits.Hang));
        await Git("init", "--initial-branch=main");
        File.WriteAllText(Path.Combine(repository, ".gitignore"), "private.txt\n");
        await Git("add", ".gitignore");
        await Git("-c", "user.name=Ledger Test", "-c", "user.email=ledger@example.invalid", "commit", "-m", "Fixture");
        await Git("worktree", "add", "--detach", worktree);

        var local = NewChat() with { WorkingDirectory = worktree };
        var id = Guid.Parse(local.Id);
        var store = new DeferredArchiveStore(Settings());
        var job = await store.EnqueueAsync(id, local, "completed-turn", null, [], token, deleteWorktree: true);
        Assert.Throws<InvalidDataException>(() => store.RequestWorktreeDeletion(id, job.RequestId));
        var ignored = Path.Combine(worktree, "private.txt");
        File.WriteAllText(ignored, "unpublished data");
        var cleanupCalls = 0;
        Task<string> Cleanup(DeferredArchiveRequest archived, DeferredArchiveAttempt attempt) {
            cleanupCalls++;
            if (cleanupCalls == 3) {
                var report = attempt.ReportProgress;
                attempt = attempt with { ReportProgress = () => { File.WriteAllText(ignored, "late write"); report(); } };
            }
            return archived.Checkout!.RecycleLinkedAsync(archived.WorktreeIdentity!.Value, attempt);
        }
        await store.SweepAsync((_, _) => Task.FromResult("archived"), ReadyAt, token, Cleanup);
        Assert.Equal(0, cleanupCalls);
        await store.SweepAsync((_, _) => throw new InvalidOperationException("Archive must not replay"), ReadyAt, token, Cleanup);
        var brief = JsonSerializer.SerializeToElement(store.Brief(id), LedgerJson.Options);
        Assert.Equal("held:checkout-has-local-or-ignored-files", brief.GetProperty("cleanup").GetString());
        Assert.Equal("unpublished data", File.ReadAllText(ignored));
        File.Delete(ignored);

        var tracked = Path.Combine(worktree, ".gitignore");
        var originalTrackedBytes = File.ReadAllBytes(tracked);
        Assert.NotNull(await ReporterWorkspaceCache.GitAsync(worktree, ["update-index", "--assume-unchanged", ".gitignore"], token, LedgerTestLimits.Hang));
        File.AppendAllText(tracked, "# uncommitted\n");
        store.RequestWorktreeDeletion(id, job.RequestId);
        await store.SweepAsync((_, _) => throw new InvalidOperationException("Archive must not replay"), ReadyAt, token, Cleanup);
        brief = JsonSerializer.SerializeToElement(store.Brief(id), LedgerJson.Options);
        Assert.Equal("held:checkout-has-hidden-index-paths", brief.GetProperty("cleanup").GetString());
        var assessment = await ArchiveCheckout.CaptureAsync(worktree, token);
        Assert.Equal("held:checkout-has-hidden-index-paths", await assessment!.AssessAsync(token));
        Assert.Contains("# uncommitted", File.ReadAllText(tracked));
        Assert.NotNull(await ReporterWorkspaceCache.GitAsync(worktree, ["update-index", "--no-assume-unchanged", ".gitignore"], token, LedgerTestLimits.Hang));
        File.WriteAllBytes(tracked, originalTrackedBytes);
        var replacement = "refs/replace/" + new string('d', assessment.Head.Length);
        Assert.NotNull(await ReporterWorkspaceCache.GitAsync(worktree, ["update-ref", replacement, "HEAD"], token, LedgerTestLimits.Hang));
        Assert.Equal("held:checkout-replacement-refs-unconfirmed", await assessment.AssessAsync(token));
        Assert.NotNull(await ReporterWorkspaceCache.GitAsync(worktree, ["update-ref", "-d", replacement], token, LedgerTestLimits.Hang));
        var grafts = Path.GetFullPath((await ReporterWorkspaceCache.GitAsync(worktree, ["rev-parse", "--path-format=absolute",
            "--git-path", "info/grafts"], token, LedgerTestLimits.Hang))!.Trim());
        Assert.True(ArchiveCleanupStore.Contains(_root, grafts));
        Directory.CreateDirectory(Path.GetDirectoryName(grafts)!);
        File.WriteAllText(grafts, assessment.Head + "\n");
        Assert.Equal("held:checkout-grafts-unconfirmed", await assessment.AssessAsync(token));
        File.Delete(grafts);

        Assert.Equal("queued", store.RequestWorktreeDeletion(id, job.RequestId).WorktreeCleanup);
        await store.SweepAsync((_, _) => throw new InvalidOperationException("Archive must not replay"), ReadyAt, token, Cleanup);
        brief = JsonSerializer.SerializeToElement(store.Brief(id), LedgerJson.Options);
        Assert.Equal("recycled", brief.GetProperty("cleanup").GetString());
        Assert.Equal("absent", brief.GetProperty("worktree").GetString());
        Assert.Equal("directory-present", brief.GetProperty("gitRegistration").GetString());
        var recovery = brief.GetProperty("recovery").GetProperty("path").GetString()!;
        Assert.Equal("late write", File.ReadAllText(Path.Combine(recovery, "private.txt")));
        Assert.Equal("recycled", store.RequestWorktreeDeletion(id, job.RequestId).WorktreeCleanup);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.EnqueueAsync(id,
            local with { WorkingDirectory = repository }, "a-new-turn", null, [], token));
        // A restart after Git moved the checkout can reconstruct the receipt from its original registration identity.
        Assert.Equal("recycled", await job.Checkout!.RecycleLinkedAsync(job.WorktreeIdentity!.Value, new(token, () => { }, () => { })));
        Directory.CreateDirectory(worktree);
        var nestedRestore = Path.Combine(worktree, Path.GetFileName(recovery));
        // A filesystem-only move simulates a stop before Git changes the registration.
        Directory.Move(recovery, nestedRestore);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RestoreWorktreeAsync(id, job.RequestId, token));
        Assert.False(Directory.Exists(nestedRestore));
        Assert.Equal("late write", File.ReadAllText(Path.Combine(recovery, "private.txt")));
        // Also cover Git updating the nested destination's registration before the restore stops.
        await Git("worktree", "move", "--", recovery, worktree);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RestoreWorktreeAsync(id, job.RequestId, token));
        Assert.Equal("late write", File.ReadAllText(Path.Combine(recovery, "private.txt")));
        Directory.Delete(worktree);
        Assert.Equal("restored", (await store.RestoreWorktreeAsync(id, job.RequestId, token)).WorktreeCleanup);
        Assert.Equal("late write", File.ReadAllText(ignored));
        Assert.False(Directory.Exists(recovery));
        Assert.Equal(3, cleanupCalls);
        Assert.True(File.Exists(Path.Combine(repository, ".gitignore")));
    }

    [Theory]
    [InlineData(true, "pending")]
    [InlineData(false, "pending")]
    [InlineData(false, "already-restored")]
    [InlineData(false, "interrupted-restore")]
    public async Task ACancelledMoveWithNoReceiptKeepsItsExactWorktreeRestorable(bool interruptedRegistration, string restore) {
        var token = CancellationToken.None;
        var repository = CreateDirectory("git-primary");
        var worktree = Path.Combine(_root, "git-linked");
        async Task Git(params string[] args) =>
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(repository, args, token, LedgerTestLimits.Hang));
        await Git("init", "--initial-branch=main");
        await Git("-c", "user.name=Ledger Test", "-c", "user.email=ledger@example.invalid", "commit", "--allow-empty", "-m", "Fixture");
        await Git("worktree", "add", "--detach", worktree);
        var local = NewChat() with { WorkingDirectory = worktree };
        var id = Guid.Parse(local.Id);
        var store = new DeferredArchiveStore(Settings());
        var job = await store.EnqueueAsync(id, local, "completed-turn", null, [], token, deleteWorktree: true);
        await store.SweepAsync((_, _) => Task.FromResult("archived"), ReadyAt, token);
        var recovery = job.Checkout!.RecoveryPath(job.WorktreeIdentity!.Value);
        Directory.CreateDirectory(recovery);
        var nestedRecovery = Path.Combine(recovery, Path.GetFileName(worktree));
        await store.SweepAsync((_, _) => throw new InvalidOperationException("Archive must not replay"), ReadyAt, token,
            async (_, attempt) => {
                attempt.RecordMoving!();
                if (interruptedRegistration) Directory.Move(worktree, nestedRecovery);
                else await Git("worktree", "move", "--", worktree, recovery);
                File.WriteAllText(Path.Combine(nestedRecovery, "late.txt"), "preserve");
                throw new IOException("Stopped before recording recovery");
            });
        var restarted = new DeferredArchiveStore(Settings());
        Assert.Equal("held:worktree-move-unconfirmed", restarted.Cancel(id, job.RequestId).WorktreeCleanup);
        if (restore == "already-restored") await Git("worktree", "move", "--", nestedRecovery, worktree);
        if (restore == "interrupted-restore") Directory.Move(nestedRecovery, worktree);
        Assert.Equal("restored", (await restarted.RestoreWorktreeAsync(id, job.RequestId, token)).WorktreeCleanup);
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(worktree, "late.txt")));
        Assert.Equal(job.Checkout, await ArchiveCheckout.CaptureAsync(worktree, token));
        Assert.False(Directory.Exists(nestedRecovery));
        Assert.True(Directory.Exists(recovery));
        var again = await restarted.EnqueueAsync(id, local, "next-turn", null, [], token);
        Assert.NotEqual(job.RequestId, again.RequestId);
    }

    [Fact]
    public async Task WorktreeMoveChecksOwnershipBeforeSendingAndRestoresAfterALateAttachment() {
        var token = CancellationToken.None;
        var repository = CreateDirectory("git-primary");
        var worktree = Path.Combine(_root, "git-linked");
        async Task Git(params string[] args) =>
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(repository, args, token, LedgerTestLimits.Hang));
        await Git("init", "--initial-branch=main");
        await Git("-c", "user.name=Ledger Test", "-c", "user.email=ledger@example.invalid", "commit", "--allow-empty", "-m", "Fixture");
        await Git("worktree", "add", "--detach", worktree);
        var checkout = (await ArchiveCheckout.CaptureAsync(worktree, token))!;
        var identity = checkout.SealDeletionIdentity();
        var sends = 0;
        var attempt = new DeferredArchiveAttempt(token, () => { }, () => { }, () => sends++);
        Assert.Equal("held:worktree-in-use", await checkout.RecycleLinkedAsync(identity, attempt, _ => Task.FromResult(true)));
        Assert.Equal(0, sends);
        Assert.True(Directory.Exists(worktree));

        var checks = 0;
        var recovery = checkout.RecoveryPath(identity);
        Task<bool> LateOwner(CancellationToken _) {
            if (++checks == 1) return Task.FromResult(false);
            Assert.False(Directory.Exists(worktree));
            File.WriteAllText(Path.Combine(recovery, "late.txt"), "keep the new bytes");
            return Task.FromResult(true);
        }
        Assert.Equal("held:worktree-in-use", await checkout.RecycleLinkedAsync(identity, attempt, LateOwner));
        Assert.Equal(1, sends);
        Assert.Equal(2, checks);
        Assert.Equal("keep the new bytes", File.ReadAllText(Path.Combine(worktree, "late.txt")));
        Assert.Equal(checkout, await ArchiveCheckout.CaptureAsync(worktree, token));
        Assert.False(Directory.Exists(recovery));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeCleanupKeepsPollingUntilBothWorktreePathsAreAbsent(bool checkoutFirst) {
        var token = CancellationToken.None;
        var repository = CreateDirectory("git-primary");
        var worktree = Path.Combine(_root, "git-linked");
        async Task Git(params string[] args) =>
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(repository, args, token, LedgerTestLimits.Hang));
        await Git("init", "--initial-branch=main");
        await Git("-c", "user.name=Ledger Test", "-c", "user.email=ledger@example.invalid", "commit", "--allow-empty", "-m", "Fixture");
        await Git("worktree", "add", "--detach", worktree);
        var local = NewChat() with { WorkingDirectory = worktree, SourceRootId = DeferredCodexArchive.NativeSourceRoot() };
        var id = Guid.Parse(local.Id);
        var store = new DeferredArchiveStore(Settings());
        var job = await store.EnqueueAsync(id, local, "completed-turn", null, [], token, deleteWorktree: true);
        var processing = job with { State = "archived", WorktreeCleanup = "waiting-native-worktree" };
        var first = checkoutFirst ? worktree : job.Checkout!.GitDirectory;
        var second = checkoutFirst ? job.Checkout!.GitDirectory : worktree;
        var archive = new DeferredCodexArchive("unused", (_, _) => Task.FromResult(false), (_, _) => false);
        var attempt = new DeferredArchiveAttempt(token, () => { }, () => { });
        Directory.Move(first, Path.Combine(_root, "removed-first"));
        Assert.Equal("waiting-native-worktree", await archive.CleanupAsync(processing, attempt));
        Directory.Move(second, Path.Combine(_root, "removed-second"));
        Assert.Equal("deleted", await archive.CleanupAsync(processing, attempt));
    }

    [Fact]
    public async Task RecreatedWorktreeMustNotInheritAnEarlierDeletionOptIn() {
        var token = CancellationToken.None;
        var repository = CreateDirectory("git-primary");
        var worktree = Path.Combine(_root, "git-linked");
        async Task Git(params string[] args) =>
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(repository, args, token, LedgerTestLimits.Hang));
        await Git("init", "--initial-branch=main");
        await Git("-c", "user.name=Ledger Test", "-c", "user.email=ledger@example.invalid", "commit", "--allow-empty", "-m", "Fixture");
        await Git("worktree", "add", "--detach", worktree);
        var first = (await ArchiveCheckout.CaptureAsync(worktree, token))!;
        var identity = first.SealDeletionIdentity();
        await Git("worktree", "remove", "--", worktree);
        await Git("worktree", "add", "--detach", worktree);
        Assert.Equal(first, await ArchiveCheckout.CaptureAsync(worktree, token));
        Assert.Equal("held:checkout-changed", await first.RecycleLinkedAsync(identity, new(token, () => { }, () => { })));
        Assert.True(Directory.Exists(worktree));
    }

    [Fact]
    public void ScratchDeletionIsOptInAndLeavesAnExactReceiptAcrossWorkerRestarts() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var ticket = store.Allocate();
        var contents = Path.Combine(Directory.CreateDirectory(Path.Combine(ticket.Path, "nested")).FullName, "artifact.txt");
        File.WriteAllText(contents, "disposable");
        var unrelated = CreateDirectory("unregistered");
        store.Sweep(CancellationToken.None);
        Assert.True(File.Exists(contents));
        Assert.Throws<InvalidDataException>(() => store.Apply(Guid.NewGuid(), "delete"));
        Assert.Equal("queued", store.Apply(ticket.Id, "delete").State);

        var restarted = new ScratchCleanupStore(settings);
        restarted.Sweep(CancellationToken.None);
        var outcome = restarted.Apply(ticket.Id, "status");
        Assert.True(outcome.State == "deleted", outcome.State + ": " + outcome.Reason);
        Assert.False(Directory.Exists(ticket.Path));
        Assert.True(Directory.Exists(unrelated));
    }

    [Fact]
    public void ScratchCleanupRecoversAClaimBeforeRenameAndPreservesFilesAfterMarkerRemoval() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        void SetState(ScratchCleanupReceipt receipt, string state) {
            var file = Path.Combine(settings.StateDirectory, "scratch-cleanup", receipt.Id.ToString("N") + ".json");
            File.WriteAllText(file, JsonSerializer.Serialize(receipt with { State = state }, LedgerJson.Options));
        }

        var beforeRename = store.Allocate();
        File.WriteAllText(Path.Combine(beforeRename.Path, "artifact"), "disposable");
        SetState(beforeRename, "claiming");
        store.Sweep(CancellationToken.None);
        Assert.Equal("deleted", store.Apply(beforeRename.Id, "status").State);

        var finalizing = store.Allocate();
        var retiring = finalizing.Path + ".retiring";
        Directory.Move(finalizing.Path, retiring);
        File.Delete(Path.Combine(retiring, ".ix-ledger-scratch"));
        var lateFile = Path.Combine(retiring, "arrived-late");
        File.WriteAllText(lateFile, "preserve");
        SetState(finalizing, "finalizing");
        store.Sweep(CancellationToken.None);
        Assert.Equal("held-finalizing", store.Apply(finalizing.Id, "status").State);
        Assert.Equal("preserve", File.ReadAllText(lateFile));
        File.Delete(lateFile);
        Assert.Equal("finalizing", store.Apply(finalizing.Id, "delete").State);
        store.Sweep(CancellationToken.None);
        Assert.Equal("deleted", store.Apply(finalizing.Id, "status").State);

        var missing = store.Allocate();
        Directory.Move(missing.Path, Path.Combine(_root, "moved-during-finalization"));
        SetState(missing, "finalizing");
        store.Sweep(CancellationToken.None);
        Assert.Equal("held-finalizing", store.Apply(missing.Id, "status").State);
    }

    [Fact]
    public void RecreatedScratchPathMustNotInheritAnEarlierDeletionOptIn() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = store.Allocate();
        File.Delete(Path.Combine(ticket.Path, ".ix-ledger-scratch"));
        Directory.Delete(ticket.Path);
        Directory.CreateDirectory(ticket.Path);
        var sentinel = Path.Combine(ticket.Path, "unrelated");
        File.WriteAllText(sentinel, "keep");
        store.Apply(ticket.Id, "delete");
        store.Sweep(CancellationToken.None);
        Assert.Equal("scratch-identity-changed", store.Apply(ticket.Id, "status").Reason);
        Assert.Equal("keep", File.ReadAllText(sentinel));
    }

    [Fact]
    public void QueuedScratchDeletionCanBeCancelled() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = store.Allocate();
        store.Apply(ticket.Id, "delete");
        Assert.Equal("cancelled", store.Apply(ticket.Id, "cancel").State);
        store.Sweep(CancellationToken.None);
        Assert.True(Directory.Exists(ticket.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestedRemovalDeletesAnyContentButNothingOutside(bool workspace) {
        var outside = CreateDirectory("outside");
        var kept = Path.Combine(outside, "keep.txt");
        File.WriteAllText(kept, "still here");
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = workspace ? null : store.Allocate();
        var target = ticket?.Path ?? CreateDirectory(AgentService.WorkspaceName("help", 1));

        // A real checkout: Git writes its objects read-only.
        var checkout = Directory.CreateDirectory(Path.Combine(target, "repository")).FullName;
        File.WriteAllText(Path.Combine(checkout, "work.txt"), "never pushed");
        foreach (var args in new[] { new[] { "init" }, ["add", "work.txt"] })
            Assert.NotNull(await ReporterWorkspaceCache.GitAsync(checkout, args, CancellationToken.None, LedgerTestLimits.Hang));
        var deep = target;
        for (var i = 0; i < 70; i++) deep = Path.Combine(deep, "d");
        Directory.CreateDirectory(deep);
        var readOnly = Directory.CreateDirectory(Path.Combine(target, "cache")).FullName;
        var readOnlyFile = Path.Combine(readOnly, "package");
        File.WriteAllText(readOnlyFile, "cached");
        File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);
        try {
            Directory.CreateSymbolicLink(Path.Combine(target, "folder-link"), outside);
            File.CreateSymbolicLink(Path.Combine(target, "file-link"), kept);
        } catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException) { }
        if (!OperatingSystem.IsWindows()) {
            using var pipe = System.Diagnostics.Process.Start("mkfifo", Path.Combine(target, "pipe"))!;
            await pipe.WaitForExitAsync();
            Assert.Equal(0, pipe.ExitCode);
            File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            if (workspace) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        if (ticket is null) {
            Assert.Throws<InvalidDataException>(() => AgentService.EmptyWorkspace(outside, "help", 1, CancellationToken.None));
            AgentService.EmptyWorkspace(target, "help", 1, CancellationToken.None);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));

            // Another request's workspace found at this path stays; this request's marker stays for the next attempt.
            var marker = Path.Combine(target, AgentService.WorkspaceMarker);
            var left = Path.Combine(target, "left.txt");
            File.WriteAllText(left, "");
            File.WriteAllText(marker, """{"requestId":"other","generation":1,"grantId":"g"}""");
            Assert.Throws<InvalidDataException>(() => AgentService.EmptyWorkspace(target, "help", 1, CancellationToken.None));
            Assert.True(File.Exists(left));
            File.WriteAllText(marker, """{"requestId":"help","generation":1,"grantId":"g"}""");
            AgentService.EmptyWorkspace(target, "help", 1, CancellationToken.None);
            Assert.Equal([marker], Directory.EnumerateFileSystemEntries(target));
            File.SetAttributes(marker, FileAttributes.ReadOnly);
            AgentService.DeleteEmptyWorkspace(target);
            Assert.False(Directory.Exists(target));
        } else {
            store.Apply(ticket.Id, "delete");
            store.Sweep(CancellationToken.None);
            var outcome = store.Apply(ticket.Id, "status");
            Assert.True(outcome.State == "deleted", outcome.State + ": " + outcome.Reason);
            Assert.False(Directory.Exists(target));
        }
        Assert.Equal("still here", File.ReadAllText(kept));
    }

    [Fact]
    public void AllocationRetryResumesMarkedIntentAndRefusesAnUnrelatedDirectory() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var operation = Guid.NewGuid();
        var ticket = store.Allocate(owner, operation);
        var receipt = Path.Combine(settings.StateDirectory, "scratch-cleanup", ticket.Id.ToString("N") + ".json");
        void Interrupt() => File.WriteAllText(receipt, JsonSerializer.Serialize(ticket with { State = "allocating" }, LedgerJson.Options));
        Interrupt();
        Directory.Move(ticket.Path, ticket.Path + ".allocating");
        Assert.Equal(ticket, new ScratchCleanupStore(settings).Allocate(owner, operation));
        Interrupt();
        var staging = ticket.Path + ".allocating";
        Directory.Move(ticket.Path, staging);
        File.WriteAllBytes(Path.Combine(staging, ".ix-ledger-scratch"), []);
        File.WriteAllText(Path.Combine(staging, "other"), "keep");
        Assert.Throws<InvalidDataException>(() => store.Allocate(owner, operation));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(staging, "other")));
        File.Delete(Path.Combine(staging, "other"));
        Assert.Equal(ticket, store.Allocate(owner, operation));
        Interrupt();
        Assert.Equal(ticket, store.Allocate(owner, operation));
        Interrupt();
        File.Delete(Path.Combine(ticket.Path, ".ix-ledger-scratch"));
        Assert.Throws<InvalidDataException>(() => store.Allocate(owner, operation));
        Assert.False(File.Exists(Path.Combine(ticket.Path, ".ix-ledger-scratch")));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public void CliAllocationRetryOnlyCompletesTheOriginalOwnersExistingTicket(string provider) {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner(provider, Guid.NewGuid());
        var ticket = store.Allocate(owner);
        var staging = ticket.Path + ".allocating";
        var receipt = Path.Combine(settings.StateDirectory, "scratch-cleanup", ticket.Id.ToString("N") + ".json");
        var intent = JsonSerializer.Serialize(ticket with { State = "allocating" }, LedgerJson.Options);
        File.WriteAllText(receipt, intent);
        Directory.Move(ticket.Path, staging);
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(ticket.Id, null));
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(ticket.Id, owner with { SessionId = Guid.NewGuid() }));
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(ticket.Id, owner with { Provider = provider == "codex" ? "claude" : "codex" }));
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(Guid.NewGuid(), owner));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(receipt)!, "*.json"));
        Assert.True(Directory.Exists(staging));
        Assert.False(Directory.Exists(ticket.Path));
        Assert.Equal(ticket, new ScratchCleanupStore(settings).RetryAllocation(ticket.Id, owner));
        Assert.False(Directory.Exists(staging));
        Assert.Equal(ticket, store.RetryAllocation(ticket.Id, owner));
        File.WriteAllText(receipt, intent);
        var other = Path.Combine(ticket.Path, "unrelated");
        File.WriteAllText(other, "keep");
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(ticket.Id, owner));
        Assert.Equal("keep", File.ReadAllText(other));
        Assert.Equal(intent, File.ReadAllText(receipt));
        File.Delete(other);
        Assert.Equal(ticket, store.RetryAllocation(ticket.Id, owner));
        Assert.Equal("queued", store.Apply(ticket.Id, "delete", owner).State);
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(ticket.Id, owner));
        store.Sweep(default);
        Assert.Throws<InvalidDataException>(() => store.RetryAllocation(ticket.Id, owner));
        Assert.False(Directory.Exists(ticket.Path));
    }

    [Fact]
    public void EmptyNativeSessionDoesNotMaskTheOtherProvider() {
        var id = Guid.NewGuid();
        Assert.Equal(new ScratchOwner("codex", id), ScratchCleanupStore.NativeOwner(id.ToString(), ""));
        Assert.Equal(new ScratchOwner("claude", id), ScratchCleanupStore.NativeOwner("", id.ToString()));
        Assert.Null(ScratchCleanupStore.NativeOwner(id.ToString(), id.ToString()));
        Assert.Null(ScratchCleanupStore.NativeOwner("", ""));
    }

    [Fact]
    public void ScratchPagesUseCachedSizesAndCurrentTicketStates() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var tickets = Enumerable.Range(0, 26).Select(_ => store.Allocate(owner)).OrderBy(t => t.Id).ToArray();
        store.Allocate(new("claude", Guid.NewGuid()));
        settings.Scratch.Latest = store.Inventory(DateTimeOffset.UtcNow, default);
        var cached = settings.Scratch.Latest.Items;
        var index = Array.FindIndex(cached, t => t.Id == tickets[1].Id);
        cached[index] = cached[index] with { Reason = "old reason" };
        File.WriteAllText(Path.Combine(tickets[0].Path, "new-file"), "new content");
        store.Apply(tickets[0].Id, "delete", owner);
        var first = store.Page(owner, null, default);
        Assert.Equal(25, first.Items.Length);
        Assert.Equal(27, first.Summary!.Allocated);
        Assert.Equal("queued", first.Items[0].State);
        Assert.Null(first.Items[0].Bytes);
        Assert.Equal(0, first.Items[1].Bytes);
        Assert.Null(first.Items[1].Reason);
        Assert.Equal(tickets[^1].Id, Assert.Single(store.Page(owner, first.Next, default).Items).Id);
    }

    [Fact]
    public void ScratchReviewIsAdvisoryAndOwnerSurvivesCancellationAndRestart() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner("claude", Guid.NewGuid());
        var operation = Guid.NewGuid();
        var ticket = store.Allocate(owner, operation);
        Assert.Equal(ticket, store.Allocate(owner, operation));
        var folder = Directory.CreateDirectory(Path.Combine(ticket.Path, "test"));
        File.WriteAllBytes(Path.Combine(folder.FullName, "payload"), [1, 2, 3]);
        Assert.Throws<InvalidDataException>(() => store.Apply(ticket.Id, "delete", new("codex", owner.SessionId)));
        var now = DateTimeOffset.UtcNow;
        Assert.False(Assert.Single(store.Inventory(now, default).Items).Review);
        var later = now.AddDays(8);
        var idle = store.Inventory(later, default);
        Assert.Equal(3, idle.Summary!.ReviewBytes);
        Assert.Equal(1, idle.Summary.Review);
        Assert.Equal(owner, Assert.Single(idle.Items).Owner);
        store.Sweep(default);
        Assert.True(Directory.Exists(ticket.Path));
        store.Apply(ticket.Id, "delete", owner);
        Assert.Equal("cancelled", store.Apply(ticket.Id, "cancel", owner).State);
        var restarted = new ScratchCleanupStore(settings);
        Assert.Equal(1, restarted.Inventory(later, default).Summary!.Retained);
        Assert.Equal(0, restarted.Inventory(later, default).Summary!.Review);
        restarted.Apply(ticket.Id, "delete", owner);
        restarted.Sweep(default);
        Assert.Equal("deleted", restarted.Allocate(owner, operation).State);
        Assert.False(Directory.Exists(ticket.Path));
        Assert.Empty(restarted.Inventory(later, default).Items);
    }

    [Fact]
    public void ScratchInventoryMarksUnverifiedContentIncomplete() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var ticket = store.Allocate(owner, Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(ticket.Path, ".git"));
        var result = store.Inventory(DateTimeOffset.UtcNow, default);
        settings.Scratch.Latest = result;
        var item = Assert.Single(store.Page(owner, null, default).Items);
        Assert.Null(item.Reason);
        Assert.Equal("git-checkout-present", item.MeasurementIssue);
        Assert.Contains("Keep the checkout", item.Next);
        Assert.Empty(store.Page(new("codex", Guid.NewGuid()), null, default).Items);
        Assert.Equal("allocated", store.Apply(ticket.Id, "status", owner).State);
        result = store.Inventory(DateTimeOffset.UtcNow.AddDays(10), default);
        Assert.Equal(1, result.Summary!.Incomplete);
        Assert.Equal(0, result.Summary.Review);
        Assert.Null(Assert.Single(result.Items).Bytes);
    }

    [Fact]
    public void BuildEnvironmentRequiresAnActiveOwnedTicketAndKeepsVariablesLocal() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var ticket = store.Allocate(owner);
        var before = Environment.GetEnvironmentVariable("TEMP");
        Assert.Throws<InvalidDataException>(() => store.BuildEnvironment(ticket.Id, new("claude", owner.SessionId)));
        var values = store.BuildEnvironment(ticket.Id, owner);
        Assert.Equal(before, Environment.GetEnvironmentVariable("TEMP"));
        Assert.Equal(Path.Combine(ticket.Path, "build-temp"), values["TMPDIR"]);
        Assert.True(Directory.Exists(values["TEMP"]));
        Assert.Equal("1", values["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("false", values["UseSharedCompilation"]);
        store.Apply(ticket.Id, "delete");
        Assert.Throws<InvalidDataException>(() => store.BuildEnvironment(ticket.Id, owner));
    }

    [Fact]
    public void ScratchInspectionDistinguishesCheckoutShapesWithoutGrantingRemoval() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = store.Allocate();
        foreach (var name in new[] { "full", "partial", "reference", "missing", "fixture" }) {
            var folder = Directory.CreateDirectory(Path.Combine(ticket.Path, name));
            var git = Path.Combine(folder.FullName, ".git");
            if (name == "missing") File.WriteAllText(git, "gitdir: absent");
            else {
                Directory.CreateDirectory(Path.Combine(git, "objects", "info"));
                if (name == "fixture") continue;
                Directory.CreateDirectory(Path.Combine(git, "refs"));
                File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main");
                if (name == "partial") File.WriteAllText(Path.Combine(git, "shallow"), "");
                if (name == "reference") File.WriteAllText(Path.Combine(git, "objects", "info", "alternates"), "");
            }
        }
        var scan = store.Inspect(ticket.Id, default);
        Assert.False(scan.Truncated);
        Assert.Equal(new[] { "checkout", "incomplete-git-objects", "shallow-checkout", "shared-checkout", "stale-git-pointer" },
            scan.Findings.Select(f => f.Kind).Order(StringComparer.Ordinal));
        Assert.Equal("allocated", store.Apply(ticket.Id, "status").State);
        File.Delete(Path.Combine(ticket.Path, ".ix-ledger-scratch"));
        Assert.Throws<InvalidDataException>(() => store.Inspect(ticket.Id, default));
    }

    [Fact]
    public void InventoryCountsInternalTargetsOnceAndRemovalPreservesOutsideTargets() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = store.Allocate();
        var child = Directory.CreateDirectory(Path.Combine(ticket.Path, "child"));
        File.WriteAllBytes(Path.Combine(child.FullName, "data"), [1, 2]);
        var outside = CreateDirectory("external");
        File.WriteAllText(Path.Combine(outside, "keep"), "untouched");
        var target = OperatingSystem.IsWindows() ? child.FullName.ToUpperInvariant() : "child";
        try { Directory.CreateSymbolicLink(Path.Combine(ticket.Path, "current"), target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException) { return; }
        Assert.Equal(2, Assert.Single(store.Inventory(DateTimeOffset.UtcNow, default).Items).Bytes);
        Directory.CreateSymbolicLink(Path.Combine(ticket.Path, "external"), outside);
        Assert.Equal("linked-content", Assert.Single(store.Inventory(DateTimeOffset.UtcNow, default).Items).MeasurementIssue);
        Assert.Equal(new[] { "internal-link", "unverified-link" },
            store.Inspect(ticket.Id, default).Findings.Select(f => f.Kind).Order(StringComparer.Ordinal));
        File.WriteAllText(Path.Combine(ticket.Path, ".git"), "gitdir: external/../metadata");
        var git = Directory.CreateDirectory(Path.Combine(child.FullName, ".git"));
        Directory.CreateDirectory(Path.Combine(git.FullName, "objects"));
        Directory.CreateDirectory(Path.Combine(git.FullName, "refs"));
        File.CreateSymbolicLink(Path.Combine(git.FullName, "HEAD"), Path.Combine(outside, "keep"));
        var findings = store.Inspect(ticket.Id, default).Findings;
        Assert.Contains(findings, f => f.Kind == "unverified-git-pointer");
        Assert.Contains(findings, f => f.Kind == "unknown-git-directory");
        Assert.Contains(findings, f => f.Path == Path.Combine("child", ".git", "HEAD") && f.Kind == "unverified-link");
        store.Apply(ticket.Id, "delete");
        store.Sweep(default);
        Assert.Equal("deleted", store.Apply(ticket.Id, "status").State);
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "keep")));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [Fact]
    public async Task WindowsCleanupWaitsForTransientAncestorContentionWithoutRelaxingIdentityChecks() {
        if (!OperatingSystem.IsWindows()) return;
        var settings = ScratchSettings();
        var ticket = new ScratchCleanupStore(settings).Allocate(new ScratchOwner("codex", Guid.NewGuid()));
        var tree = new OwnedDirectoryRemoval.TemporaryTree(50);
        void Visit(CancellationToken token) => OwnedDirectoryRemoval.Apply(ticket.Path, ticket.Id,
            ".ix-ledger-scratch", false, token, temporary: tree);
        Visit(default);
        tree.Seal();
        var late = Directory.CreateDirectory(Path.Combine(ticket.Path, "late", ".git"));
        // FILE_LIST_DIRECTORY, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS
        using var locked = CreateFileW(settings.WorkspaceRoot, 1, FileShare.None, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        Assert.False(locked.IsInvalid);
        var busy = Assert.Throws<IOException>(() => Visit(default));
        Assert.Equal(32, Assert.IsType<System.ComponentModel.Win32Exception>(busy.InnerException).NativeErrorCode);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        Assert.Throws<OperationCanceledException>(() => Visit(stop.Token));
        var release = Task.Run(async () => {
            await Task.Delay(75);
            locked.Dispose();
        });
        Assert.Throws<InvalidDataException>(() => Visit(default));
        await release;
        Assert.True(Directory.Exists(late.FullName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutomaticRemovalRejectsEntriesOutsideTheSealedScan(bool checkout) {
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = store.Allocate(new ScratchOwner("codex", Guid.NewGuid()));
        var tree = new OwnedDirectoryRemoval.TemporaryTree(50);
        var output = Path.Combine(ticket.Path, "out");
        File.WriteAllText(output, "old");
        var written = File.GetLastWriteTimeUtc(output);
        var modified = Directory.GetLastWriteTimeUtc(ticket.Path);
        void Visit() => OwnedDirectoryRemoval.Apply(ticket.Path, ticket.Id, ".ix-ledger-scratch", false, default, temporary: tree);
        Visit();
        tree.Seal();
        if (checkout) Directory.CreateDirectory(Path.Combine(ticket.Path, "late", ".git"));
        else {
            File.Move(output, Path.Combine(_root, "original"));
            File.WriteAllText(output, "new");
            File.SetLastWriteTimeUtc(output, written);
        }
        // Even a filesystem with a coarse directory timestamp must reject the new binding.
        Directory.SetLastWriteTimeUtc(ticket.Path, modified);
        Assert.Throws<InvalidDataException>(Visit);
        if (checkout) Assert.True(Directory.Exists(Path.Combine(ticket.Path, "late", ".git")));
        else Assert.Equal("new", File.ReadAllText(output));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory([System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, int flags);

    [Fact]
    public void UnixRemovalRequiresProofForTheHeldDirectory() {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return;
        var path = CreateDirectory("claim");
        var moved = path + "-moved";
        var fd = OpenDirectory(path, 0);
        Assert.True(fd >= 0);
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, ownsHandle: true);
        var error = Assert.Throws<InvalidDataException>(() => OwnedDirectoryRemoval.RemoveVerifiedUnixDirectory(handle, () => {
            Directory.Move(path, moved);
            Directory.CreateDirectory(path);
            Directory.Delete(path);
        }));
        Assert.Equal("temporary-removal-unconfirmed", error.Message);
        Assert.True(Directory.Exists(moved));
        OwnedDirectoryRemoval.RemoveVerifiedUnixDirectory(handle, () => Directory.Delete(moved));
        Assert.False(Directory.Exists(moved));
    }

    [Fact]
    public void InterruptedFinalClaimNeverCountsAsDeleted() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var ticket = store.Allocate(owner);
        Assert.Equal("temporary", store.ReleaseTemporary(ticket.Id, owner).State);
        Directory.Move(ticket.Path, ticket.Path + ".finalizing");
        store.Sweep(default);
        Assert.Equal("final-claim-present", store.Apply(ticket.Id, "status", owner).Reason);
        Assert.Contains(store.Audit(default).Locations, l => l.Disposition == "final-claim-present");
        Assert.True(Directory.Exists(ticket.Path + ".finalizing"));
    }

    [Fact]
    public void AutomaticFinalizationRequiresTheSameRootEvenWithACopiedMarker() {
        var store = new ScratchCleanupStore(ScratchSettings());
        var ticket = store.Allocate(new ScratchOwner("codex", Guid.NewGuid()));
        var tree = new OwnedDirectoryRemoval.TemporaryTree(50);
        const string marker = ".ix-ledger-scratch";
        void Visit(bool finalize) => OwnedDirectoryRemoval.Apply(ticket.Path, ticket.Id, marker, finalize, default, temporary: tree);
        Visit(false);
        tree.Seal();
        Visit(false);
        var original = Path.Combine(_root, "original-root");
        Directory.Move(ticket.Path, original);
        Directory.CreateDirectory(ticket.Path);
        File.Copy(Path.Combine(original, marker), Path.Combine(ticket.Path, marker));
        Assert.Throws<InvalidDataException>(() => Visit(true));
        Assert.True(File.Exists(Path.Combine(ticket.Path, marker)));
    }

    [Fact]
    public void TemporaryReleaseReportsTheTicketWhenTheLockStaysBusy() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var job = store.Allocate(owner);
        using var output = new StringWriter();
        var path = Path.Combine(settings.StateDirectory, "scratch-cleanup", job.Id.ToString("N") + ".json.lock");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            ScratchCleanupCommand.ReportRelease(store, job.Id, owner, output);
        Assert.Contains("release unconfirmed", output.ToString());
        Assert.Contains(job.Id.ToString("D"), output.ToString());
        Assert.Equal("allocated", store.Apply(job.Id, "status", owner).State);
        Assert.Equal("temporary", store.ReleaseTemporary(job.Id, owner).State);
    }

    [Fact]
    public void ScopedStorageQueuesOnlyOwnedTemporaryOutputAndAuditsPhysicalResidue() {
        var settings = ScratchSettings();
        var store = new ScratchCleanupStore(settings);
        var owner = new ScratchOwner("codex", Guid.NewGuid());
        var first = store.Allocate(owner);
        Directory.CreateDirectory(Path.Combine(first.Path, "build-temp"));
        File.WriteAllText(Path.Combine(first.Path, "build-temp", "temp"), "generated");
        Assert.Throws<InvalidDataException>(() => store.ReleaseTemporary(first.Id, owner with { SessionId = Guid.NewGuid() }));
        Assert.Equal("temporary", store.ReleaseTemporary(first.Id, owner).State);
        var late = store.Allocate(owner);
        store.ReleaseTemporary(late.Id, owner);
        Directory.CreateDirectory(Path.Combine(late.Path, "changed", ".git"));
        var kept = store.Allocate(owner);
        Directory.CreateDirectory(Path.Combine(kept.Path, "checkout", ".git"));
        Assert.Equal("git-checkout-present", store.ReleaseTemporary(kept.Id, owner).Reason);
        store.Sweep(default);
        Assert.False(Directory.Exists(first.Path));
        Assert.Equal("held", store.Apply(late.Id, "status", owner).State);
        Assert.True(Directory.Exists(Path.Combine(late.Path, "changed", ".git")));
        Directory.CreateDirectory(first.Path);
        Directory.CreateDirectory(Path.Combine(first.Path, "tmp"));
        var path = Directory.CreateDirectory(Path.Combine(settings.WorkspaceRoot, AgentService.WorkspaceName("fixture", 1))).FullName;
        File.WriteAllText(Path.Combine(path, AgentService.WorkspaceMarker), """{"requestId":"fixture","generation":1,"grantId":"g"}""");
        new RunRecord { Workspace = path, RequestId = "fixture", Generation = 1, GrantId = "g", Phase = "done" }
            .Save(settings.StateDirectory);
        Directory.CreateDirectory(Path.Combine(path, "project", ".git"));
        var audit = store.Audit(default);
        Assert.Contains(audit.Locations, l => l.Disposition == "deleted-but-present");
        Assert.Contains(audit.Locations, l => l.Disposition == "verify-publication" && l.Request == "fixture");
        Assert.Contains(audit.Locations, l => l.Disposition == "held");
        Assert.True(Directory.Exists(kept.Path));
        Assert.True(Directory.Exists(first.Path));
    }

    private AgentSettings ScratchSettings() => new() {
        MachineId = "fixture", ReporterConfig = Path.Combine(_root, "reporter.json"),
        CoordinationConfig = Path.Combine(_root, "coordination.json"), StateDirectory = Path.Combine(_root, "state"),
        WorkspaceRoot = CreateDirectory("workspaces"), Capabilities = []
    };

    [Fact]
    public async Task DeferredArchiveCancellationIsBoundToOneRegistration() {
        var local = NewChat() with { WorkingDirectory = CreateDirectory("non-repository") };
        var id = Guid.Parse(local.Id);
        var store = new DeferredArchiveStore(Settings());
        var cancelled = await store.EnqueueAsync(id, local, "completed-first", null, [], CancellationToken.None);
        Assert.Equal("cancelled", store.Cancel(id, cancelled.RequestId).State);

        var calls = 0;
        await store.SweepAsync((_, _) => {
            calls++;
            return Task.FromResult("archived");
        }, ReadyAt, CancellationToken.None);
        Assert.Equal(0, calls);
        var next = await store.EnqueueAsync(id, local, "completed-next", null, [], CancellationToken.None);
        Assert.NotEqual(cancelled.RequestId, next.RequestId);
        Assert.Throws<InvalidDataException>(() => store.Cancel(id, cancelled.RequestId));
        Assert.Equal("cancelled", store.Cancel(id, next.RequestId).State);
    }

    [Fact]
    public async Task ArchiveGuardPreservesLocalWakeAndScheduledInputForTheExactChat() {
        var id = Guid.NewGuid();
        var home = CreateDirectory("codex-home");
        var automation = Directory.CreateDirectory(Path.Combine(home, "automations", "fixture")).FullName;
        var target = Path.Combine(automation, "automation.toml");
        File.WriteAllText(target, "target_thread_id = \"" + id.ToString("D") + "\"");
        Assert.Equal("waiting-for-automation", await CodexArchiveLocalWork.HoldAsync(home, id, CancellationToken.None));
        Assert.Null(await CodexArchiveLocalWork.HoldAsync(home, Guid.NewGuid(), CancellationToken.None));
        File.Delete(target);

        var queue = Directory.CreateDirectory(Path.Combine(home, "codex-bridge", "wakes")).FullName;
        void Record(string state) => File.WriteAllText(Path.Combine(queue, "queue.json"),
            JsonSerializer.Serialize(new { version = 1, requests = new[] { new { threadId = id, state } } }));
        Record("pending");
        Assert.Equal("waiting-for-local-wake", await CodexArchiveLocalWork.HoldAsync(home, id, CancellationToken.None));
        Record("delivered");
        Assert.Null(await CodexArchiveLocalWork.HoldAsync(home, id, CancellationToken.None));
        File.WriteAllBytes(Path.Combine(queue, "queue.json"), new byte[32]);
        Assert.Equal("local-wake-status-unavailable", await CodexArchiveLocalWork.HoldAsync(home, id, CancellationToken.None));
    }

    [Fact]
    public void LinkedCheckoutBlocksIndependentChatsInItsSubdirectories() {
        var checkout = CreateDirectory("checkout");
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        JsonElement Chat(Guid id, string cwd) => JsonSerializer.SerializeToElement(new { id, cwd });

        Assert.False(DeferredCodexArchive.UsesCheckout(Chat(target, checkout), target, checkout));
        Assert.False(DeferredCodexArchive.UsesCheckout(Chat(other, checkout + "-sibling"), target, checkout));
        Assert.True(DeferredCodexArchive.UsesCheckout(Chat(other, Path.Combine(checkout, "src")), target, checkout));
        var root = Path.GetPathRoot(checkout)!;
        Assert.False(DeferredCodexArchive.UsesCheckout(Chat(other, root), target, checkout));
        Assert.False(ArchiveCleanupStore.TryNormalize(root, out _));
        Assert.Throws<InvalidDataException>(() => DeferredCodexArchive.UsesCheckout(Chat(other, "relative"), target, checkout));
        if (OperatingSystem.IsWindows()) {
            Assert.True(DeferredCodexArchive.UsesCheckout(Chat(other, @"\\?\" + Path.Combine(checkout, "src")),
                target, checkout));
            Assert.False(DeferredCodexArchive.UsesCheckout(Chat(other, @"\\server\share\src"), target, checkout));
            Assert.False(DeferredCodexArchive.UsesCheckout(Chat(other, @"\\?\UNC\server\share\src"), target, checkout));
            Assert.False(ArchiveCleanupStore.TryNormalize(@"\\server\share\src", out _));
            Assert.Throws<InvalidDataException>(() =>
                DeferredCodexArchive.UsesCheckout(Chat(other, @"\\.\C:\src"), target, checkout));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckoutScanFinishesPastTheOriginalDeadlineWhilePagesAdvance(bool olderChatUsesCheckout) {
        var checkout = CreateDirectory("checkout");
        var chat = NewChat() with { WorkingDirectory = checkout };
        var target = Guid.Parse(chat.Id);
        var clock = new FakeTimeProvider(ReadyAt);
        var store = new DeferredArchiveStore(Settings(), clock);
        await store.EnqueueAsync(target, chat, "completed-turn", null, [], CancellationToken.None);
        var seen = 0;
        await store.SweepAsync(async (_, attempt) => {
            var found = await DeferredCodexArchive.FindThreadAsync((_, parameters, _, _) => {
                var cursor = parameters!["cursor"]?.GetValue<string>();
                Assert.Equal(seen == 0 ? null : "page-" + seen, cursor);
                seen++;
                clock.Advance(TimeSpan.FromSeconds(3));
                attempt.Token.ThrowIfCancellationRequested();
                var cwd = seen == 26 && olderChatUsesCheckout ? Path.Combine(checkout, "src") : Path.GetPathRoot(checkout);
                return Task.FromResult(JsonSerializer.SerializeToElement(new {
                    data = new[] { new { id = Guid.NewGuid(), cwd } },
                    nextCursor = seen < 26 ? "page-" + seen : null
                }));
            }, new JsonObject { ["archived"] = false }, thread => DeferredCodexArchive.UsesCheckout(thread, target, checkout),
                attempt.Token, attempt.ReportProgress);
            Assert.Equal(olderChatUsesCheckout, found);
            // The final page, including a complete negative result, gives later checks their own idle window.
            clock.Advance(TimeSpan.FromSeconds(58));
            attempt.Token.ThrowIfCancellationRequested();
            return found ? "waiting-for-worktree" : "waiting-for-ledger";
        }, ReadyAt, CancellationToken.None);

        Assert.Equal(26, seen);
        var receipt = JsonSerializer.SerializeToElement(store.Status(target), LedgerJson.Options).GetProperty("request");
        Assert.Equal(olderChatUsesCheckout ? "waiting-for-worktree" : "waiting-for-ledger", receipt.GetProperty("state").GetString());
    }

    [Fact]
    public async Task ArchiveAttemptStillTimesOutWhenHistoryStopsMakingProgress() {
        var chat = NewChat() with { WorkingDirectory = CreateDirectory("checkout") };
        var target = Guid.Parse(chat.Id);
        var clock = new FakeTimeProvider(ReadyAt);
        var store = new DeferredArchiveStore(Settings(), clock);
        await store.EnqueueAsync(target, chat, "completed-turn", null, [], CancellationToken.None);
        var seen = 0;
        await store.SweepAsync(async (_, attempt) => {
            await DeferredCodexArchive.FindThreadAsync((_, _, _, token) => {
                if (++seen == 1) {
                    clock.Advance(TimeSpan.FromSeconds(30));
                    return Task.FromResult(JsonSerializer.SerializeToElement(new {
                        data = Array.Empty<object>(), nextCursor = "first-page"
                    }));
                }

                clock.Advance(TimeSpan.FromSeconds(59));
                Assert.False(token.IsCancellationRequested);
                clock.Advance(TimeSpan.FromSeconds(2));
                Assert.True(token.IsCancellationRequested);
                token.ThrowIfCancellationRequested();
                return Task.FromResult(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>(), nextCursor = (string?)null }));
            }, new JsonObject(), _ => false, attempt.Token, attempt.ReportProgress);
            return "waiting-for-ledger";
        }, ReadyAt, CancellationToken.None);

        Assert.Equal(2, seen);
        var receipt = JsonSerializer.SerializeToElement(store.Status(target), LedgerJson.Options).GetProperty("request");
        Assert.Equal("archive-check-unavailable", receipt.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchiveReceiptUsesTheIndexedThreadAcrossModelProvidersAndChecksItsDirectory(bool sameCheckout) {
        var checkout = CreateDirectory("checkout");
        var archivedId = Guid.NewGuid();
        var attempt = new DeferredArchiveAttempt(CancellationToken.None, () => throw new InvalidOperationException(), () => { });
        var found = await DeferredCodexArchive.ArchiveListedAsync((_, filter, _, _) => {
            Assert.True(filter!["archived"]!.GetValue<bool>());
            Assert.Equal(archivedId.ToString("D"), Assert.Single(Assert.IsType<JsonArray>(filter["includedThreadIds"]))!.GetValue<string>());
            // Codex returns only the current provider when the filter is missing.
            var data = filter["modelProviders"] is JsonArray { Count: 0 }
                ? new[] { new { id = archivedId, cwd = sameCheckout ? checkout : checkout + "-other", modelProvider = "alternate" } }
                : [];
            return Task.FromResult(JsonSerializer.SerializeToElement(new { data, nextCursor = (string?)null }));
        }, archivedId, checkout, attempt);

        Assert.Equal(sameCheckout, found);
    }

    [Fact]
    public async Task RepeatedNativeHistoryCursorCannotProveTheCheckoutIsClear() {
        CreateDirectory("checkout");
        var page = JsonSerializer.SerializeToElement(new { data = Array.Empty<object>(), nextCursor = "repeated" });
        await Assert.ThrowsAsync<InvalidDataException>(() => DeferredCodexArchive.FindThreadAsync(
            (_, _, _, _) => Task.FromResult(page), new JsonObject(), _ => false, CancellationToken.None));
    }

    [Fact]
    public void EnqueueReadsTheOwningAgentsConfiguredCodexExecutable() {
        Directory.CreateDirectory(_root);
        var reporter = Path.Combine(_root, "reporter.json");
        var agent = Path.Combine(_root, "agent.json");
        var executable = Path.Combine(_root, "custom-codex");
        Assert.Equal("codex", ArchiveCleanupCommand.ConfiguredExecutable(reporter, "fixture", null));
        File.WriteAllText(agent, JsonSerializer.Serialize(new AgentSettings {
            MachineId = "fixture", ReporterConfig = reporter, CodexExecutable = executable,
            CoordinationConfig = Path.Combine(_root, "coordination.json"), StateDirectory = _root,
            WorkspaceRoot = _root, Capabilities = []
        }, LedgerJson.Options));
        Assert.Equal(executable, ArchiveCleanupCommand.ConfiguredExecutable(reporter, "fixture", null));
        Assert.Throws<InvalidDataException>(() => ArchiveCleanupCommand.ConfiguredExecutable(reporter, "other-machine", agent));
    }

    [Fact]
    public async Task ArchiveGuardDistinguishesAStoreFromAnUnavailableLocalStore() {
        Directory.CreateDirectory(_root);
        var settings = new AgentSettings {
            MachineId = "fixture", ReporterConfig = Path.Combine(_root, "reporter.json"),
            CoordinationConfig = Path.Combine(_root, "coordination.json"), StateDirectory = _root,
            WorkspaceRoot = _root, Capabilities = []
        };
        var id = Guid.NewGuid();
        var folder = LocalCoordination.Folder(settings);
        Assert.Null(await LocalCoordination.OpenExistingHostAsync(settings, CancellationToken.None));
        Assert.False(Directory.Exists(folder));
        Assert.False(await LocalCoordination.HasPendingCodexArchiveWorkAsync(settings, id, CancellationToken.None));
        File.WriteAllText(folder, "A store path cannot be a file.");
        await Assert.ThrowsAsync<IOException>(() => LocalCoordination.HasPendingCodexArchiveWorkAsync(settings, id, CancellationToken.None));
        File.Delete(folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "coordination.sqlite"), "Existing store without principals.");
        await Assert.ThrowsAsync<IOException>(() => LocalCoordination.HasPendingCodexArchiveWorkAsync(settings, id, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => LocalCoordination.OpenExistingHostAsync(settings, CancellationToken.None));
    }

    private AgentSessionState NewChat() {
        var worktree = CreateDirectory("worktree");
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: fixture");
        return new() {
            Provider = "codex", SessionSource = "desktop", ThreadSource = "user", SourceRootId = "local-profile",
            Id = Guid.NewGuid().ToString("D"), WorkingDirectory = worktree, ArchiveStateKnown = true, TurnOpen = false
        };
    }

    private string CreateDirectory(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private ReporterSettings Settings() => new() {
        Endpoint = "http://127.0.0.1:1", Token = new('t', 32), MachineId = "fixture", ReporterId = "reporter",
        SpoolDirectory = Path.Combine(_root, "spool")
    };

    private ArchiveCleanupStore NewStore(Action<string, string>? writeReceipt = null) => new(Settings(), writeReceipt);

    private void Capture(ArchiveCleanupStore store, AgentSessionState session, DateTimeOffset now) {
        _archives.Observe([session], now);
        store.Observe([session], _archives, now, now);
    }

    public void Dispose() {
        if (OperatingSystem.IsWindows()) {
            foreach (var repo in new[] { "git-primary", "assessment", Path.Combine("assessment", "nested") }) {
                var objects = Path.Combine(_root, repo, ".git", "objects");
                if (!Directory.Exists(objects)) continue;
                foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
        }
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
