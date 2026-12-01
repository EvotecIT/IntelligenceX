using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record DeferredArchiveRequest(Guid RequestId, ArchiveCleanupRegistration Target, string TurnId,
    ArchiveCheckout? Checkout, string State = "queued", DateTimeOffset? RetryAtUtc = null, DateTimeOffset? ArchivedAtUtc = null) {
    internal bool Pending => State is not ("cancelled" or "checkpoint-changed" or "archived");
    internal bool MayHaveSent => State is "submitting" or "archive-unconfirmed";
}

internal readonly record struct DeferredArchiveAttempt(CancellationToken Token, Action RecordSending, Action ReportProgress);

/// <summary>One opt-in archive request per native chat on the machine that owns it.</summary>
internal sealed class DeferredArchiveStore(ReporterSettings settings, TimeProvider? clock = null) {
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
        IEnumerable<string> scratch, CancellationToken token) {
        if (!ArchiveCleanupStore.TryNormalize(session.WorkingDirectory, out var cwd) ||
            ArchiveCleanupStore.PathState(cwd) != "directory-present")
            throw new InvalidDataException("The chat's local working directory is unavailable.");
        var checkout = await ArchiveCheckout.CaptureAsync(cwd, token).ConfigureAwait(false);
        if (checkout is { Linked: true } && !ArchiveCheckout.SamePath(checkout.Root, cwd))
            throw new InvalidDataException("This chat's working directory is inside a linked checkout. Register only chats at their checkout root.");
        var target = ArchiveCleanupStore.Prepare(settings.MachineId, thread, session,
            worktree ?? (checkout is { Linked: true } ? checkout.Root : null), scratch, DateTimeOffset.UtcNow, allowNoTargets: true);
        if (target.Worktree is not null && (checkout is not { Linked: true } || !ArchiveCheckout.SamePath(target.Worktree, checkout.Root)))
            throw new InvalidDataException("The registered worktree does not match the native chat's checkout.");

        using var locked = Lock(thread);
        if (Read(thread) is { } prior && prior.Pending) {
            if (prior.Target.SourceRootId == target.SourceRootId && prior.TurnId == turnId && prior.Checkout == checkout &&
                prior.Target.Worktree == target.Worktree && prior.Target.Scratch.SequenceEqual(target.Scratch)) return prior;
            throw new InvalidDataException("This chat has a pending archive request. Check or cancel the exact request before replacing it.");
        }
        var job = new DeferredArchiveRequest(Guid.NewGuid(), target, turnId, checkout);
        Save(job);
        return job;
    }

    internal DeferredArchiveRequest Cancel(Guid thread, Guid request) {
        using var locked = Lock(thread);
        if (Read(thread) is not { } job || job.RequestId != request)
            throw new InvalidDataException("The exact archive request was not found.");
        if (job.State == "cancelled") return job;
        if (!job.Pending || job.MayHaveSent)
            throw new InvalidDataException("The archive was already attempted or has reached a final state.");
        job = job with { State = "cancelled", RetryAtUtc = null };
        Save(job);
        return job;
    }

    internal object? Status(Guid thread) {
        if (Read(thread) is not { } job) return null;
        ArchiveCleanupPath? worktree = job.ArchivedAtUtc is not null && job.Target.Worktree is { } path
            ? new(path, ArchiveCleanupStore.PathState(path)) : null;
        ArchiveCleanupPath[] scratch = job.ArchivedAtUtc is null ? [] : job.Target.Scratch.Select(target => new ArchiveCleanupPath(target,
            ArchiveCleanupStore.PathState(target))).ToArray();
        ArchiveCleanupPath? gitRegistration = job.ArchivedAtUtc is not null && job.Checkout is { Linked: true } checkout
            ? new(checkout.GitDirectory, ArchiveCleanupStore.PathState(checkout.GitDirectory)) : null;
        return new { request = job, worktree, gitRegistration, scratch };
    }

    internal async Task SweepAsync(Func<DeferredArchiveRequest, DeferredArchiveAttempt, Task<string>> process,
        DateTimeOffset now, CancellationToken token) {
        if (!Directory.Exists(_directory)) return;
        var ready = new List<(Guid Thread, Guid Request, DateTimeOffset At)>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json")) {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out var thread)) continue;
            try {
                if (Read(thread) is { Pending: true } job && job.Target.ThreadId == thread && job.Target.Machine == settings.MachineId &&
                    (job.RetryAtUtc is null || job.RetryAtUtc <= now)) ready.Add((thread, job.RequestId, job.RetryAtUtc ?? job.Target.ReadyAtUtc));
            } catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        }
        foreach (var next in ready.OrderBy(job => job.At).Take(4)) {
            token.ThrowIfCancellationRequested();
            try {
                using var locked = Lock(next.Thread);
                if (Read(next.Thread) is not { Pending: true } job || job.RequestId != next.Request ||
                    job.Target.ThreadId != next.Thread || job.Target.Machine != settings.MachineId || job.RetryAtUtc > now) continue;
                using var idle = new CancellationTokenSource(AttemptIdleTimeout, clock ?? TimeProvider.System);
                using var attemptStop = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
                var mayHaveSent = job.MayHaveSent;
                string state;
                try {
                    var attempt = new DeferredArchiveAttempt(attemptStop.Token, () => {
                        Save(job with { State = "submitting" });
                        mayHaveSent = true;
                    }, () => idle.CancelAfter(AttemptIdleTimeout));
                    state = await process(job, attempt).ConfigureAwait(false);
                } catch (Exception error) when (!token.IsCancellationRequested && error is IOException or TimeoutException or HttpRequestException or
                    OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException) {
                    state = mayHaveSent ? "archive-unconfirmed" : "archive-check-unavailable";
                }
                // Availability can change after a restart. Only positive archive evidence or a refusal
                // of a newly sent request can clear the persisted send marker.
                if (mayHaveSent && state != "archived" && (job.MayHaveSent || state != "waiting-for-writer"))
                    state = "archive-unconfirmed";
                Save(job with { State = state, ArchivedAtUtc = state == "archived" ? DateTimeOffset.UtcNow : null,
                    RetryAtUtc = state is "archived" or "checkpoint-changed" ? null : DateTimeOffset.UtcNow.AddMinutes(1) });
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
                AgentService.Log("deferred-archive-record-unavailable", next.Thread.ToString("D"));
            }
        }
    }
}
