using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record ScratchCleanupReceipt(Guid Id, string Machine, string Path, string State, string Next, string? Reason = null);

/// <summary>Host-local deletion of directories allocated for disposal by this Ledger agent.</summary>
internal sealed class ScratchCleanupStore(AgentSettings settings) {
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
        return receipt;
    }

    private ScratchCleanupReceipt Save(ScratchCleanupReceipt next) {
        LocalFiles.WriteAtomic(Ticket(next.Id), JsonSerializer.Serialize(next, LedgerJson.Options));
        return next;
    }

    internal ScratchCleanupReceipt Allocate() {
        var id = Guid.NewGuid();
        using var locked = Lock(id);
        EnsureDirectory(_data);
        Directory.CreateDirectory(Target(id));
        using (var marker = new FileStream(Path.Combine(Target(id), Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            marker.Write(id.ToByteArray());
            marker.Flush(flushToDisk: true);
        }
        return Save(View(id, "allocated", "Use this directory. When finished, request cleanup delete with this ID."));
    }

    internal ScratchCleanupReceipt Apply(Guid id, string action) {
        using var locked = Lock(id);
        var prior = Read(id);
        return (action, prior.State) switch {
            ("delete", "allocated" or "held" or "cancelled") =>
                Save(View(id, "queued", "The owning Ledger agent will verify and delete this scratch directory.")),
            ("delete", "held-claimed") =>
                Save(View(id, "deleting", "The owning Ledger agent will retry the claimed directory.")),
            ("cancel", "queued" or "held") =>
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
                if (job.State is "queued" or "claiming" or "deleting") Delete(job, token);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {
                AgentService.Log("scratch-cleanup-ticket-unavailable", id.ToString("N"));
            }
        }
    }

    private void Delete(ScratchCleanupReceipt job, CancellationToken token) {
        var id = job.Id;
        var target = Target(id);
        var retiring = Retiring(id);
        var pathState = ArchiveCleanupStore.PathState(target);
        var retiringState = ArchiveCleanupStore.PathState(retiring);
        var claimed = job.State is "claiming" or "deleting";
        if (pathState is not ("directory-present" or "absent") || retiringState is not ("directory-present" or "absent") ||
            pathState == "directory-present" && retiringState == "directory-present" ||
            job.State == "queued" && retiringState != "absent") {
            Save(View(id, claimed ? "held-claimed" : "held", "Inspect the exact directory and request delete again.", "path-identity-unconfirmed"));
            return;
        }

        try {
            // Validate the entire tree before moving it. The rename claims the exact original path, so a newly
            // created directory at that path is never used for deletion of a partially completed request.
            if (pathState == "directory-present") {
                if (claimed) throw new InvalidDataException("claim-not-confirmed");
                VerifyMarker(target, id);
                Inspect(target, token);
                VerifyMarker(target, id);
                Save(View(id, "claiming", "Ledger is claiming this directory for removal."));
                Directory.Move(target, retiring);
                claimed = true;
            }
            if (ArchiveCleanupStore.PathState(retiring) == "directory-present") {
                Save(View(id, "deleting", "Ledger is removing the claimed scratch directory."));
                VerifyMarker(retiring, id);
                Inspect(retiring, token);
                Remove(retiring, token);
            }
            if (ArchiveCleanupStore.PathState(target) != "absent" || ArchiveCleanupStore.PathState(retiring) != "absent")
                throw new InvalidDataException("removal-unconfirmed");
            Save(View(id, "deleted", "No further action."));
        } catch (InvalidDataException error) {
            Save(View(id, claimed ? "held-claimed" : "held", "Inspect the exact directory and resolve the hold before retrying.", error.Message));
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            var canRetry = claimed || ArchiveCleanupStore.PathState(retiring) == "directory-present";
            Save(View(id, canRetry ? "deleting" : "held", canRetry
                ? "Ledger will retry the claimed directory."
                : "Close any process using the directory, then request delete again.", "filesystem-busy"));
        }
    }

    private static void Inspect(string path, CancellationToken token, int depth = 0) {
        CheckDirectory(path, depth);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path)) {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("linked-content");
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("git-checkout-present");
            if (attributes.HasFlag(FileAttributes.Directory)) Inspect(entry, token, depth + 1);
        }
    }

    private static void Remove(string path, CancellationToken token, int depth = 0) {
        CheckDirectory(path, depth);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path)) {
            token.ThrowIfCancellationRequested();
            if (depth == 0 && Path.GetFileName(entry) == Marker) continue;
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("linked-content");
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("git-checkout-present");
            if (attributes.HasFlag(FileAttributes.Directory)) Remove(entry, token, depth + 1);
            else File.Delete(entry);
        }
        if (depth == 0) File.Delete(Path.Combine(path, Marker));
        Directory.Delete(path, recursive: false);
    }

    private static void VerifyMarker(string path, Guid id) {
        var marker = new FileInfo(Path.Combine(path, Marker));
        if (!marker.Exists || marker.Length != 16 || marker.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("scratch-identity-changed");
        using var stream = new FileStream(marker.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> bytes = stackalloc byte[16];
        stream.ReadExactly(bytes);
        if (new Guid(bytes) != id || stream.ReadByte() != -1) throw new InvalidDataException("scratch-identity-changed");
    }

    private static void CheckDirectory(string path, int depth) {
        if (depth > 64) throw new InvalidDataException("directory-too-deep");
        if (ArchiveCleanupStore.PathState(path) != "directory-present")
            throw new InvalidDataException("path-identity-unconfirmed");
        if (File.Exists(Path.Combine(path, "HEAD")) && Directory.Exists(Path.Combine(path, "objects")) &&
            Directory.Exists(Path.Combine(path, "refs"))) throw new InvalidDataException("git-checkout-present");
    }
}
