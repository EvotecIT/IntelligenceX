namespace IntelligenceX.Ledger.Reporting;

internal sealed record ScratchFinding(string Path, string Kind);
internal sealed record ScratchInspection(Guid Id, string State, ScratchFinding[] Findings, bool Truncated);

internal sealed partial class ScratchCleanupStore {
    // Diagnostic only. No classification confers permission to delete or runs Git in an untrusted tree.
    internal ScratchInspection Inspect(Guid id, CancellationToken token) {
        using var locked = Lock(id);
        var ticket = Read(id);
        var path = ticket.State switch {
            "held-claimed" => Retiring(id),
            "held" or "allocated" or "cancelled" => ticket.Path,
            _ => throw new InvalidDataException("scratch-inspection-unavailable")
        };
        CheckDirectory(path);
        VerifyMarker(path, id);
        var pending = new Stack<string>();
        pending.Push(path);
        var findings = new List<ScratchFinding>();
        var remaining = MaximumEntries;
        while (pending.TryPop(out var folder)) {
            CheckDirectory(folder);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0 || findings.Count >= 256) return Finish(true);
                string kind;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    kind = InternalLink(entry, path) ? "internal-link" : "unverified-link";
                else if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) {
                    kind = GitKind(entry, path);
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                } else {
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    continue;
                }
                findings.Add(new(Path.GetRelativePath(path, entry.FullName), kind));
            }
        }
        return Finish(false);

        ScratchInspection Finish(bool truncated) {
            CheckDirectory(path);
            VerifyMarker(path, id);
            return new(id, ticket.State, findings.ToArray(), truncated);
        }
    }

    private static bool Inside(string path, string root) {
        return path.StartsWith(root + Path.DirectorySeparatorChar, ArchiveCleanupStore.PathComparison);
    }

    private static bool InternalLink(FileSystemInfo entry, string root, bool background = false) {
        if (entry.LinkTarget is not { } target ||
            target.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("..")) return false;
        var path = Path.GetFullPath(target, Path.GetDirectoryName(entry.FullName)!);
        if (!Inside(path, root) || ArchiveCleanupStore.PathState(Path.GetDirectoryName(path)!, background) != "directory-present")
            return false;
        try { return !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string GitKind(FileSystemInfo entry, string root) {
        if (entry is FileInfo file) {
            if (file.Length is < 9 or > 4096) return "unknown-git-file";
            using var stream = file.OpenRead();
            Span<byte> bytes = stackalloc byte[4097];
            var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (count > 4096 || !bytes[..count].StartsWith("gitdir: "u8)) return "unknown-git-file";
            var target = System.Text.Encoding.UTF8.GetString(bytes[8..count]).Trim();
            if (target.Length == 0 || target.IndexOfAny(['\0','\r','\n']) >= 0) return "unknown-git-file";
            if (target.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
                return "unverified-git-pointer";
            var path = Path.GetFullPath(target, file.DirectoryName!);
            if (!Inside(path, root)) return "external-git-pointer";
            return ArchiveCleanupStore.PathState(path) switch {
                "absent" => "stale-git-pointer",
                "directory-present" => "git-pointer",
                _ => "unverified-git-pointer"
            };
        }
        CheckDirectory(entry.FullName);
        var head = Path.Combine(entry.FullName, "HEAD");
        var objects = Path.Combine(entry.FullName, "objects");
        var refs = Path.Combine(entry.FullName, "refs");
        if (ArchiveCleanupStore.PathState(objects) != "directory-present") return "unknown-git-directory";
        var hasHead = PlainFile(head);
        if (hasHead is false) return "incomplete-git-objects";
        if (hasHead is not true ||
            ArchiveCleanupStore.PathState(refs) != "directory-present") return "unknown-git-directory";
        var shallow = PlainFile(Path.Combine(entry.FullName, "shallow"));
        var info = ArchiveCleanupStore.PathState(Path.Combine(objects, "info"));
        var shared = info == "directory-present" ? PlainFile(Path.Combine(objects, "info", "alternates"))
            : info == "absent" ? false : (bool?)null;
        if (shallow is null || shared is null) return "unknown-git-directory";
        return shared.Value ? "shared-checkout" : shallow.Value ? "shallow-checkout" : "checkout";
    }

    private static bool? PlainFile(string path) {
        try {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 ? true : null;
        } catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    // Only the child build should inherit these values. No shutdown of shared processes.
    internal Dictionary<string, string> BuildEnvironment(Guid id, IntelligenceX.Ledger.Contracts.ScratchOwner? owner) {
        using var locked = Lock(id);
        var ticket = Read(id);
        if (ticket.State != "allocated" || ticket.Owner is null || ticket.Owner != owner)
            throw new InvalidDataException("scratch-build-owner-required");
        CheckDirectory(ticket.Path);
        VerifyMarker(ticket.Path, id);
        var temp = Path.Combine(ticket.Path, "build-temp");
        EnsureDirectory(temp);
        return new() {
            ["TEMP"] = temp, ["TMP"] = temp, ["TMPDIR"] = temp,
            ["UseSharedCompilation"] = "false", ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0"
        };
    }
}
