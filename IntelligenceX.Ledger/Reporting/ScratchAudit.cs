using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record CleanupLocation(string Name, string Kind, string Disposition, string? Request = null,
    string? Session = null, string[]? Contents = null);
internal sealed record CleanupAudit(CleanupLocation[] Locations, bool Incomplete);

internal sealed partial class ScratchCleanupStore {
    // Compare the physical roots with durable records. No Git processes, network calls or recursive disk walks.
    internal CleanupAudit Audit(CancellationToken token) {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scan = budget.Token;
        try {
            return MacVolumeScan.Read(settings.WorkspaceRoot, () => ReadLocations(scan), new CleanupAudit([], true),
                TimeSpan.FromSeconds(15));
        } finally { budget.Cancel(); }
    }

    private CleanupAudit ReadLocations(CancellationToken token) {
        var items = new List<CleanupLocation>();
        var incomplete = false;
        foreach (var root in new[] { settings.WorkspaceRoot, _data }) {
            var scratch = root == _data;
            try {
                var state = ArchiveCleanupStore.PathState(root, background: true);
                if (state == "absent" && scratch) continue;
                if (state != "directory-present") { incomplete = true; continue; }
                var scanned = 0;
                foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos()) {
                    token.ThrowIfCancellationRequested();
                    if (++scanned > 4096) { incomplete = true; break; }
                    if (!scratch && ArchiveCheckout.SamePath(entry.FullName, _data)) continue;
                    var kind = scratch ? "scratch" : "workspace";
                    try {
                        if (entry is not DirectoryInfo directory || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
                            items.Add(new(entry.Name, kind, "unverified-entry"));
                            continue;
                        }
                        items.Add(scratch ? AuditScratch(directory) : AuditHelper(directory, token));
                    } catch (Exception e) when (Unreadable(e) && !(e is IOException io && MacVolumeScan.IsTimeout(io))) {
                        incomplete = true;
                        items.Add(new(entry.Name, kind, "identity-unconfirmed"));
                    }
                }
            } catch (Exception e) when (Unreadable(e) && !(e is IOException io && MacVolumeScan.IsTimeout(io))) { incomplete = true; }
        }
        return new(items.ToArray(), incomplete);
    }

    private static bool Unreadable(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException;

    private CleanupLocation AuditScratch(DirectoryInfo directory) {
        var name = directory.Name;
        var suffix = Path.GetExtension(name);
        if (suffix is not ("" or ".retiring" or ".allocating" or ".finalizing") ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out var id))
            return new(name, "scratch", "untracked-directory");
        CheckDirectory(directory.FullName, background: true);
        CheckDirectory(_jobs, background: true);
        var ticket = Read(id);
        // A late process can recreate a temp path after the original marker was removed.
        // The name links it to historical evidence, never to the old ticket's delete authorization.
        if (ticket.State == "deleted") return new(name, "scratch", "deleted-but-present");
        if (suffix == ".finalizing") return new(name, "scratch", "final-claim-present");
        VerifyMarker(directory.FullName, id, background: true);
        var disposition = suffix == ".retiring" && ticket.State is not ("temporary-claim" or "claiming" or "deleting" or "held-claimed" or "finalizing" or "held-finalizing") ||
            suffix == ".allocating" && ticket.State != "allocating" ? "unexpected-staging" : ticket.State;
        return new(name, "scratch", disposition, Session: ticket.Owner?.SessionId.ToString());
    }

    private CleanupLocation AuditHelper(DirectoryInfo directory, CancellationToken token) {
        var path = directory.FullName;
        CheckDirectory(path, background: true);
        var marker = new FileInfo(Path.Combine(path, AgentService.WorkspaceMarker));
        if (!marker.Exists || marker.Length is <= 0 or > 4096 || marker.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return new(directory.Name, "workspace", "unverified-marker");
        using var json = JsonDocument.Parse(File.ReadAllBytes(marker.FullName));
        var request = json.RootElement.GetProperty("requestId").GetString();
        var generation = json.RootElement.GetProperty("generation").GetInt64();
        var grant = json.RootElement.GetProperty("grantId").GetString();
        if (string.IsNullOrEmpty(request) || string.IsNullOrEmpty(grant) ||
            directory.Name != AgentService.WorkspaceName(request, generation)) throw new InvalidDataException();
        var file = new FileInfo(RunRecord.FileFor(settings.StateDirectory, request, generation));
        CheckDirectory(file.DirectoryName!, background: true);
        // RunRecord.Load can quarantine damaged records. This audit must never mutate them.
        if (!file.Exists || file.Length is <= 0 or > 2_000_000 || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            JsonSerializer.Deserialize<RunRecord>(File.ReadAllBytes(file.FullName)) is not { } run ||
            run.RequestId != request || run.Generation != generation || run.GrantId != grant ||
            !ArchiveCheckout.SamePath(run.Workspace, path)) throw new InvalidDataException();
        var entries = directory.EnumerateFileSystemInfos().Where(e => e.Name != AgentService.WorkspaceMarker).Take(65).ToArray();
        var shapes = entries.Take(64).Select(e => {
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "linked-entry";
            if (e.Name == ".git") return "git-metadata";
            if (e is not DirectoryInfo) return "file";
            CheckDirectory(e.FullName, background: true);
            token.ThrowIfCancellationRequested();
            try {
                var git = File.GetAttributes(Path.Combine(e.FullName, ".git"));
                return git.HasFlag(FileAttributes.ReparsePoint) ? "linked-entry"
                    : git.HasFlag(FileAttributes.Directory) ? "clone" : "worktree-or-submodule";
            } catch (FileNotFoundException) { return "directory"; }
        }).Distinct(StringComparer.Ordinal).ToList();
        if (entries.Length > 64) shapes.Add("truncated");
        var disposition = run.Retired ? "retired-but-present" : run.Phase == "question" ? "pending-input" :
            run.Phase != "done" ? "active-or-interrupted" : entries.Length == 0 ? "await-retirement" :
            shapes.Any(s => s is "clone" or "git-metadata" or "worktree-or-submodule") ? "verify-publication" : "review-content";
        return new(directory.Name, "workspace", disposition, request, run.ThreadId, shapes.ToArray());
    }
}
