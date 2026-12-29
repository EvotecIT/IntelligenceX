namespace IntelligenceX.Ledger.Reporting;

/// <summary>The exact checkout recorded for an archive request.</summary>
internal sealed record ArchiveCheckout(string Root, string Head, string GitDirectory, bool Linked) {
    /// <summary>How long one Git command may take. Only tests change it. It isn't part of the record, which is
    /// stored and compared.</summary>
    internal static TimeSpan GitTimeout { get; set; } = TimeSpan.FromSeconds(10);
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

    internal async Task<string?> ContentHoldAsync(CancellationToken token) {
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
        // The parent status cannot account for ignored content or hidden index entries inside a gitlink.
        var modes = await ReporterWorkspaceCache.GitAsync(Root,
            ["ls-files", "--format=%(objectmode)", "--cached"], token, GitTimeout).ConfigureAwait(false);
        if (modes is null) return "held:git-index-unavailable";
        if (modes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains("160000"))
            return "held:submodule-content-unconfirmed";
        return null;
    }

    /// <summary>Operator-selected trusted checkout only. A published head still requires ownership and retention review.</summary>
    internal async Task<string> AssessAsync(CancellationToken token) {
        if (await ContentHoldAsync(token).ConfigureAwait(false) is { } content) return content;
        if (!Linked) {
            var refs = await ReporterWorkspaceCache.GitAsync(Root,
                ["for-each-ref", "--format=%(refname)"], token, GitTimeout);
            var locations = await ReporterWorkspaceCache.GitAsync(Root, ["worktree", "list", "--porcelain", "-z"], token, GitTimeout);
            if (refs == null || locations == null) return "held:checkout-refs-unavailable";
            if (locations.Split('\0').Count(s => s.StartsWith("worktree ", StringComparison.Ordinal)) != 1)
                return "held:other-worktrees";
            if (refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(r =>
                !r.StartsWith("refs/heads/", StringComparison.Ordinal) && !r.StartsWith("refs/remotes/origin/", StringComparison.Ordinal)))
                return "held:local-refs";
            var others = await ReporterWorkspaceCache.OriginalHistoryAsync(Root,
                ["for-each-ref", "--no-merged=HEAD", "--format=%(refname)", "refs/heads"], token, GitTimeout);
            if (others is not "") return "held:other-branch-unconfirmed";
        }
        if (await HoldAsync(new(token, () => { }, () => { })).ConfigureAwait(false) is { } hold) return "held:" + hold;
        if (await CaptureAsync(Root, token).ConfigureAwait(false) != this || await ContentHoldAsync(token).ConfigureAwait(false) != null)
            return "held:checkout-changed";
        return "published-head-review-ownership";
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

    internal string RecoveryPath(Guid identity) => Path.Combine(Path.GetDirectoryName(Root)!, ".ix-ledger-recovery-" + identity.ToString("N"));

    internal string ObservedRecoveryPath(Guid identity) {
        var recovery = RecoveryPath(identity);
        if (RegisteredGitFile() is not { } registered) return RecoveryCheckout(identity) ?? recovery;
        var name = Path.GetFileName(Root);
        // Git interprets a newly created destination directory as a parent. These are the only alternate paths that
        // our move or restore can select; the registration must point to the exact candidate before we use it.
        foreach (var candidate in new[] { Path.Combine(recovery, name), Path.Combine(Root, Path.GetFileName(recovery)), Path.Combine(Root, name) })
            if (SamePath(registered, Path.Combine(candidate, ".git"))) return candidate;
        return RecoveryCheckout(identity) ?? recovery;
    }

    private string? RegisteredGitFile() {
        if (ArchiveCleanupStore.PathState(GitDirectory) != "directory-present") return null;
        var value = ReadGitPointer(Path.Combine(GitDirectory, "gitdir"));
        return value is null ? null : Path.GetFullPath(value, GitDirectory);
    }

    private static string? ReadGitPointer(string path) {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 16_384 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        var value = File.ReadAllText(file.FullName).TrimEnd('\r', '\n');
        return value.Length > 0 && !value.Any(char.IsControl) ? value : null;
    }

    internal string? RecoveryCheckout(Guid identity) {
        if (ReadDeletionIdentity() != identity) return null;
        var recovery = RecoveryPath(identity);
        var candidates = new[] { recovery, Path.Combine(recovery, Path.GetFileName(Root)),
            Path.Combine(Root, Path.GetFileName(recovery)), Path.Combine(Root, Path.GetFileName(Root)), Root };
        var registered = RegisteredGitFile();
        var registeringOriginal = SamePath(registered, Path.Combine(Root, ".git")) && ArchiveCleanupStore.PathState(Root) == "absent";
        var interruptedRestore = InterruptedRestoreSource(identity, registered) is not null;
        var exact = candidates.Where(path => PointsToWorktree(path) &&
            (!SamePath(path, Root) && (SamePath(registered, Path.Combine(path, ".git")) ||
                registeringOriginal && ArchiveCleanupStore.Contains(recovery, path)) ||
                interruptedRestore && ArchiveCleanupStore.Contains(Root, path))).ToArray();
        return exact.Length == 1 ? exact[0] : null;
    }

    private string? InterruptedRestoreSource(Guid identity, string? registered) {
        var recovery = RecoveryPath(identity);
        return new[] { recovery, Path.Combine(recovery, Path.GetFileName(Root)) }.FirstOrDefault(candidate =>
            SamePath(registered, Path.Combine(candidate, ".git")) && ArchiveCleanupStore.PathState(candidate) == "absent");
    }

    private bool PointsToWorktree(string path) {
        if (ArchiveCleanupStore.PathState(path) != "directory-present" ||
            ReadGitPointer(Path.Combine(path, ".git")) is not { } marker ||
            !marker.StartsWith("gitdir: ", StringComparison.Ordinal)) return false;
        var pointer = marker[8..];
        return pointer.Length > 0 && (SamePath(Path.GetFullPath(pointer, path), GitDirectory) ||
            SamePath(Path.GetFullPath(pointer, Root), GitDirectory));
    }

    internal async Task<string> RecycleLinkedAsync(Guid identity, DeferredArchiveAttempt attempt,
        Func<CancellationToken, Task<bool>>? workspaceInUse = null) {
        var token = attempt.Token;
        var recovery = ObservedRecoveryPath(identity);
        if (ArchiveCleanupStore.PathState(Root) == "absent" && ArchiveCleanupStore.PathState(recovery) == "directory-present")
            return await VerifyMoveAsync(recovery, identity, workspaceInUse, token).ConfigureAwait(false);
        if (ArchiveCleanupStore.PathState(recovery) != "absent") return "held:worktree-recovery-conflict";
        if (!Linked || ReadDeletionIdentity() != identity || await CaptureAsync(Root, token).ConfigureAwait(false) != this)
            return "held:checkout-changed";
        if (await CommonDirectoryAsync(Root, token).ConfigureAwait(false) is not { } commonDirectory)
            return "held:git-registration-unconfirmed";

        if (await ContentHoldAsync(token).ConfigureAwait(false) is { } contentHold) return contentHold;
        attempt.ReportProgress();
        if (ReadDeletionIdentity() != identity || await CaptureAsync(Root, token).ConfigureAwait(false) != this)
            return "held:checkout-changed";
        if (workspaceInUse is not null && await workspaceInUse(token).ConfigureAwait(false)) return "held:worktree-in-use";
        token.ThrowIfCancellationRequested();
        attempt.RecordMoving?.Invoke();
        // A shell may still write files after the final check. Move the entire checkout with its Git registration so
        // those bytes and any new detached commits remain recoverable, even if the Git process is interrupted.
        await ReporterWorkspaceCache.GitAsync(commonDirectory, ["--git-dir=" + commonDirectory, "worktree", "move", "--", Root, recovery],
            token, GitTimeout).ConfigureAwait(false);
        return await VerifyMoveAsync(ObservedRecoveryPath(identity), identity, workspaceInUse, token).ConfigureAwait(false);
    }

    private async Task<string> VerifyMoveAsync(string recovery, Guid identity, Func<CancellationToken, Task<bool>>? workspaceInUse,
        CancellationToken token) {
        if (!await VerifyRecoveryAsync(recovery, identity, token).ConfigureAwait(false)) return "held:worktree-move-unconfirmed";
        // Native attachment lookups cannot lock a path. Return the exact checkout if an owner appeared during the move.
        if (workspaceInUse is null || !await workspaceInUse(token).ConfigureAwait(false)) return "recycled";
        try {
            await RestoreLinkedAsync(identity, token).ConfigureAwait(false);
            return "held:worktree-in-use";
        } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) {
            return "held:worktree-move-unconfirmed";
        }
    }

