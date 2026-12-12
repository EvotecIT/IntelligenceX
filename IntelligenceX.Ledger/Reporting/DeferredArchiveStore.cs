using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record DeferredArchiveRequest(Guid RequestId, ArchiveCleanupRegistration Target, string TurnId,
    ArchiveCheckout? Checkout, string State = "queued", DateTimeOffset? RetryAtUtc = null, DateTimeOffset? ArchivedAtUtc = null) {
    public bool DeleteWorktree { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HelperRetirement? Helper { get; init; }
    public string? WorktreeCleanup { get; init; }
    public Guid? WorktreeIdentity { get; init; }
    internal bool Pending => State is not ("cancelled" or "checkpoint-changed" or "archived");
    internal bool MayHaveSent => State is "submitting" or "archive-unconfirmed";
    internal bool CleanupPending => State == "archived" && DeleteWorktree && WorktreeCleanup is "queued" or "moving" or "waiting-native-worktree";
}

internal readonly record struct DeferredArchiveAttempt(CancellationToken Token, Action RecordSending, Action ReportProgress,
    Action? RecordMoving = null);

/// <summary>One opt-in archive request per native chat on the machine that owns it.</summary>
internal sealed class DeferredArchiveStore(ReporterSettings settings, TimeProvider? clock = null, string? codexHome = null) {
    private static readonly TimeSpan AttemptIdleTimeout = TimeSpan.FromSeconds(60);
    private readonly string _directory = Path.Combine(Path.GetFullPath(settings.SpoolDirectory), "deferred-archives");

    private string JobPath(Guid thread) => Path.Combine(_directory, thread.ToString("D") + ".json");
    private DeferredArchiveRequest? Read(Guid thread) => LocalFiles.ReadShared(JobPath(thread)) is { } json
        ? JsonSerializer.Deserialize<DeferredArchiveRequest>(json, LedgerJson.Options) : null;

    private FileStream Lock(Guid thread) {
        Directory.CreateDirectory(_directory);
        return new FileStream(JobPath(thread) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void Save(DeferredArchiveRequest job) =>
        LocalFiles.WriteAtomic(JobPath(job.Target.ThreadId), JsonSerializer.Serialize(job, LedgerJson.Options));

    internal async Task<DeferredArchiveRequest> EnqueueAsync(Guid thread, AgentSessionState session, string turnId, string? worktree,
        IEnumerable<string> scratch, CancellationToken token, bool deleteWorktree = false, HelperRetirement? helper = null) {
        if (!ArchiveCleanupStore.TryNormalize(session.WorkingDirectory, out var cwd) ||
            ArchiveCleanupStore.PathState(cwd) != "directory-present")
            throw new InvalidDataException("The chat's local working directory is unavailable.");
        if (helper is not null && (deleteWorktree || worktree is not null || scratch.Any() || !helper.ValidFor(thread, turnId) ||
            session.SourceRootId != DeferredCodexArchive.NativeSourceRoot() || !await helper.ConfirmAsync(cwd, token, codexHome).ConfigureAwait(false)))
            throw new InvalidDataException("The local helper, requester or completed turn does not match. No archive scheduled.");
        var checkout = await ArchiveCheckout.CaptureAsync(cwd, token).ConfigureAwait(false);
        if (checkout is { Linked: true } && !ArchiveCheckout.SamePath(checkout.Root, cwd))
            throw new InvalidDataException("This chat's working directory is inside a linked checkout. Register only chats at their checkout root.");
        var target = ArchiveCleanupStore.Prepare(settings.MachineId, thread, session,
            worktree ?? (checkout is { Linked: true } ? checkout.Root : null), scratch, DateTimeOffset.UtcNow, allowNoTargets: true, helper: helper);
        if (target.Worktree is not null && (checkout is not { Linked: true } || !ArchiveCheckout.SamePath(target.Worktree, checkout.Root)))
            throw new InvalidDataException("The registered worktree does not match the native chat's checkout.");
        if (deleteWorktree && target.Worktree is null)
            throw new InvalidDataException("Only the chat's exact linked Git worktree can be opted into deletion.");

        using var locked = Lock(thread);
        if (Read(thread) is { } prior && (prior.Pending || prior.CleanupPending ||
            prior.WorktreeCleanup is "recycled" or "held:worktree-move-unconfirmed" || Recovery(prior) is { State: not "absent" })) {
            if ((prior.Pending || prior.CleanupPending) && prior.Target.SourceRootId == target.SourceRootId && prior.TurnId == turnId && prior.Checkout == checkout &&
                prior.Target.Worktree == target.Worktree && prior.Target.Scratch.SequenceEqual(target.Scratch) &&
                prior.DeleteWorktree == deleteWorktree && prior.Helper == helper) return prior;
            throw new InvalidDataException("This chat has a pending archive or a retained worktree. Check the existing receipt before replacing it.");
        }
        Guid? identity = null;
        if (helper is null && checkout is { Linked: true }) {
            try { identity = checkout.SealDeletionIdentity(); }
            catch (Exception error) when (!deleteWorktree && error is IOException or InvalidDataException or UnauthorizedAccessException) {
                // Observation-only archives also support read-only worktrees.
            }
        }
        var job = new DeferredArchiveRequest(Guid.NewGuid(), target, turnId, checkout) {
            DeleteWorktree = deleteWorktree, WorktreeIdentity = identity, Helper = helper
        };
        Save(job);
        return job;
    }

    internal DeferredArchiveRequest Cancel(Guid thread, Guid request) {
        using var locked = Lock(thread);
        if (Read(thread) is not { } job || job.RequestId != request)
            throw new InvalidDataException("The exact archive request was not found.");
        if (job.State == "cancelled") return job;
        if (job.CleanupPending) {
            var retained = job.Checkout is { } checkout && job.WorktreeIdentity is { } identity &&
                checkout.RecoveryCheckout(identity) is not null;
            job = job with { WorktreeCleanup = retained ? "held:worktree-move-unconfirmed" : "cancelled", RetryAtUtc = null };
            Save(job);
            return job;
        }
        if (!job.Pending || job.MayHaveSent)
            throw new InvalidDataException("The archive was already attempted or has reached a final state.");
        job = job with { State = "cancelled", RetryAtUtc = null };
        Save(job);
        return job;
    }

    internal DeferredArchiveRequest? Inspect(Guid thread) => Read(thread);

    internal DeferredArchiveRequest RequestWorktreeDeletion(Guid thread, Guid request) {
        using var locked = Lock(thread);
        if (Read(thread) is not { } job || job.RequestId != request || job.State != "archived" ||
            job.Helper is not null || job.Checkout is not { Linked: true } || job.Target.Worktree is null)
            throw new InvalidDataException("A verified archive request for the exact linked worktree is required.");
        if (job.WorktreeIdentity is null)
            throw new InvalidDataException("This archive has no original worktree identity. Ask Ledger to observe the retained path.");
        if (job.CleanupPending || job.WorktreeCleanup is "deleted" or "recycled") return job;
        job = job with { DeleteWorktree = true, WorktreeCleanup = "queued", RetryAtUtc = null };
        Save(job);
        return job;
    }

    internal async Task<DeferredArchiveRequest> RestoreWorktreeAsync(Guid thread, Guid request, CancellationToken token) {
        using var locked = Lock(thread);
        if (Read(thread) is not { State: "archived", WorktreeCleanup: "recycled" or "restored" or "moving" or "cancelled" or "held:worktree-move-unconfirmed",
                Checkout: { Linked: true } checkout,
                WorktreeIdentity: { } identity } job || job.RequestId != request)
            throw new InvalidDataException("An exact recycled worktree request is required.");
        if (job.WorktreeCleanup == "restored") return job;
        await checkout.RestoreLinkedAsync(identity, token).ConfigureAwait(false);
        job = job with { WorktreeCleanup = "restored", RetryAtUtc = null };
        Save(job);
        return job;
    }

    private static ArchiveCleanupPath? Recovery(DeferredArchiveRequest job) {
        if (job.Checkout is not { Linked: true } checkout || job.WorktreeIdentity is not { } identity ||
            !job.DeleteWorktree || job.WorktreeCleanup == "restored") return null;
        var path = checkout.RecoveryCheckout(identity) ?? checkout.RecoveryPath(identity);
        return new(path, ArchiveCleanupStore.PathState(path));
    }

    internal object? Status(Guid thread) {
        if (Read(thread) is not { } job) return null;
        ArchiveCleanupPath? worktree = job.ArchivedAtUtc is not null && job.Target.Worktree is { } path
            ? new(path, ArchiveCleanupStore.PathState(path)) : null;
        ArchiveCleanupPath[] scratch = job.ArchivedAtUtc is null ? [] : job.Target.Scratch.Select(target => new ArchiveCleanupPath(target,
            ArchiveCleanupStore.PathState(target))).ToArray();
        ArchiveCleanupPath? gitRegistration = job.ArchivedAtUtc is not null && job.Checkout is { Linked: true } checkout
            ? new(checkout.GitDirectory, ArchiveCleanupStore.PathState(checkout.GitDirectory)) : null;
        return new { request = job, worktree, gitRegistration, recovery = Recovery(job), scratch };
    }

    internal object? Brief(Guid thread) {
        if (Read(thread) is not { } job) return null;
        var worktree = job.Target.Worktree is { } path ? ArchiveCleanupStore.PathState(path) : "not-registered";
        var registration = job.Checkout is { Linked: true } checkout
            ? ArchiveCleanupStore.PathState(checkout.GitDirectory) : "not-registered";
        var recovery = Recovery(job);
        var next = job.State switch {
            "waiting-for-writer" => "Ledger will retry when the native writer releases the chat.",
            "waiting-for-turn" or "waiting-for-descendants" or "waiting-for-goal" or "waiting-for-queue" or "waiting-for-ledger" =>
                "Let the chat finish its pending work.",
            "archive-unconfirmed" => "Ledger will recheck Codex for an archive receipt.",
            "checkout-publication-unconfirmed" => "Verify that origin still contains the registered commit.",
            "checkout-has-local-changes" => "Preserve the local changes, then check the registration again.",
            "archived" when job.WorktreeCleanup == "waiting-native-worktree" => "The owning Codex app manages this worktree. Ledger will check when it removes the checkout.",
            "archived" when job.CleanupPending => "Ledger will check and recycle the opted-in worktree.",
            "archived" when job.WorktreeCleanup == "recycled" => "The recovery worktree remains registered. Use archive-cleanup restore-worktree with this request ID to restore it.",
            "archived" when job.WorktreeCleanup == "restored" => "The worktree was restored.",
            "archived" when job.WorktreeCleanup == "held:worktree-move-unconfirmed" && recovery is { State: "directory-present" } =>
                "The directory was retained at the recovery path. Use archive-cleanup restore-worktree with this request ID.",
            "archived" when job.WorktreeCleanup == "deleted" && (worktree != "absent" || registration != "absent") =>
                "The worktree path or Git registration reappeared. Inspect the new checkout independently.",
            "archived" when job.WorktreeCleanup == "deleted" => "No further action.",
            "archived" when job.WorktreeCleanup?.StartsWith("held:", StringComparison.Ordinal) == true =>
                "Resolve the hold, then retry with archive-cleanup delete-worktree and this request ID.",
            "archived" when worktree == "directory-present" && job.WorktreeIdentity is null =>
                "The worktree is retained. This archive has no original worktree deletion identity.",
            "archived" when worktree == "directory-present" =>
                "The worktree is retained. To remove it, request archive-cleanup delete-worktree with this ID.",
            "archived" or "cancelled" => "No further action.",
            "checkpoint-changed" => "Check the latest chat and checkout before registering again.",
            _ => "Check archive-cleanup status for the current hold."
        };
        return new { id = job.RequestId, thread, machine = job.Target.Machine, state = job.State,
            worktree, gitRegistration = registration, recovery, cleanup = job.WorktreeCleanup, next };
    }

    internal async Task SweepAsync(Func<DeferredArchiveRequest, DeferredArchiveAttempt, Task<string>> process,
        DateTimeOffset now, CancellationToken token,
        Func<DeferredArchiveRequest, DeferredArchiveAttempt, Task<string>>? cleanup = null) {
        if (!Directory.Exists(_directory)) return;
        var ready = new List<(Guid Thread, Guid Request, DateTimeOffset At)>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json")) {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var thread)) continue;
            try {
                if (Read(thread) is { } job && (job.Pending || cleanup is not null && job.CleanupPending) &&
                    job.Target.ThreadId == thread && job.Target.Machine == settings.MachineId &&
                    (job.RetryAtUtc is null || job.RetryAtUtc <= now)) ready.Add((thread, job.RequestId, job.RetryAtUtc ?? job.Target.ReadyAtUtc));
            } catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        }
        foreach (var next in ready.OrderBy(job => job.At).Take(4)) {
            token.ThrowIfCancellationRequested();
            try {
                using var locked = Lock(next.Thread);
                if (Read(next.Thread) is not { } job || !(job.Pending || cleanup is not null && job.CleanupPending) || job.RequestId != next.Request ||
                    job.Target.ThreadId != next.Thread || job.Target.Machine != settings.MachineId || job.RetryAtUtc > now) continue;
                using var idle = new CancellationTokenSource(AttemptIdleTimeout, clock ?? TimeProvider.System);
                using var attemptStop = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
                var mayHaveSent = job.MayHaveSent;
                var moving = job.WorktreeCleanup == "moving";
                string state;
                try {
                    var attempt = new DeferredArchiveAttempt(attemptStop.Token, () => {
                        Save(job with { State = "submitting" });
                        mayHaveSent = true;
                    }, () => idle.CancelAfter(AttemptIdleTimeout), () => {
                        Save(job with { WorktreeCleanup = "moving" });
                        moving = true;
                    });
                    if (job.CleanupPending && cleanup is not null) {
                        var result = await cleanup(job, attempt).ConfigureAwait(false);
                        Save(job with { WorktreeCleanup = result,
                            RetryAtUtc = result == "waiting-native-worktree" ? now.AddMinutes(5) : null });
                        continue;
                    }
                    state = await process(job, attempt).ConfigureAwait(false);
                } catch (Exception error) when (!token.IsCancellationRequested && error is IOException or TimeoutException or HttpRequestException or
                    OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException) {
                    if (job.CleanupPending) {
                        Save(job with { WorktreeCleanup = moving ? "moving" : job.WorktreeCleanup,
                            RetryAtUtc = DateTimeOffset.UtcNow.AddMinutes(1) });
                        continue;
                    }
                    state = mayHaveSent ? "archive-unconfirmed" : "archive-check-unavailable";
                }
                // Only positive archive evidence, a writer refusal or a proven pre-transport failure
                // on this attempt can clear the persisted send marker.
                if (mayHaveSent && state != "archived" && (job.MayHaveSent || state is not ("waiting-for-writer" or "archive-not-sent")))
                    state = "archive-unconfirmed";
                Save(job with { State = state, ArchivedAtUtc = state == "archived" ? DateTimeOffset.UtcNow : null,
                    WorktreeCleanup = state == "archived" && job.DeleteWorktree ? "queued" : null,
                    RetryAtUtc = state is "archived" or "checkpoint-changed" ? null : DateTimeOffset.UtcNow.AddMinutes(1) });
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
                AgentService.Log("deferred-archive-record-unavailable", next.Thread.ToString("D"));
            }
        }
    }
}
