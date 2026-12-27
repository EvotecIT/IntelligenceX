using System.ComponentModel;
using System.Text.Json.Serialization;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Thin read tools. State evaluation and retrieval remain service-owned.</summary>
[McpServerToolType]
public sealed class LedgerTools(LedgerReadClient client) {
    [McpServerTool(Name = "capabilities", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the connected writer's PR reads, pr_watch actions and provider-specific efforts. Check installed tools separately. pr_watch_merge merges on configured repositories. Discovery grants no authority.")]
    public Task<LedgerCapabilities> Capabilities(CancellationToken cancellationToken = default) =>
        client.CapabilitiesAsync(cancellationToken);

    [McpServerTool(Name = "session_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one compact session status by provider session/thread ID or unique title fragment. Includes real title, turn state, native Codex queue when observed, last activity, question, usage limit, archive, repository, reservations and origin. Ambiguous titles return explicit matches.")]
    public Task<SessionStatus> SessionStatus(string id, CancellationToken cancellationToken = default) => client.SessionStatusAsync(id, cancellationToken);

    [McpServerTool(Name = "session_tree", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the tree of work a session belongs to, across Claude and Codex and across machines: its root and every session started from it (Codex subagent threads, Claude desktop side sessions, ix asks), depth first. Each node has who started it, verdict, the most urgent verdict in its subtree, machine, provider, branch, PRs, leases and takeovers. suggestion take-over marks a stuck, usage-limited or archived-with-work node; archive lists the root's finished descendants that cleanup could archive once the root's outcome is accepted (a plan only). Accepts a session/thread ID or unique title fragment.")]
    public Task<SessionTree> SessionTree(string id, CancellationToken cancellationToken = default) => client.SessionTreeAsync(id, cancellationToken);

    [McpServerTool(Name = "session_trail", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the history of the tree a session belongs to, oldest first: sessions started and by whom, asks and their stages and results, reservations taken and ended, takeovers, verdict changes (last 30 days), branches, PRs and archiving.")]
    public Task<SessionTrail> SessionTrail(string id, CancellationToken cancellationToken = default) => client.SessionTrailAsync(id, cancellationToken);

    [McpServerTool(Name = "repo_activity", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read current repository work grouped by checkout. The compact default includes full live identities, recent-session counts/titles, up to five shared filenames and total counts. Set details for all session rows, and recent24h for 24-hour history. Summary comes first. Checkouts lists every checkout and worktree of the repository on every scanned machine, with or without a session: branch, ahead/behind its upstream, uncommitted and untracked files, stashes and branches no remote contains. Each machine rescans every 15 minutes; checkoutScans says when, and a scanned machine with no row has no checkout. Read state first: only \"observed\" rows are complete, and the compact answer leaves out zero counts, so a \"partial\", \"git-unavailable\" or \"missing\" row with no counts means unknown, not clean. checkoutsOmitted counts rows dropped from the compact answer; details returns all. Use it to find unpushed work instead of asking another machine.")]
    public Task<RepositoryActivity> RepoActivity(string repo, CancellationToken cancellationToken = default, bool recent24h = false, bool details = false) => client.RepoActivityAsync(repo, cancellationToken, recent24h, details);

    [McpServerTool(Name = "overlap", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check duplicate work using branches, filenames or task text across live and last-two-hour sessions. Returns none/possible/conflict grouped by worktree, with live identities and recent counts/titles. Set details for full session rows and recent24h for 24-hour history. Text matching is lexical.")]
    public Task<RepositoryOverlap> Overlap(string repo, string? branch = null, string[]? files = null, string? text = null, CancellationToken cancellationToken = default, bool recent24h = false, bool details = false) =>
        client.OverlapAsync(repo, branch, files, text, cancellationToken, recent24h, details);

    [McpServerTool(Name = "who", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read live reservations for an exact key or a prefix. Total includes any rows omitted from this compact response.")]
    public Task<LeaseQuery> Who(string key, bool prefix = false, CancellationToken cancellationToken = default) => client.WhoAsync(key, prefix, cancellationToken);

    [McpServerTool(Name = "machine_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one enrolled machine's reporter and coordination agent health, helper provider readiness, recent scratch totals, session counts and reservations. Runner flags are local process observations only. Use actions_job for GitHub Actions job and runner evidence.")]
    public Task<object> MachineStatus(string id, CancellationToken cancellationToken = default) =>
        ReadLookup.ReadAsync(client.MachineStatusAsync(id, cancellationToken), nameof(id), id);

    [McpServerTool(Name = "models", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the models each machine's Codex and Claude offer, from what the clients themselves report (Codex's model list " +
        "for the signed-in account and its configured default, Claude's aliases and the models its sessions ran), with the efforts each " +
        "accepts, and the Ledger policy's default model and effort per kind of work and provider (edit with policy paths such as " +
        "ask.models.review.codex.model). A machine with no recent report lists no models, and asks to it are not checked.")]
    public Task<ModelCatalogReport> Models(CancellationToken cancellationToken = default) => client.ModelCatalogAsync(cancellationToken);

    [McpServerTool(Name = "model_usage", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read passive native Codex and Claude observations per machine, model and effort over 1, 7 or 30 UTC days including today. Input includes cache, output includes reasoning. Median and p90 count tokens per session per UTC day within each group. Missing counters are unknown. This does not measure quota or task quality.")]
    public Task<ModelUsageReport> ModelUsage(int days = 7, CancellationToken cancellationToken = default) =>
        client.ModelUsageAsync(days, cancellationToken);

    [McpServerTool(Name = "budget_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read observed usage-limit groups, the next policy provider suggested for limited sessions, and the Ledger host's accounts: Codex window use, reset, credits and free resets from its app server; Claude 5-hour and weekly use from the last status line. Unmapped accounts are session-scoped evidence. Routing is advice and any session can do any kind of work.")]
    public Task<BudgetStatus> BudgetStatus(CancellationToken cancellationToken = default) => client.BudgetStatusAsync(cancellationToken);

    [McpServerTool(Name = "github_budget", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read who is spending the GitHub REST budget: charged requests (304s are free) per component and machine over the last hour and the last 5 minutes, and each rate-limit window's limit, used, remaining and reset. Unattributed is what a window used that no reporting component accounts for: ad-hoc gh, scripts and other tools on the same identity. A second core window means a second identity or token.")]
    public Task<GitHubBudgetView> GitHubBudget(CancellationToken cancellationToken = default) => client.GitHubBudgetAsync(cancellationToken);

    [McpServerTool(Name = "auth_state", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read GitHub, Codex and Claude sign-in facts per machine and the latest changes to them, newest first: state (signed-in, signed-out, unknown, not-installed), gh account, token source, scopes and token environment variables, Codex and Claude binaries and versions, config and credential file write times, and the agent service's sign-in state. For usage-limit wait for recovery instead of running the sign-in command. Token values are never included.")]
    public Task<AuthStateView> AuthState(string? machine = null, int changes = 30, CancellationToken cancellationToken = default) =>
        client.AuthStateAsync(machine, Math.Clamp(changes, 0, 200), cancellationToken);

    [McpServerTool(Name = "policy", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the current revisioned policy for session lifecycle, resource reservations, load and routing preferences.")]
    public Task<CoordinationPolicy> Policy(CancellationToken cancellationToken = default) => client.ReadPolicyAsync(cancellationToken);

    [McpServerTool(Name = "actions_runs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("List GitHub Actions workflow runs, newest first. Filter by branch, headSha, status (e.g. completed) or triggering event. Follow nextPage and pass id and attempt to actions_run.")]
    public Task<ActionsHistory> ActionsRuns(string repo, int page = 1, string? branch = null, string? headSha = null,
        string? status = null, string? trigger = null, long? workflowId = null, CancellationToken cancellationToken = default) =>
        client.ActionsRunsAsync(repo, page, branch, headSha, status, trigger, cancellationToken, workflowId);

    [McpServerTool(Name = "actions_run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("List job IDs and step timings for one run and optional attempt (default latest). Follow nextPage. Measured job seconds sum this page only and may overlap. Null times are unknown.")]
    public Task<ActionsHistory> ActionsRunJobs(string repo, long runId, int? attempt = null, int page = 1,
        CancellationToken cancellationToken = default) => client.ActionsRunJobsAsync(repo, runId, attempt, page, cancellationToken);

    [McpServerTool(Name = "actions_timing", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Rank the longest measured queues, jobs and steps on one workflow job page. Pass the same attempt on later pages. Parallel jobs overlap. Missing measurements stay unknown.")]
    public async Task<ActionsTiming> ActionsTimingSummary(string repo, long runId, int? attempt = null, int page = 1,
        CancellationToken cancellationToken = default) =>
        ActionsTiming.FromPage(await client.ActionsRunJobsAsync(repo, runId, attempt, page, cancellationToken));

    [McpServerTool(Name = "actions_job", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Read a GitHub Actions job by owner/repo and numeric job ID (after /job/ in the check URL). For queued self-hosted jobs, reports online busy, online idle, offline and unknown runner label matches in repository and organization inventories. Group and workflow eligibility are unverified. Missing inventory is unknown.")]
    public Task<ActionsJobStatus> ActionsJob(string repo, long jobId, CancellationToken cancellationToken = default) =>
        client.ActionsJobAsync(repo, jobId, cancellationToken);

    [McpServerTool(Name = "pr_feedback", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Read changed unresolved inline threads (opening and latest comment). Use since from the last complete read. For nextOffset pass the same since and returned revision. Reset replaces local inventory. Clipped items require GitHub inspection.")]
    public Task<FeedbackPage> Feedback(string repo, int pr, string? since = null, string? revision = null, int offset = 0,
        CancellationToken cancellationToken = default) => client.FeedbackAsync(repo, pr, since, revision, offset, cancellationToken);

    [McpServerTool(Name = "pr_ready", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Read cached GitHub merge evidence for one PR, including current commit checks, all-page unresolved thread count, pending reviewers, branch requirements and known checkouts. Cached for 60 seconds. The collector checks the head before and after collection. Task merge authority remains with the caller.")]
    public Task<PullRequestReadiness> PullRequestReadiness(string repo, int pr, CancellationToken cancellationToken = default) =>
        client.PullRequestReadinessAsync(repo, pr, cancellationToken);

    [McpServerTool(Name = "pr_overview", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Read one compact row per open PR in an owner/repo. Includes observed checks, failing names, unresolved threads, mergeability, base and head commits, and qualified Ledger owners. Follow nextCursor only for more than 100 PRs. Use pr_ready for an exact merge decision.")]
    public Task<PullRequestOverview> PullRequestOverview(string repo, string? after = null, CancellationToken cancellationToken = default) =>
        client.PullRequestOverviewAsync(repo, after, cancellationToken);

    [McpServerTool(Name = "checkout_inventory", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Classify a repository's worktrees across scanned machines using local Git evidence and exact open PR heads. Returns merged, covered-by-open-pr, local-work, needs-merge-proof, or unknown. A classification does not approve deletion.")]
    public Task<CheckoutInventory> CheckoutInventory(string repo, CancellationToken cancellationToken = default) =>
        client.CheckoutInventoryAsync(repo, cancellationToken);

    [McpServerTool(Name = "stalled_work", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read up to 100 no-progress sessions with unpushed commits or uncommitted files. Requires an observed checkout at the session commit, scanned within 30 minutes. For all stuck sessions, use work_status with verdict=stuck.")]
    public Task<StalledWork[]> StalledWork(CancellationToken cancellationToken = default) => client.StalledWorkAsync(cancellationToken);

    [McpServerTool(Name = "brief", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Answer from current repository activity and enrolled knowledge, optionally one machine or pull request. Pass owner/repository, optional search terms, and since for changes only. Check incomplete coverage and refresh before writes. No model or delegation.")]
    public async Task<object> Brief(string repo, string? query = null, string? machine = null, int? pr = null,
        string? since = null, CancellationToken token = default) {
        var project = CoordinationProjects.GitHubProject(repo) ?? throw new ArgumentException("Expected owner/repository.");
        var activity = await client.RepoActivityAsync(project, token);
        var sections = new Dictionary<string, object> {
            ["activity"] = new { activity.Summary, activity.Coverage, activity.CheckoutsOmitted }
        };
        try {
            var context = await ReadLookup.FindAsync(client.ProjectAsync(project, query, token));
            sections["knowledge"] = context is null ? new { state = "not-enrolled" } :
                new { context.Id, context.Revision, context.AsOfUtc, context.Coverage, context.Knowledge };
        } catch (CoordinationCommandRejectedException e) when (e.ErrorCode == "ambiguous-project") {
            sections["knowledge"] = AmbiguousProject(project);
        } catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable) {
            sections["knowledge"] = new { state = "unavailable" };
        }
        if (machine is not null) {
            var status = await ReadLookup.FindAsync(client.MachineStatusAsync(machine, token));
            sections["machine"] = status is null ? new { machine, state = "unknown" } :
                new { machine, status.Reporter, agent = status.Agent?.State, providers = status.Agent?.CreatableProviders,
                    status.Resources, status.LiveSessions };
        }
        if (pr is { } number) {
            var pull = await client.PullRequestReadinessAsync(project, number, token);
            sections["pull"] = new { pull.Pr, pull.State, pull.HeadSha, pull.BaseSha, pull.Checks, pull.FailingChecks,
                pull.FailingCheckCount, pull.Truncated, pull.PendingCheckCount, pull.Verdict, pull.Reasons };
        }
        return ProjectBrief.Delta(project, sections, since, DateTimeOffset.UtcNow);
    }

    [McpServerTool(Name = "project_context", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read project responsibility/dependency evidence and optional maintained knowledge. Omit project for compact discovery. Shows up to three claims by default; request a larger maxResponsibilities when needed. Coverage identifies omitted facts.")]
    public async Task<object> ProjectContext(
        [Description("Enrolled project identifier or owner/repository; omit to discover enrolled projects.")] string? project = null,
        [Description("Optional topic to retrieve from this project's maintained sources.")] string? query = null,
        [Description("Maximum observed claims to return, from 1 to 64; defaults to 3.")] int maxResponsibilities = 3,
        CancellationToken cancellationToken = default) {
        if (maxResponsibilities is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maxResponsibilities));
        if (project is null) {
            var directory = await client.ProjectsAsync(cancellationToken);
            return directory with { Projects = directory.Projects.Select(entry => entry with {
                Responsibilities = [], Dependencies = [], Knowledge = [],
                Coverage = entry.Coverage.Append("directory-discovery:request-exact-project-for-facts").ToArray()
            }).ToArray() };
        }
        ProjectContextView? context;
        try { context = await ReadLookup.FindAsync(client.ProjectAsync(project, query, cancellationToken)); }
        catch (CoordinationCommandRejectedException e) when (e.ErrorCode == "ambiguous-project") {
            return AmbiguousProject(project);
        }
        if (context is null) return ReadLookup.Missing(nameof(project), project);
        if (context.Responsibilities.Length > maxResponsibilities) context = context with {
            Coverage = context.Coverage.Append("responsibilities:showing-" + maxResponsibilities + "-of-" + context.Responsibilities.Length).ToArray(),
            Responsibilities = context.Responsibilities.Take(maxResponsibilities).ToArray()
        };
        return new ProjectDirectoryView(context.AsOfUtc, [context], context.Coverage);
    }

    [McpServerTool(Name = "knowledge_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Search explicitly enrolled maintained documents within one project. Excerpts include content revisions, source links and outcome metadata.")]
    public async Task<object> KnowledgeSearch(string project, string query, CancellationToken cancellationToken = default) {
        try { return await ReadLookup.ReadAsync(client.SearchAsync(project, query, cancellationToken), nameof(project), project); }
        catch (CoordinationCommandRejectedException e) when (e.ErrorCode == "ambiguous-project") {
            return AmbiguousProject(project);
        }
    }

    private static object AmbiguousProject(string project) => new {
        state = "ambiguous", field = "project", id = project,
        next = "Call project_context without arguments, then use an exact catalog ID with project_context or knowledge_search."
    };

    [McpServerTool(Name = "work_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read current work counts, machine coverage and up to eight compact rows. Set includeOpen to add up to eight recent open sessions. Optionally filter verdict: working, waiting, needs-you, stuck, done. Use work_item for evidence.")]
    public async Task<WorkSummary> WorkStatus(string? verdict = null, CancellationToken cancellationToken = default, bool includeOpen = false) {
        var view = await client.WorkAsync(cancellationToken, verdict, 8, includeOpen);
        return new(view.AsOfUtc, view.Counts, view.Machines.Select(machine => new MachineSummary(machine.Id, machine.State)).ToArray(),
            view.Items.Select(row => new WorkSummaryRow(row.Item.Id, row.Label, row.Item.Provider, row.Item.MachineId,
                row.Item.Verdict, row.Item.ReasonCode, row.Item.SinceUtc, row.Item.NextActor, row.Item.LastKnown, row.Item.Session?.Origin ?? "unknown") {
                    Open = row.Open, UsageLimit = row.Item.UsageLimit, Helper = row.Helper, StartedBy = row.StartedBy,
                    Session = row.Item.Session is { } session ? new(session.LastActivityAtUtc) : null,
                    Model = row.Model is { } observed ? observed with { Usage = null } : null
                }).ToArray(),
            view.Coverage, view.Truncated) { OpenCount = view.OpenCount };
    }

    [McpServerTool(Name = "owner_dashboard", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Owner attention, answers, roadmap, coordination metrics and recent outcomes. Filter by owner/repo. Answers do not authorize actions.")]
    public async Task<OwnerDashboard> OwnerDashboard(string? repo = null, int limit = 5, string? id = null,
        CancellationToken cancellationToken = default) {
        var view = await client.OwnerDashboardAsync(repo, cancellationToken, id);
        var capped = view.Truncated;
        OwnerCard[] Select(OwnerCard[] rows) {
            var selected = id == null ? rows : rows.Where(row => row.Id == id).ToArray();
            var take = Math.Clamp(limit, 1, 50);
            if (selected.Length > take) capped = true;
            return selected.Take(take).ToArray();
        }
        return view with { Attention = Select(view.Attention), Roadmap = Select(view.Roadmap),
            Outcomes = Select(view.Outcomes), Truncated = capped };
    }

    [McpServerTool(Name = "project_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read every catalogued repository with open issues, open PRs, observed worktrees and task verdict counts, most in need of attention first. Set repo for one repository with its worktree and PR rows. GitHub metadata only; coverage names stale or incomplete reads.")]
    public Task<ProjectStatusView> ProjectStatus(string? repo = null, int limit = 20, CancellationToken cancellationToken = default) =>
        client.ProjectStatusAsync(repo, Math.Clamp(limit, 1, 200), cancellationToken);

    [McpServerTool(Name = "work_reconcile", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read task verdicts for board items and addressed issues: not-started, in-progress, waiting-on-you, done-closable, stale, needs-replacement, archived. Each row has evidence, missingFacts and suggested actions that are never applied automatically. Archived tasks are counted but listed only when verdict=archived. Optionally filter by repo.")]
    public Task<WorkReconcileView> WorkReconcile(string? verdict = null, string? repo = null, int limit = 25, CancellationToken cancellationToken = default) =>
        client.WorkReconcileAsync(verdict, repo, Math.Clamp(limit, 1, 200), cancellationToken);

    [McpServerTool(Name = "work_item", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the complete service verdict and evidence for an exact Ledger work item, including retained historical items.")]
    public Task<object> WorkItem(string itemId, CancellationToken cancellationToken = default) =>
        ReadLookup.ReadAsync(client.ItemAsync(itemId, cancellationToken), nameof(itemId), itemId);
}

/// <summary>Compact tool output; verdicts and counts are copied from the service.</summary>
public sealed record WorkSummary(DateTimeOffset AsOfUtc, Dictionary<string, int> Counts, MachineSummary[] Machines,
    WorkSummaryRow[] Items, string[] Coverage, bool Truncated) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OpenCount { get; init; }
}
/// <summary>Machine coverage copied without repeating per-item evidence.</summary>
public sealed record MachineSummary(string Id, string State);
/// <summary>Compact item identity and service verdict for optional evidence drill-down.</summary>
public sealed record WorkSummaryRow(string Id, string Label, string Provider, string MachineId, string Verdict,
    string ReasonCode, DateTimeOffset SinceUtc, string? NextActor, bool LastKnown, string Origin = "unknown") {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Open { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsageLimitView? UsageLimit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkHelperView? Helper { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkStartedByView? StartedBy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkSessionSummary? Session { get; init; }
    /// <summary>The model and effort the session last ran with.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionModelView? Model { get; init; }
}

/// <summary>Session activity without expanding the compact row into an evidence record.</summary>
public sealed record WorkSessionSummary(DateTimeOffset? LastActivityAtUtc);
