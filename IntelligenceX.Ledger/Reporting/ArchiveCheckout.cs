namespace IntelligenceX.Ledger.Reporting;

/// <summary>The exact checkout the user approved. All Git operations here only observe source.</summary>
internal sealed record ArchiveCheckout(string Root, string Head, string GitDirectory, bool Linked) {
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);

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
