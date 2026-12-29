using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record ScratchCleanupReceipt(Guid Id, string Machine, string Path, string State, string Next, string? Reason = null,
    ScratchOwner? Owner = null, DateTimeOffset? CreatedUtc = null, string? TemporaryStamp = null);

internal sealed class ScratchAllocationInterrupted(Guid id, Exception cause) : IOException(
    $"Retry cleanup allocate --id {id:D} from the original native session with the same agent configuration.", cause) {
    internal Guid TicketId => id;
}

/// <summary>Host-local deletion of directories allocated for disposal by this Ledger agent.</summary>
internal sealed partial class ScratchCleanupStore(AgentSettings settings) {
    private const string Marker = ".ix-ledger-scratch";
    private readonly string _data = Path.GetFullPath(Path.Combine(settings.WorkspaceRoot, "ledger-scratch"));
    private readonly string _jobs = Path.GetFullPath(Path.Combine(settings.StateDirectory, "scratch-cleanup"));

    private string Ticket(Guid id) => Path.Combine(_jobs, id.ToString("N") + ".json");
    private string Target(Guid id) => Path.Combine(_data, id.ToString("N"));
    private string Retiring(Guid id) => Path.Combine(_data, id.ToString("N") + ".retiring");
    private ScratchCleanupReceipt View(Guid id, string state, string next, string? reason = null) =>
        new(id, settings.MachineId, Target(id), state, next, reason);

