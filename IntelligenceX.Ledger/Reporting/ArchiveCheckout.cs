namespace IntelligenceX.Ledger.Reporting;

/// <summary>The exact checkout recorded for an archive request.</summary>
internal sealed record ArchiveCheckout(string Root, string Head, string GitDirectory, bool Linked) {
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);
    private const string CleanupIdentityFile = "ix-ledger-cleanup-id";

    internal static bool SamePath(string? first, string second) => ArchiveCleanupStore.TryNormalize(first, out var a) &&
        ArchiveCleanupStore.TryNormalize(second, out var b) && string.Equals(a, b, ArchiveCleanupStore.PathComparison);

    internal static async Task<ArchiveCheckout?> CaptureAsync(string cwd, CancellationToken token) {
        // A failed Git process is not evidence that a directory is outside a repository.
        for (var directory = new DirectoryInfo(cwd); directory is not null; directory = directory.Parent) {
            var marker = Path.Combine(directory.FullName, ".git");
            FileAttributes kind;
            try { kind = File.GetAttributes(marker); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if (kind.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Git metadata is a linked path.");
            var captured = await ReporterWorkspaceCache.GitAsync(cwd,
                ["rev-parse", "--path-format=absolute", "--show-toplevel", "HEAD", "--git-dir", "--git-common-dir"], token, GitTimeout)
                .ConfigureAwait(false);
            var identity = (captured ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (identity.Length != 4 || !SamePath(identity[0], directory.FullName) || !Commit(identity[1]) ||
                !ArchiveCleanupStore.TryNormalize(identity[2], out var gitDir) || !ArchiveCleanupStore.TryNormalize(identity[3], out var commonDir))
                throw new InvalidDataException("The checkout identity is unavailable.");
            return new(directory.FullName, identity[1], gitDir, !SamePath(gitDir, commonDir));
        }
        return null;
    }

    private static bool Commit(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    internal async Task<string?> LocalChangesHoldAsync(CancellationToken token) {
        var status = await ReporterWorkspaceCache.GitAsync(Root,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"], token, GitTimeout).ConfigureAwait(false);
        return status switch { null => "checkout-status-unavailable", "" => null, _ => "checkout-has-local-changes" };
    }

    internal Guid SealDeletionIdentity() {
        if (!Linked || ArchiveCleanupStore.PathState(GitDirectory) != "directory-present")
            throw new InvalidDataException("The worktree registration is unavailable.");
        var path = Path.Combine(GitDirectory, CleanupIdentityFile);
        var existing = ReadDeletionIdentity();
        if (existing is { } id) return id;
        id = Guid.NewGuid();
        try {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(id.ToByteArray());
            stream.Flush(flushToDisk: true);
            return id;
        } catch (IOException) {
            return ReadDeletionIdentity() ?? throw new InvalidDataException("The worktree registration identity is unavailable.");
        }
    }

    internal Guid? ReadDeletionIdentity() {
        if (!Linked || ArchiveCleanupStore.PathState(GitDirectory) != "directory-present") return null;
        var path = Path.Combine(GitDirectory, CleanupIdentityFile);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length != 16 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> bytes = stackalloc byte[16];
        stream.ReadExactly(bytes);
        var identity = new Guid(bytes);
        return identity == Guid.Empty ? null : identity;
    }

    internal async Task<string> RemoveLinkedAsync(Guid identity, DeferredArchiveAttempt attempt) {
        var token = attempt.Token;
        if (!Linked || ReadDeletionIdentity() != identity || await CaptureAsync(Root, token).ConfigureAwait(false) != this)
            return "held:checkout-changed";
        var common = (await ReporterWorkspaceCache.GitAsync(Root,
            ["rev-parse", "--path-format=absolute", "--git-common-dir"], token, GitTimeout).ConfigureAwait(false))?.Trim();
        if (!ArchiveCleanupStore.TryNormalize(common, out var commonDirectory) ||
            ArchiveCleanupStore.PathState(commonDirectory) != "directory-present" ||
            ArchiveCleanupStore.PathState(GitDirectory) != "directory-present" ||
            !SamePath(Path.GetDirectoryName(GitDirectory), Path.Combine(commonDirectory, "worktrees")) ||
            ArchiveCleanupStore.Contains(Root, commonDirectory))
            return "held:git-registration-unconfirmed";

        var status = await ReporterWorkspaceCache.GitAsync(Root,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching", "--ignore-submodules=none"],
            token, GitTimeout).ConfigureAwait(false);
        if (status is null) return "held:checkout-status-unavailable";
        if (status.Length > 0) return "held:checkout-has-local-or-ignored-files";
        var index = await ReporterWorkspaceCache.GitAsync(Root,
            ["ls-files", "-v", "-z", "--cached"], token, GitTimeout).ConfigureAwait(false);
        if (index is null) return "held:git-index-unavailable";
        if (index.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(entry => entry[0] == 'S' || char.IsAsciiLetterLower(entry[0])))
            return "held:checkout-has-hidden-index-paths";
        if (ReadDeletionIdentity() != identity) return "held:checkout-changed";
        attempt.ReportProgress();
        token.ThrowIfCancellationRequested();
        // Git removes its own registration. Never force removal, delete a branch, or prune other worktrees.
        await ReporterWorkspaceCache.GitAsync(commonDirectory, ["--git-dir=" + commonDirectory, "worktree", "remove", "--", Root],
            token, GitTimeout).ConfigureAwait(false);
        return IsRemoved() ? "deleted" : "held:git-removal-unconfirmed";
    }

    internal bool IsRemoved() => ArchiveCleanupStore.PathState(Root) == "absent" &&
        ArchiveCleanupStore.PathState(GitDirectory) == "absent";

    internal async Task<string?> HoldAsync(DeferredArchiveAttempt attempt) {
        var token = attempt.Token;
        if (await LocalChangesHoldAsync(token).ConfigureAwait(false) is { } hold) return hold;
        attempt.ReportProgress();
        var tracked = await ReporterWorkspaceCache.GitAsync(Root,
            ["for-each-ref", "--contains", Head, "--format=%(refname)", "refs/remotes/origin/"], token, GitTimeout).ConfigureAwait(false);
        const string prefix = "refs/remotes/origin/";
        var refs = (tracked ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name != prefix + "HEAD")
            .Select(name => "refs/heads/" + name[prefix.Length..]).Take(24).ToArray();
        if (refs.Length == 0) return "checkout-publication-unconfirmed";
        attempt.ReportProgress();
        var published = await ReporterWorkspaceCache.GitAsync(Root,
            ["-c", "credential.interactive=never", "-c", "core.sshCommand=ssh -o BatchMode=yes -o StrictHostKeyChecking=yes",
                "ls-remote", "--refs", "origin", .. refs], token, GitTimeout, nonInteractive: true).ConfigureAwait(false);
        if (published is null) return "checkout-publication-unconfirmed";
        attempt.ReportProgress();
        foreach (var line in published.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            var columns = line.Split('\t');
            if (columns.Length != 2 || !refs.Contains(columns[1], StringComparer.Ordinal) || !Commit(columns[0])) continue;
            if (await ReporterWorkspaceCache.GitAsync(Root, ["merge-base", "--is-ancestor", Head, columns[0]], token, GitTimeout).ConfigureAwait(false) is not null)
                return null;
            // Each candidate is checked once and the ref list is bounded.
            attempt.ReportProgress();
        }
        return "checkout-publication-unconfirmed";
    }
}
