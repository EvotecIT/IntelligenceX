using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Storage;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>
/// Lists every checkout under the machine's repository folders: main checkouts, their worktrees wherever they live,
/// branches nobody pushed, stashes and uncommitted files. It reads local Git state only and never fetches.
/// </summary>
internal static partial class CheckoutScanner {
    internal const int MaximumRoots = 16, MaximumRepositories = 400, MaximumCheckouts = 500, MaximumUnpushed = 20;
    /// <summary>Well under the service's 1 MiB request limit, leaving room for the rest of the health report.</summary>
    internal const int MaximumCensusBytes = 512 * 1024;
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15), Budget = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Configured folders first, then the folders holding the main checkouts that agent sessions work in, so a machine
    /// needs no setting to be scanned.
    /// </summary>
    internal static async Task<(string[] Roots, bool Incomplete)> DiscoverAsync(IEnumerable<string> configured,
        IEnumerable<string> sessionDirectories, CancellationToken token) {
        var roots = new List<string>();
        var incomplete = false;
        bool DirectoryPresent(string path) {
            token.ThrowIfCancellationRequested();
            var present = MacVolumeScan.IsDirectory(path);
            if (present == null) incomplete = true;
            return present == true;
        }
        void Add(string? path) {
            if (string.IsNullOrWhiteSpace(path) || !DirectoryPresent(path)) return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!roots.Contains(full, PathComparer)) roots.Add(full);
        }
        foreach (var path in configured) Add(path);
        foreach (var directory in sessionDirectories.Distinct(PathComparer).Where(DirectoryPresent).Take(200)) {
            if (roots.Count >= MaximumRoots) break;
            string? common;
            try {
                common = (await ReporterWorkspaceCache.ScanGitAsync(directory,
                    ["rev-parse", "--path-format=absolute", "--git-common-dir"], token))?.Trim();
            } catch (ReporterWorkspaceCache.ScanTimeoutException) { incomplete = true; continue; }
            // A main checkout keeps its repository in <checkout>/.git, so the folder holding it is two levels up.
            if (string.IsNullOrEmpty(common) || !string.Equals(Path.GetFileName(common), ".git", StringComparison.OrdinalIgnoreCase)) continue;
            Add(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(common))));
        }
        return (roots.Take(MaximumRoots).ToArray(), incomplete);
    }

    internal static async Task<CheckoutCensus> ScanAsync(string[] roots, DateTimeOffset now, CancellationToken token,
        bool incomplete = false, TimeSpan? gitTimeout = null) {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(Budget);
        var checkouts = new List<CheckoutObservation>();
        // An incomplete scan only adds to what the service knows; it never makes a missing checkout look gone.
        var truncated = incomplete;
        var repositories = new List<string>();
        foreach (var root in roots) {
            var (children, complete) = Children(root, budget.Token);
            repositories.AddRange(children);
            truncated |= !complete;
        }
        var unique = repositories.Distinct(PathComparer).ToArray();
        if (unique.Length > MaximumRepositories) { truncated = true; unique = unique[..MaximumRepositories]; }
        foreach (var repository in unique) {
            if (budget.IsCancellationRequested || checkouts.Count >= MaximumCheckouts) { truncated = true; break; }
            if (!MacVolumeScan.Allowed(repository)) { truncated = true; continue; }
            try {
                var (rows, complete) = await RepositoryAsync(repository, gitTimeout ?? GitTimeout, budget.Token);
                checkouts.AddRange(rows);
                truncated |= !complete;
            } catch (ReporterWorkspaceCache.ScanTimeoutException) { truncated = true; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { truncated = true; break; }
        }
        // A row the service would refuse would make it refuse the whole health report, so leave such rows out here.
        var valid = checkouts.Where(LedgerStore.ValidCheckout).Take(MaximumCheckouts).ToList();
        truncated |= valid.Count != checkouts.Count;
        var census = new CheckoutCensus(now, roots, valid.ToArray(), truncated);
        while (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(census, LedgerJson.Options).Length > MaximumCensusBytes && census.Checkouts.Length > 0)
            census = census with { Checkouts = census.Checkouts[..(census.Checkouts.Length * 3 / 4)], Truncated = true };
        return census;
    }

    private static (string[] Children, bool Complete) Children(string root, CancellationToken token) {
        try {
            var directories = MacVolumeScan.Read(root, () => Directory.GetDirectories(root), null);
            if (directories is not null) return Repositories(directories, MacVolumeScan.IsDirectory, token);
        } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return ([], false);
    }

    internal static (string[] Children, bool Complete) Repositories(string[] directories,
        Func<string, bool?> isDirectory, CancellationToken token) {
        var children = new List<string>();
        var complete = true;
        foreach (var child in directories) {
            if (token.IsCancellationRequested) { complete = false; break; }
            var exists = isDirectory(Path.Combine(child, ".git"));
            if (exists == null) complete = false;
            else if (exists.Value) children.Add(child);
        }
        return (children.Order(StringComparer.OrdinalIgnoreCase).ToArray(), complete);
    }

    /// <summary>The repository's checkouts, and whether every Git read needed to decide its membership succeeded.</summary>
    private static async Task<(CheckoutObservation[] Rows, bool Complete)> RepositoryAsync(string main, TimeSpan gitTimeout,
        CancellationToken token) {
        var remotes = await GitAsync(main, ["remote"], gitTimeout, token);
        if (remotes is null) return ([], false);
        // No origin is a fact, not a failure: such repositories are not listed.
        if (!remotes.Split('\n', StringSplitOptions.TrimEntries).Contains("origin", StringComparer.Ordinal)) return ([], true);
        var url = await GitAsync(main, ["remote", "get-url", "origin"], gitTimeout, token);
        if (url is null) return ([], false);
        if (RepoFromRemote(url.Trim()) is not { } repo) return ([], true);
        var list = await GitAsync(main, ["worktree", "list", "--porcelain"], gitTimeout, token);
        // Without the worktree list the scan cannot say which worktrees exist, so it is incomplete.
        if (list is null) return ([new(repo, main, "git-unavailable", true)], false);
        var log = await GitAsync(main, ["log", "--branches", "--not", "--remotes", "--simplify-by-decoration",
            "--decorate-refs=refs/heads/", "--format=%D", "-n", "200"], gitTimeout, token);
        var stash = await GitAsync(main, ["stash", "list", "--format=%gd"], gitTimeout, token);
        var unpushed = log is null ? null : Unpushed(log);
        var stashes = stash?.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        var defaultHead = (await GitAsync(main, ["rev-parse", "--verify", "refs/remotes/origin/HEAD^{commit}"], gitTimeout, token))?.Trim();
        var hasRemoteRefs = defaultHead is not null ||
            !string.IsNullOrWhiteSpace(await GitAsync(main, ["for-each-ref", "--count=1", "--format=%(refname)", "refs/remotes/"], gitTimeout, token));
        var result = new List<CheckoutObservation>();
        foreach (var (entry, index) in Worktrees(list).Select((entry, index) => (entry, index))) {
            var primary = index == 0;
            if (MacVolumeScan.IsDirectory(entry.Path) is not { } exists) return (result.ToArray(), false);
            var observation = entry.Prunable || !exists
                ? new CheckoutObservation(repo, entry.Path, "missing", primary, entry.Branch, entry.Commit)
                : await CheckoutAsync(repo, entry.Path, primary, entry.Branch, entry.Commit, defaultHead, hasRemoteRefs, gitTimeout, token);
            if (primary) observation = RepositoryFacts(observation, unpushed, stashes);
            result.Add(observation);
        }
        // A main checkout always lists itself first; keep the repository facts even if that line could not be read.
        if (!result.Any(r => r.Primary)) result.Insert(0, RepositoryFacts(new(repo, main, "git-unavailable", true), unpushed, stashes));
        return (result.ToArray(), true);
    }

    // Repository-wide facts that could not be read leave the main checkout partial rather than looking clean.
    private static CheckoutObservation RepositoryFacts(CheckoutObservation row, string[]? unpushed, int? stashes) => row with {
        UnpushedBranches = unpushed, Stashes = stashes,
        State = row.State == "observed" && (unpushed is null || stashes is null) ? "partial" : row.State
    };

    private static async Task<CheckoutObservation> CheckoutAsync(string repo, string path, bool primary, string? branch, string? commit,
        string? defaultHead, bool hasRemoteRefs, TimeSpan gitTimeout, CancellationToken token) {
        var status = await GitAsync(path, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all"], gitTimeout, token);
        if (status is null) return new(repo, path, "git-unavailable", primary, branch, commit);
        string? upstream = null;
        int? ahead = null, behind = null;
        int tracked = 0, untracked = 0;
        var records = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var unborn = commit is null && records.Contains("# branch.oid (initial)", StringComparer.Ordinal);
        if (!unborn && (commit is null || !records.Contains("# branch.oid " + commit, StringComparer.Ordinal)))
            return new(repo, path, "partial", primary, branch, commit);
        for (var i = 0; i < records.Length; i++) {
            var line = records[i];
            if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal)) upstream = line[18..];
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal) && AheadBehind().Match(line) is { Success: true } match) {
                ahead = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                behind = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            } else if (line.StartsWith("? ", StringComparison.Ordinal)) untracked++;
            else if (line.StartsWith("1 ", StringComparison.Ordinal) || line.StartsWith("u ", StringComparison.Ordinal)) tracked++;
            // A rename or copy record is followed by its original path as a separate record.
            else if (line.StartsWith("2 ", StringComparison.Ordinal)) { tracked++; i++; }
        }
        var changed = tracked;
        var state = "observed";
        // Status counts files whose only change is line endings. Ask diff, which can ignore them, before reporting any.
        if (tracked > 0 && !unborn) {
            var names = await GitAsync(path, ["diff", "--no-ext-diff", "--name-only", "--ignore-cr-at-eol", "HEAD", "--"], gitTimeout, token);
            if (names is null) { changed = tracked; state = "partial"; }
            else changed = names.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        }
        int? unpushed = null;
        if (commit is not null && hasRemoteRefs) {
            var count = await GitAsync(path, ["rev-list", "--count", commit, "--not", "--remotes"], gitTimeout, token);
            if (int.TryParse(count?.Trim(), out var value) && value >= 0) unpushed = value;
        }
        bool? inDefault = null;
        if (commit is not null && defaultHead is not null) {
            if (commit == defaultHead) inDefault = true;
            else {
                var unique = await GitAsync(path, ["rev-list", "--count", defaultHead + ".." + commit], gitTimeout, token);
                if (int.TryParse(unique?.Trim(), out var count)) inDefault = count == 0;
            }
        }
        return new CheckoutObservation(repo, path, state, primary, branch, commit, upstream, ahead, behind, changed, untracked) {
            UnpushedCommits = unpushed, InDefaultBranch = inDefault
        };
    }
    internal sealed record WorktreeEntry(string Path, string? Commit, string? Branch, bool Prunable);

    /// <summary>Parses <c>git worktree list --porcelain</c>. Git lists the main checkout first.</summary>
    internal static IEnumerable<WorktreeEntry> Worktrees(string porcelain) {
        string? path = null, commit = null, branch = null;
        bool prunable = false, bare = false;
        foreach (var raw in porcelain.Replace("\r", "").Split('\n').Append("")) {
            if (raw.Length == 0) {
                if (path is not null && !bare) yield return new(Path.GetFullPath(path), commit, branch, prunable);
                path = commit = branch = null; prunable = bare = false;
            } else if (raw.StartsWith("worktree ", StringComparison.Ordinal)) path = raw[9..];
            else if (raw.StartsWith("HEAD ", StringComparison.Ordinal)) commit = raw[5..].All(character => character == '0') ? null : raw[5..];
            else if (raw.StartsWith("branch refs/heads/", StringComparison.Ordinal)) branch = raw[18..];
            else if (raw.StartsWith("prunable", StringComparison.Ordinal)) prunable = true;
            else if (raw == "bare") bare = true;
        }
    }

    internal static string[] Unpushed(string decorations) {
        return decorations.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(line => line.Split(", ", StringSplitOptions.RemoveEmptyEntries))
            .Select(name => name.StartsWith("HEAD -> ", StringComparison.Ordinal) ? name[8..] : name.Trim())
            .Where(name => name.Length > 0 && name != "HEAD")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaximumUnpushed).ToArray();
    }

    /// <summary>owner/name from an HTTPS, SSH or scp-style GitHub remote. Other hosts keep host/owner/name.</summary>
    internal static string? RepoFromRemote(string? url) {
        if (string.IsNullOrWhiteSpace(url)) return null;
        string host, path;
        if (ScpRemote().Match(url) is { Success: true } scp) { host = scp.Groups["host"].Value; path = scp.Groups["path"].Value; }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0) { host = uri.Host; path = uri.AbsolutePath; }
        else return null;
        var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        if (parts[^1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)) parts[^1] = parts[^1][..^4];
        var repo = string.Join('/', parts);
        // GitHub repositories are owner/name, as sessions report them. Other hosts keep every namespace level.
        return RepositoryOverlapEvaluator.NormalizeRepo(host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? parts[0] + "/" + parts[1] : host + "/" + repo);
    }

    private static Task<string?> GitAsync(string directory, string[] arguments, TimeSpan timeout, CancellationToken token) =>
        ReporterWorkspaceCache.ScanGitAsync(directory, arguments, token, timeout);


    private static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    [GeneratedRegex(@"^# branch\.ab \+(\d+) -(\d+)$")] private static partial Regex AheadBehind();
    [GeneratedRegex(@"^(?:[^@/]+@)?(?<host>[^:/\\]{2,}):(?<path>[^/].*)$")] private static partial Regex ScpRemote();
}