    private FileStream Lock(Guid id) {
        EnsureDirectory(_jobs);
        var path = Ticket(id) + ".lock";
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("linked-cleanup-ticket");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void EnsureDirectory(string path) {
        if (ArchiveCleanupStore.PathState(path) is not ("absent" or "directory-present"))
            throw new InvalidDataException("unsafe-cleanup-root");
        Directory.CreateDirectory(path);
        if (ArchiveCleanupStore.PathState(path) != "directory-present") throw new InvalidDataException("unsafe-cleanup-root");
    }

    private ScratchCleanupReceipt Read(Guid id) {
        var path = Ticket(id);
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("linked-cleanup-ticket");
        if (LocalFiles.ReadShared(path) is not { } json ||
            JsonSerializer.Deserialize<ScratchCleanupReceipt>(json, LedgerJson.Options) is not { } receipt ||
            receipt.Id != id || receipt.Machine != settings.MachineId || !ArchiveCheckout.SamePath(receipt.Path, Target(id)))
            throw new InvalidDataException("cleanup-ticket-not-found");
        return receipt with { Next = Guidance(receipt.Reason, receipt.Next) };
    }

    private ScratchCleanupReceipt Save(ScratchCleanupReceipt next) {
        if (next.State is not ("allocating" or "allocated")) {
            var original = Read(next.Id);
            next = next with { Owner = original.Owner, CreatedUtc = original.CreatedUtc };
        }
        LocalFiles.WriteAtomic(Ticket(next.Id), JsonSerializer.Serialize(next, LedgerJson.Options));
        return next;
    }

    internal ScratchCleanupReceipt Allocate(ScratchOwner? owner = null, Guid? operationId = null) {
        var id = operationId.HasValue && owner != null ? AllocationId(owner, operationId.Value) : Guid.NewGuid();
        using var locked = Lock(id);
        if (File.Exists(Ticket(id))) {
            return ResumeAllocation(Owned(Read(id), owner));
        }
        EnsureDirectory(_data);
        if (ArchiveCleanupStore.PathState(Target(id)) != "absent" || ArchiveCleanupStore.PathState(Retiring(id)) != "absent")
            throw new InvalidDataException("scratch-path-occupied");
        var intent = Save(View(id, "allocating", owner == null ? "Inspect the incomplete allocation on its owning machine." :
            $"Retry cleanup allocate --id {id:D} from the original session, or repeat the original MCP allocation.") with {
            Owner = owner, CreatedUtc = DateTimeOffset.UtcNow
        });
        return ResumeAllocation(intent);
    }

    // Unlike a new allocation, a ticket ID can only select a pre-existing, owned intent.
    internal ScratchCleanupReceipt RetryAllocation(Guid id, ScratchOwner? owner) {
        if (owner == null) throw new InvalidDataException("native-scratch-owner-required");
        if (id == Guid.Empty || !File.Exists(Ticket(id))) throw new InvalidDataException("cleanup-ticket-not-found");
        using var locked = Lock(id);
        var prior = Owned(Read(id), owner);
        if (prior.State is not ("allocating" or "allocated")) throw new InvalidDataException("allocation-not-retryable");
        return ResumeAllocation(prior);
    }

    private ScratchCleanupReceipt ResumeAllocation(ScratchCleanupReceipt prior) {
        if (prior.State == "allocated") {
            CheckDirectory(prior.Path);
            VerifyMarker(prior.Path, prior.Id);
        }
        if (prior.State != "allocating") return prior;
        try { return CompleteAllocation(prior); }
        catch (Exception error) when (prior.Owner != null && error is IOException or UnauthorizedAccessException) {
            throw new ScratchAllocationInterrupted(prior.Id, error);
        }
    }

    private ScratchCleanupReceipt CompleteAllocation(ScratchCleanupReceipt intent) {
        var id = intent.Id;
        var staging = intent.Path + ".allocating";
        EnsureDirectory(_data);
        if (ArchiveCleanupStore.PathState(Retiring(id)) != "absent" ||
            ArchiveCleanupStore.PathState(intent.Path + ".finalizing") != "absent") throw new InvalidDataException("scratch-path-occupied");
        if (ArchiveCleanupStore.PathState(intent.Path) == "absent") {
            if (ArchiveCleanupStore.PathState(staging) == "absent") {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
                else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            CheckDirectory(staging);
            // A crash between CreateNew and Write can leave an empty marker. Never write through an existing file.
            var entries = Directory.EnumerateFileSystemEntries(staging).Take(2).ToArray();
            var markerPath = Path.Combine(staging, Marker);
            if (entries.Length == 1 && entries[0] == markerPath &&
                new FileInfo(markerPath) is { Exists: true } file && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length == 0)
                File.Delete(markerPath);
            if (!Directory.EnumerateFileSystemEntries(staging).Any()) {
                using var marker = new FileStream(Path.Combine(staging, Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                marker.Write(id.ToByteArray());
                marker.Flush(flushToDisk: true);
            }
            VerifyMarker(staging, id);
            if (Directory.EnumerateFileSystemEntries(staging).Skip(1).Any()) throw new InvalidDataException("scratch-path-occupied");
            Directory.Move(staging, intent.Path);
        }
        if (ArchiveCleanupStore.PathState(staging) != "absent") throw new InvalidDataException("scratch-path-occupied");
        CheckDirectory(intent.Path);
        VerifyMarker(intent.Path, id);
        // The rename may have completed before an interrupted receipt write. Never adopt added files.
        if (Directory.EnumerateFileSystemEntries(intent.Path).Any(p => Path.GetFileName(p) != Marker))
            throw new InvalidDataException("scratch-path-occupied");
        return Save(intent with { State = "allocated", Next = "Use this directory. When finished, request cleanup delete with this ID." });
    }

    internal ScratchCleanupReceipt Apply(Guid id, string action, ScratchOwner? owner = null) {
        using var locked = Lock(id);
        var prior = Owned(Read(id), owner);
        return (action, prior.State) switch {
            ("delete", "allocated" or "held" or "cancelled") =>
                Save(View(id, "queued", "The owning Ledger agent will verify and delete this scratch directory.")),
            ("delete", "held-claimed") =>
                Save(View(id, "deleting", "The owning Ledger agent will retry the claimed directory.")),
            ("delete", "held-finalizing") =>
                Save(View(id, "finalizing", "The owning Ledger agent will verify the remaining empty directory.")),
            ("cancel", "queued" or "temporary" or "held") =>
                Save(View(id, "cancelled", "The directory is retained. Request delete again when it can be removed.")),
            _ => prior
        };
    }

    internal async Task RunAsync(CancellationToken token) {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do {
            try { Sweep(token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) {
                AgentService.Log("scratch-cleanup-unavailable", e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    internal void Sweep(CancellationToken token) {
        if (ArchiveCleanupStore.PathState(_jobs) != "directory-present") return;
        foreach (var file in Directory.EnumerateFiles(_jobs, "*.json")) {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            try {
                using var locked = Lock(id);
                var job = Read(id);
                if (job.State is "temporary" or "temporary-claim" or "queued" or "claiming" or "deleting" or "finalizing") Delete(job, token);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {
                AgentService.Log("scratch-cleanup-ticket-unavailable", id.ToString("N"));
            }
        }
    }

    private void Delete(ScratchCleanupReceipt job, CancellationToken token) {
        var id = job.Id;
        var target = Target(id);
        var retiring = Retiring(id);
        // A crash between the exclusive Unix root claim and rmdir needs inspection. Never resume
        // unrestricted cleanup or report a missing .retiring path as success in that case.
        var finalClaim = target + ".finalizing";
        if (ArchiveCleanupStore.PathState(finalClaim) != "absent") {
            Save(View(id, "held-claimed", "Inspect the .finalizing directory before retrying.", "final-claim-present"));
            return;
        }
        var pathState = ArchiveCleanupStore.PathState(target);
        var retiringState = ArchiveCleanupStore.PathState(retiring);
        var finalizing = job.State == "finalizing";
        var claimed = job.State is "deleting" or "finalizing" ||
            job.State is "claiming" or "temporary-claim" && retiringState == "directory-present";
        if (pathState is not ("directory-present" or "absent") || retiringState is not ("directory-present" or "absent") ||
            pathState == "directory-present" && retiringState == "directory-present" ||
            job.State is "queued" or "temporary" && retiringState != "absent") {
            Save(View(id, finalizing ? "held-finalizing" : claimed ? "held-claimed" : "held",
                "Inspect the exact directory and request delete again.", "path-identity-unconfirmed"));
            return;
        }

        try {
            var automatic = job.State is "temporary" or "temporary-claim";
            OwnedDirectoryRemoval.TemporaryTree? CheckTemporary(string path) {
                if (!automatic) return null;
                var tree = new OwnedDirectoryRemoval.TemporaryTree(MaximumEntries);
                if (job.TemporaryStamp == null || job.TemporaryStamp != TemporaryStamp(job, path, token, tree))
                    throw new InvalidDataException("temporary-content-changed");
                return tree;
            }
            // The rename claims the exact original path, so a newly
            // created directory at that path is never used for deletion of a partially completed request.
            if (pathState == "directory-present") {
                if (claimed) throw new InvalidDataException("claim-not-confirmed");
                VerifyMarker(target, id);
                CheckTemporary(target);
                Save(job with { State = automatic ? "temporary-claim" : "claiming", Next = "Ledger is claiming this directory for removal." });
                Directory.Move(target, retiring);
                claimed = true;
            }
            var retiringPresent = ArchiveCleanupStore.PathState(retiring) == "directory-present";
            if (automatic && !retiringPresent) throw new InvalidDataException("temporary-removal-unconfirmed");
            if (!finalizing && retiringPresent) {
                var tree = CheckTemporary(retiring);
                if (!automatic) Save(View(id, "deleting", "Ledger is removing the claimed scratch directory."));
                OwnedDirectoryRemoval.Apply(retiring, id, Marker, finalizing: false, token, temporary: tree);
                if (tree != null) {
                    // A restart must repeat the automatic checks or hold, never resume unrestricted finalization.
                    OwnedDirectoryRemoval.Apply(retiring, id, Marker, finalizing: true, token, temporary: tree);
                } else {
                    Save(View(id, "finalizing", "Ledger is removing the identity marker and the empty directory."));
                    finalizing = true;
                }
            }
            if (finalizing) {
                // A restart after a missing removal receipt cannot prove which directory disappeared.
                if (ArchiveCleanupStore.PathState(retiring) != "directory-present")
                    throw new InvalidDataException("removal-unconfirmed");
                OwnedDirectoryRemoval.Apply(retiring, id, Marker, finalizing: true, token);
            }
            if (ArchiveCleanupStore.PathState(target) != "absent" || ArchiveCleanupStore.PathState(retiring) != "absent" ||
                ArchiveCleanupStore.PathState(finalClaim) != "absent")
                throw new InvalidDataException("removal-unconfirmed");
            Save(View(id, "deleted", "No further action."));
        } catch (InvalidDataException error) {
            Save(View(id, finalizing ? "held-finalizing" : claimed ? "held-claimed" : "held",
                "Inspect the exact directory and resolve the hold before retrying.", error.Message));
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            if (!finalizing && job.State is ("temporary" or "temporary-claim")) {
                Save(View(id, claimed ? "held-claimed" : "held", "Inspect this temporary directory before removing it.", "filesystem-busy"));
                return;
            }
            var canRetry = claimed || ArchiveCleanupStore.PathState(retiring) == "directory-present";
            Save(View(id, finalizing ? "finalizing" : canRetry ? "deleting" : "held", canRetry
                ? "Ledger will retry the claimed directory."
                : "Close any process using the directory, then request delete again.", "filesystem-busy"));
        }
    }

    private static void VerifyMarker(string path, Guid id, bool background = false) {
        var marker = new FileInfo(Path.Combine(path, Marker));
        if (background && OperatingSystem.IsMacOS()) {
            try { _ = File.GetAttributes(marker.FullName); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
                throw new InvalidDataException("scratch-identity-changed");
            }
        }
        if (!marker.Exists || marker.Length != 16 || marker.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("scratch-identity-changed");
        using var stream = new FileStream(marker.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> bytes = stackalloc byte[16];
        stream.ReadExactly(bytes);
        if (new Guid(bytes) != id || stream.ReadByte() != -1) throw new InvalidDataException("scratch-identity-changed");
    }

    private static void CheckDirectory(string path, bool background = false) {
        if (ArchiveCleanupStore.PathState(path, background) != "directory-present")
            throw new InvalidDataException("path-identity-unconfirmed");
    }
}
