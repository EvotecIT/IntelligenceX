using System.Diagnostics;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>Reads each current workspace once per minute and attaches Git metadata to existing session facts.</summary>
internal sealed class ReporterWorkspaceCache {
    private sealed record Workspace(DateTimeOffset CheckedAtUtc, string? Branch, string? Root, string[]? Files, bool Capped, string? BaseRef, string State,
        int? FileCount = null, bool? Dirty = null, bool? Unpushed = null, string? Commit = null);
    private readonly Dictionary<string, Workspace> _workspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Provider, string Id, string Repo), (string[] Urls, bool Known)> _pullRequests = new();
    private readonly object _gate = new();

    internal async Task RefreshAsync(IEnumerable<AgentSessionState> sessions, DateTimeOffset now, CancellationToken token, SessionPolicy? policy = null) {
        var paths = sessions.Where(s => s.Repository is not null && s.WorkingDirectory is not null &&
            (s.TurnOpen == true || s.LastActivityAtUtc >= now.AddDays(-1) || policy is not null && !s.IsArchived &&
                SessionOrigin.For(s).Origin == "agent" && s.LastActivityAtUtc <= now.AddHours(-policy.IdleArchiveHours)))
            .GroupBy(s => s.WorkingDirectory!, StringComparer.Ordinal).ToDictionary(group => group.Key,
                group => group.Any(s => s.TurnOpen == true || s.LastActivityAtUtc >= now.AddDays(-1))
                    ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(policy!.CleanupIntervalHours), StringComparer.Ordinal);
        foreach (var path in paths) {
            lock (_gate) { if (_workspaces.TryGetValue(path.Key, out var old) && now - old.CheckedAtUtc < path.Value) continue; }
            Workspace observed;
            try { observed = await ReadAsync(path.Key, now, token); }
            catch (ScanTimeoutException) { observed = new(now, null, null, null, false, null, "git-unavailable"); }
            lock (_gate) _workspaces[path.Key] = observed;
        }
        var identities = sessions.Select(session => (session.Provider, session.Id, session.Repository ?? "")).ToHashSet();
        lock (_gate) {
            foreach (var old in _workspaces.Keys.Except(paths.Keys, StringComparer.Ordinal).ToArray()) _workspaces.Remove(old);
            foreach (var old in _pullRequests.Keys.Except(identities).ToArray()) _pullRequests.Remove(old);
        }
    }

    internal RepositoryObservation? For(AgentSessionState session, bool pullRequestsKnown = false) {
        if (session.Repository is null) return null;
        Workspace? workspace;
        (string[] Urls, bool Known) pullRequests;
        lock (_gate) {
            _workspaces.TryGetValue(session.WorkingDirectory ?? "", out workspace);
            if (workspace is null && session.TurnOpen != true &&
                (session.LastActivityAtUtc is not { } activity || activity < DateTimeOffset.UtcNow.AddDays(-1))) return null;
            var key = (session.Provider, session.Id, session.Repository);
            if (!_pullRequests.TryGetValue(key, out pullRequests) || pullRequestsKnown) {
                pullRequests = (session.PullRequests.Where(pr => pr.IsOpen).Select(pr => pr.Url)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(10).ToArray(), pullRequestsKnown);
                _pullRequests[key] = pullRequests;
            }
        }
        return new(session.Repository, workspace?.Branch ?? session.Branch, workspace?.Root ?? session.WorkingDirectory,
            SessionOrigin.Title(session.Title),
            pullRequests.Urls, workspace?.Files?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            workspace?.Capped ?? false, workspace?.BaseRef, workspace?.State ?? "not-observed", pullRequests.Known ? true : null,
            workspace?.FileCount, workspace?.Dirty, workspace?.Unpushed, workspace?.Commit);
    }

    private static async Task<Workspace> ReadAsync(string path, DateTimeOffset now, CancellationToken token) {
        if (MacVolumeScan.IsDirectory(path) is not { } exists) return new(now, null, null, null, false, null, "git-unavailable");
        if (!exists) return new(now, null, null, null, false, null, "workspace-missing");
        var root = (await ScanGitAsync(path, ["rev-parse", "--show-toplevel"], token))?.Trim();
        if (string.IsNullOrEmpty(root)) return new(now, null, null, null, false, null, "git-unavailable");
        var head = (await ScanGitAsync(root, ["rev-parse", "HEAD"], token))?.Trim();
        var branch = (await ScanGitAsync(root, ["symbolic-ref", "--quiet", "--short", "HEAD"], token))?.Trim();
        var defaultBranch = (await ScanGitAsync(root, ["symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD"], token))?.Trim();
        string? baseRef = null, baseCommit = null;
        foreach (var candidate in new[] { defaultBranch, "origin/main", "origin/master", "main", "master" }.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal)) {
            var commit = (await ScanGitAsync(root, ["merge-base", "HEAD", candidate!], token))?.Trim();
            if (commit is { Length: 40 or 64 } && commit.All(Uri.IsHexDigit)) { baseRef = candidate; baseCommit = commit; break; }
        }
        if (baseCommit is null) return new(now, branch, root, null, false, null, "base-unknown");
        var tracked = await ScanGitAsync(root, ["diff", "--no-ext-diff", "--name-only", "-z", baseCommit, "--"], token);
        var untracked = await ScanGitAsync(root, ["ls-files", "--others", "--exclude-standard", "-z"], token);
        if (tracked is null || untracked is null) return new(now, branch, root, null, false, baseRef, "git-unavailable");
        var files = (tracked + untracked).Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var status = await ScanGitAsync(root, ["status", "--porcelain", "-z", "--untracked-files=normal"], token);
        var published = await ScanGitAsync(root, ["branch", "-r", "--contains", "HEAD", "--list", "origin/*"], token);
        var currentHead = (await ScanGitAsync(root, ["rev-parse", "HEAD"], token))?.Trim();
        if (head is null || head != currentHead) return new(now, branch, root, null, false, baseRef, "git-unavailable");
        return new(now, branch, root, files.Take(20).ToArray(), files.Length > 20, baseRef, "observed", files.Length,
            status is null ? null : status.Length != 0, published is null ? null : string.IsNullOrWhiteSpace(published), head);
    }

    internal sealed class ScanTimeoutException : IOException;

    internal static async Task<string?> ScanGitAsync(string directory, string[] arguments, CancellationToken token, TimeSpan? timeout = null) {
        token.ThrowIfCancellationRequested();
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        try {
            return await MacVolumeScan.ScanAsync(directory, () => RunBoundedAsync("git", directory,
                GitArguments(directory, arguments), token, limit, false, backgroundScan: true), limit, token);
        } catch (TimeoutException) { throw new ScanTimeoutException(); }
    }

    private static string[] GitArguments(string directory, string[] arguments) =>
        ["--no-optional-locks", "-c", "core.fsmonitor=false", "-C", directory, .. arguments];

    internal static Task<string?> GitAsync(string directory, string[] arguments, CancellationToken token, TimeSpan? timeout = null, bool nonInteractive = false) =>
        RunBoundedAsync("git", directory, GitArguments(directory, arguments),
            token, timeout, nonInteractive);

    internal static async Task<string?> RunBoundedAsync(string executable, string directory, string[] arguments,
        CancellationToken token, TimeSpan? timeout, bool nonInteractive,
        Func<Process, CancellationToken, Task>? exchange = null, string? workingDirectory = null, bool backgroundScan = false) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(3));
        using var process = new Process { StartInfo = new(executable) { WorkingDirectory = workingDirectory ?? (executable == "gh" ? directory : ""), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = exchange is not null, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var key in new[] { "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_CONFIG", "GIT_CONFIG_PARAMETERS",
            "GIT_CONFIG_COUNT", "GIT_OBJECT_DIRECTORY", "GIT_DIR", "GIT_WORK_TREE", "GIT_IMPLICIT_WORK_TREE",
            "GIT_GRAFT_FILE", "GIT_INDEX_FILE", "GIT_NO_REPLACE_OBJECTS", "GIT_REPLACE_REF_BASE", "GIT_PREFIX",
            "GIT_SHALLOW_FILE", "GIT_COMMON_DIR", "GIT_NAMESPACE" })
            process.StartInfo.Environment.Remove(key);
        process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (nonInteractive) process.StartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (executable == "gh") {
            process.StartInfo.Environment["GH_PROMPT_DISABLED"] = "1";
            process.StartInfo.Environment["GH_HOST"] = "github.com";
        }
        foreach (var arg in arguments) process.StartInfo.ArgumentList.Add(arg);
        Task<string>? output = null, errorOutput = null;
        try {
            process.Start();
            errorOutput = BoundedOutputAsync(process.StandardError, deadline.Token);
            if (exchange is not null) {
                try { await exchange(process, deadline.Token); }
                finally {
                    // EOF aborts any uncommitted transaction and lets Git release its locks.
                    process.StandardInput.Close();
                    await process.WaitForExitAsync(deadline.Token);
                }
            }
            output = BoundedOutputAsync(process.StandardOutput, deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var text = await output;
            await errorOutput;
            return process.ExitCode == 0 ? text : null;
        } catch (Exception error) when (!token.IsCancellationRequested && error is not PrHold &&
            error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) {
            if (backgroundScan && deadline.IsCancellationRequested) throw new TimeoutException();
            return null;
        } finally {
            var grace = backgroundScan && !MacVolumeScan.External(directory) ? TimeSpan.FromSeconds(1) : Timeout.InfiniteTimeSpan;
            try {
                if (process.Id > 0 && !process.HasExited) {
                    try { process.Kill(entireProcessTree: true); }
                    catch (System.ComponentModel.Win32Exception) when (backgroundScan) { }
                    await process.WaitForExitAsync().WaitAsync(grace);
                }
            } catch (TimeoutException) when (backgroundScan) { }
            catch (System.ComponentModel.Win32Exception) when (backgroundScan) { }
            catch (InvalidOperationException) { }
            if (output is not null && errorOutput is not null) {
                try { await Task.WhenAll(output, errorOutput).WaitAsync(grace); }
                catch (TimeoutException) when (backgroundScan) { }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }
    }

    private static async Task<string> BoundedOutputAsync(StreamReader reader, CancellationToken token) {
        var result = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer, token)) != 0) {
            if (result.Length + count > 1024 * 1024) throw new IOException("Git metadata exceeded its observation bound.");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }
}