    internal async Task RestoreLinkedAsync(Guid identity, CancellationToken token) {
        var recovery = ObservedRecoveryPath(identity);
        if (RecoveryCheckout(identity) is { } movedBack && ArchiveCleanupStore.Contains(Root, movedBack) &&
            InterruptedRestoreSource(identity, RegisteredGitFile()) is { } previous) {
            // The interrupted restore left the registration at the old recovery path. Return the exact checkout there
            // without replacing anything, then let Git complete a restore when the original path is available.
            token.ThrowIfCancellationRequested();
            Directory.Move(movedBack, previous);
            if (!await IsExactLocationAsync(previous, identity, token).ConfigureAwait(false) || !SamePath(movedBack, Root))
                throw new InvalidDataException("The worktree was retained at its recovery path. Verify the registration and original directory before retrying.");
            recovery = previous;
        }
        if (ArchiveCleanupStore.Contains(Root, recovery) && !SamePath(Root, recovery) &&
            await IsExactLocationAsync(recovery, identity, token).ConfigureAwait(false) &&
            await CommonDirectoryAsync(recovery, token).ConfigureAwait(false) is { } interruptedCommon) {
            var holding = RecoveryPath(identity);
            if (ArchiveCleanupStore.PathState(holding) == "directory-present") holding = Path.Combine(holding, Path.GetFileName(Root));
            if (ArchiveCleanupStore.PathState(holding) == "absent")
                await ReporterWorkspaceCache.GitAsync(interruptedCommon,
                    ["--git-dir=" + interruptedCommon, "worktree", "move", "--", recovery, holding], token, GitTimeout).ConfigureAwait(false);
            throw new InvalidDataException("The original path was recreated. The worktree remains recoverable. Check the recovery path before retrying.");
        }
        if (await IsExactLocationAsync(Root, identity, token).ConfigureAwait(false) && RecoveryCheckout(identity) is null) return;
        // Git can stop after its rename and before updating the registration. Move back only if both links still
        // identify this registration, there is exactly one recovery checkout, and the original path is free.
        if (SamePath(RegisteredGitFile(), Path.Combine(Root, ".git")) && RecoveryCheckout(identity) is { } interrupted &&
            ArchiveCleanupStore.PathState(Root) == "absent") {
            token.ThrowIfCancellationRequested();
            Directory.Move(interrupted, Root);
            if (await IsExactLocationAsync(Root, identity, token).ConfigureAwait(false)) return;
            throw new InvalidDataException("The directory was returned but Git could not confirm the original worktree registration.");
        }
        if (!await VerifyRecoveryAsync(recovery, identity, token).ConfigureAwait(false) ||
            await CommonDirectoryAsync(recovery, token).ConfigureAwait(false) is not { } common)
            throw new InvalidDataException("The original path and the exact recovery worktree could not be verified.");
        await ReporterWorkspaceCache.GitAsync(common, ["--git-dir=" + common, "worktree", "move", "--", recovery, Root],
            token, GitTimeout).ConfigureAwait(false);
        if (await IsExactLocationAsync(Root, identity, token).ConfigureAwait(false) && RecoveryCheckout(identity) is null) return;
        var nested = Path.Combine(Root, Path.GetFileName(recovery));
        if (ArchiveCleanupStore.PathState(recovery) == "absent" && await IsExactLocationAsync(nested, identity, token).ConfigureAwait(false))
            await ReporterWorkspaceCache.GitAsync(common, ["--git-dir=" + common, "worktree", "move", "--", nested, recovery],
                token, GitTimeout).ConfigureAwait(false);
        throw new InvalidDataException("Git could not confirm restoration. Check the recovery path before retrying.");
    }

