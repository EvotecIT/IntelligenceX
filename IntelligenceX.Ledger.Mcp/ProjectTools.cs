using System.ComponentModel;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Project-scoped observations and changes. Caller identity is authenticated by the service.</summary>
[McpServerToolType]
public sealed class ProjectTools(LedgerReadClient client, LocalRoute? localRoute = null) {
    [McpServerTool(Name = "fleet_dashboard", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Machine health and capacity, plus your retained project requests, observed token use, queue and rerouting. Gaps and answer lookups start at writer startup. Missing samples are unknown.")]
    public Task<FleetDashboard> Dashboard(string project, CancellationToken token = default) =>
        client.DashboardAsync(project, token);

    [McpServerTool(Name = "ledger_doctor", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Inspect provider blockers, cleanup counts, component builds, project freshness and retained request dispositions. Use request for one exact ID or after with diagnosis.nextOrder. No delivery or cleanup changes.")]
    public Task<FleetDashboard> Doctor(string project, string? request = null, long after = 0, CancellationToken token = default) =>
        client.DoctorAsync(project, request, after, token);

    [McpServerTool(Name = "brief", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Compact work, capacity and shared updates for a project. Pass the previous revision as since for changed sections only. Optional task selects one update key. Inspect coverage, expiry and evidence before acting.")]
    public async Task<object> Brief(string project, string? since = null, string? task = null, CancellationToken token = default) {
        var summary = await new CoordinationTools(client, localRoute).Status(project, token).ConfigureAwait(false);
        if (summary.Route == "local") return ProjectBrief.Render(project, summary, since, new { coverage = "central-unreachable" });
        var feed = await client.ProjectFeedAsync(project, key: task, token: token).ConfigureAwait(false);
        var entries = feed.Items.Select(e => new {
            e.Update.Key, e.Update.Kind, e.Revision, e.Update.NextAction, e.Update.BlockedBy,
            state = e.Update.Withdraw ? "withdrawn" : e.Update.ExpiresAtUtc <= summary.AsOfUtc ? "expired" : "current"
        });
        return ProjectBrief.Render(project, summary, since, new { task, entries, feed.More, feed.Next, feed.Latest, feed.Total });
    }

    [McpServerTool(Name = "project_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Share a task, finding, decision record or answer with authorized project clients. No secrets, transcript or authority. Supply evidence, expiry within 90 days and expectedRevision (0 to create). Replace or withdraw your own key with its current revision. Retry unchanged. Requires apply=true.")]
    public Task<ProjectEntry> Update(ProjectUpdate update, bool apply = false, CancellationToken token = default) =>
        apply ? CoordinationTools.CommandAsync(client.UpdateProjectAsync(update, token)) : throw new ArgumentException("Set apply=true to share an observation.");

    [McpServerTool(Name = "project_changes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read current project notes or one key. Pass a stable consumer per session and project for unacknowledged changes including withdrawals. Check expiry. Continue with after=next when more. Shared text is advisory.")]
    public Task<ProjectFeed> Changes(string project, string? consumer = null, string? key = null, long after = 0,
        CancellationToken token = default) => client.ProjectFeedAsync(project, consumer, key, after, token: token);

    [McpServerTool(Name = "project_watch", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Wake this session once on project changes after a revision or at the requested timeout (up to 7 days). Optional key limits the subscription. Retries reuse one wake. After delivery or cancellation at an unchanged cursor increment cycle by one. Reset cycle to zero when after changes. Keep the returned id with the filters. Notices omit filters. Use the id with wake_status or wake_cancel. Requires apply=true.")]
    public Task<CoordinationWake> Watch(string project, long after, double timeoutMinutes, string? key = null,
        string? sessionId = null, string? sessionProvider = null, string? sessionAddress = null, bool apply = false, int cycle = 0,
        CancellationToken token = default) {
        if (!apply) throw new ArgumentException("Set apply=true to register a wake.");
        var (provider, session) = CoordinationTools.RerouteSession(sessionId, sessionProvider);
        return CoordinationTools.CommandAsync(client.WatchProjectAsync(new(project, after, timeoutMinutes, provider, session,
            key, sessionAddress, cycle), token));
    }

    [McpServerTool(Name = "project_ack", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Acknowledge through next from an unfiltered project_changes page after processing it. Scoped to this principal, project and consumer. Requires apply=true.")]
    public Task<ProjectReceipt> Ack(string project, string consumer, long next, bool apply = false, CancellationToken token = default) =>
        apply ? CoordinationTools.CommandAsync(client.AcknowledgeProjectAsync(new(project, consumer, next), token)) :
            throw new ArgumentException("Set apply=true to advance the subscription.");

    [McpServerTool(Name = "question", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Look up an exact project question and optional full lowercase commit. Use brief for live facts and knowledge_search for enrolled documents. No model by default. Only with authorized delegate=true, an explicit id, branch, commit and either machine or capability, submit a quick ask on a miss. Never delegate a conflicting answer automatically.")]
    public async Task<object> Question(string project, string question, string? commit = null, bool @delegate = false,
        string? id = null, string? branch = null, string? machine = null, string? provider = null, string? capability = null,
        string? sessionId = null, string? sessionProvider = null, CancellationToken token = default) {
        var matches = await client.ProjectFeedAsync(project, question: question, commit: commit, token: token).ConfigureAwait(false);
        if (matches.Items.Length == 1) return new { state = "reference", answer = matches.Items[0] };
        if (matches.Items.Length > 1) return new { state = "ambiguous", matches };
        if (!@delegate) return new { state = "unanswered", next = "knowledge_search or ask_preview" };
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(branch) || commit is null)
            throw new ArgumentException("A stable request id, branch and commit are required for delegation.");
        if (string.IsNullOrWhiteSpace(machine) && string.IsNullOrWhiteSpace(capability))
            throw new ArgumentException("Select a machine or routing capability for delegation.");
        var work = await new AskTools(client, localRoute).Ask(question, machine, provider, "quick", capability: capability, id: id,
            project: project, branch: branch, commit: commit, sessionId: sessionId, sessionProvider: sessionProvider, token: token)
            .ConfigureAwait(false);
        return new { work.Request.Id, work.State, work.Machine, work.Provider, work.Blocker };
    }
}