    private async Task<bool> VerifyRecoveryAsync(string recovery, Guid identity, CancellationToken token) =>
        ArchiveCleanupStore.PathState(Root) == "absent" && await IsExactLocationAsync(recovery, identity, token).ConfigureAwait(false);

    private async Task<bool> IsExactLocationAsync(string path, Guid identity, CancellationToken token) {
        if (ArchiveCleanupStore.PathState(path) != "directory-present" || ReadDeletionIdentity() != identity ||
            await CaptureAsync(path, token).ConfigureAwait(false) is not { Linked: true } current || !SamePath(current.GitDirectory, GitDirectory) ||
            await CommonDirectoryAsync(path, token).ConfigureAwait(false) is not { } common) return false;
        var output = await ReporterWorkspaceCache.GitAsync(common, ["--git-dir=" + common, "worktree", "list", "--porcelain", "-z"],
            token, GitTimeout).ConfigureAwait(false);
        var registered = (output ?? "").Split('\0').Where(value => value.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(value => value[9..]).ToArray();
        return registered.Any(value => SamePath(value, path)) && (SamePath(path, Root) || !registered.Any(value => SamePath(value, Root)));
    }

    private async Task<string?> CommonDirectoryAsync(string path, CancellationToken token) {
        var common = (await ReporterWorkspaceCache.GitAsync(path,
            ["rev-parse", "--path-format=absolute", "--git-common-dir"], token, GitTimeout).ConfigureAwait(false))?.Trim();
        return ArchiveCleanupStore.TryNormalize(common, out var directory) &&
            ArchiveCleanupStore.PathState(directory) == "directory-present" && ArchiveCleanupStore.PathState(GitDirectory) == "directory-present" &&
            SamePath(Path.GetDirectoryName(GitDirectory), Path.Combine(directory, "worktrees")) &&
            !ArchiveCleanupStore.Contains(Root, directory) ? directory : null;
    }

    internal bool IsRemoved() => ArchiveCleanupStore.PathState(GitDirectory) == "absent" &&
        ArchiveCleanupStore.PathState(Root) == "absent" && ArchiveCleanupStore.PathState(GitDirectory) == "absent";

    internal async Task<string?> HoldAsync(DeferredArchiveAttempt attempt) {
        var token = attempt.Token;
        if (await LocalChangesHoldAsync(token).ConfigureAwait(false) is { } hold) return hold;
        // A linked worktree shares its graft file with the common repository. Git replacement
        // suppression alone does not disable this older mechanism for changing commit ancestry.
        var grafts = (await ReporterWorkspaceCache.GitAsync(Root, ["rev-parse", "--path-format=absolute",
            "--git-path", "info/grafts"], token, GitTimeout).ConfigureAwait(false))?.TrimEnd('\r', '\n');
        if (Environment.GetEnvironmentVariable("GIT_GRAFT_FILE") != null || string.IsNullOrEmpty(grafts) ||
            ArchiveCleanupStore.PathState(grafts) != "absent") return "checkout-grafts-unconfirmed";
        var replacements = await ReporterWorkspaceCache.GitAsync(Root,
            ["for-each-ref", "--format=%(refname)", "refs/replace"], token, GitTimeout).ConfigureAwait(false);
        if (replacements is not "") return "checkout-replacement-refs-unconfirmed";
        attempt.ReportProgress();
        var tracked = await ReporterWorkspaceCache.OriginalHistoryAsync(Root,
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
            if (await ReporterWorkspaceCache.OriginalHistoryAsync(Root, ["merge-base", "--is-ancestor", Head, columns[0]], token, GitTimeout).ConfigureAwait(false) is not null)
                return ArchiveCleanupStore.PathState(grafts) == "absent" ? null : "checkout-grafts-unconfirmed";
            // Each candidate is checked once and the ref list is bounded.
            attempt.ReportProgress();
        }
        return "checkout-publication-unconfirmed";
    }
}
