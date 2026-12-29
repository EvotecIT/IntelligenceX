using System.ComponentModel;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;
using System.Text.Json.Nodes;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Host-local tickets. There is deliberately no fallback to the remote writer.</summary>
[McpServerToolType]
public sealed class ScratchTools(LocalRoute local) {
    [McpServerTool(Name = "scratch_allocate", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Allocate disposable storage on this machine before writing. Supply a new operationId UUID per allocation and reuse it on retry. Only write to an allocated result. Keep the ticket ID for cleanup.")]
    public Task<ScratchResult> Allocate(RequestContext<CallToolRequestParams> request, Guid operationId, CancellationToken token = default) =>
        Run(request, "allocate", token, operationId: operationId);

    [McpServerTool(Name = "scratch_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one local ticket owned by this session. Queued is pending. Verify deleted and filesystem absence before closing out.")]
    public Task<ScratchResult> Status(RequestContext<CallToolRequestParams> request, Guid id, CancellationToken token = default) => Run(request, "status", token, id);

    [McpServerTool(Name = "scratch_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List this session's outstanding local tickets and machine-wide totals. Pass next as after. Review means seven days without observed writes, never permission to delete. Use the owning machine's cleanup list CLI for operator review.")]
    public Task<ScratchResult> List(RequestContext<CallToolRequestParams> request, Guid? after = null, CancellationToken token = default) => Run(request, "list", token, after: after);

    [McpServerTool(Name = "scratch_delete", Destructive = true, OpenWorld = false)]
    [Description("Queue permanent removal of this session's exact allocated directory after its last use. Requires authorized cleanup and apply=true. Poll scratch_status.")]
    public Task<ScratchResult> Delete(RequestContext<CallToolRequestParams> request, Guid id, bool apply = false, CancellationToken token = default) =>
        apply ? Run(request, "delete", token, id) : throw new McpException("Confirm disposal with apply=true.");

    [McpServerTool(Name = "scratch_cancel", Destructive = false, OpenWorld = false)]
    [Description("Retain this session's queued or held directory if the agent has not claimed it. Check the returned state.")]
    public Task<ScratchResult> Cancel(RequestContext<CallToolRequestParams> request, Guid id, CancellationToken token = default) => Run(request, "cancel", token, id);

    private async Task<ScratchResult> Run(RequestContext<CallToolRequestParams> request, string action, CancellationToken token, Guid? id = null, Guid? operationId = null, Guid? after = null) {
        var route = local.Current() ?? throw new McpException("Local agent unavailable. Use the owning machine's Ledger cleanup CLI.");
        var owner = ResolveOwner(request.Params?.Meta, Environment.GetEnvironmentVariable("CODEX_THREAD_ID"),
            Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID"));
        return await route.Client.ScratchAsync(new(action, owner, id, operationId, after), token).ConfigureAwait(false);
    }

    // Codex sets threadId on each tools/call, even when its shared host has no thread environment.
    // Never use tool arguments, the process-wide last caller, or the MCP connection ID as ownership.
    internal static ScratchOwner ResolveOwner(JsonObject? meta, string? codex, string? claude) {
        const string guidance = "Use the owning machine's Ledger cleanup CLI from this session's shell.";
        if (meta is not null && meta.TryGetPropertyValue("threadId", out var value)) {
            if (value is not JsonValue field || !field.TryGetValue<string>(out var thread) ||
                string.IsNullOrEmpty(thread) || !string.IsNullOrEmpty(claude) ||
                (!string.IsNullOrEmpty(codex) && !string.Equals(codex, thread, StringComparison.OrdinalIgnoreCase)))
                throw new McpException("Conflicting or invalid scratch session identity. " + guidance);
            codex = thread;
        }
        try {
            var (provider, session) = DiscussionSigner.ParseIdentity(
                string.IsNullOrEmpty(codex) ? null : codex, string.IsNullOrEmpty(claude) ? null : claude);
            return new(provider, Guid.Parse(session));
        } catch (InvalidOperationException) {
            throw new McpException("Scratch requires one native session UUID or Codex thread metadata. " + guidance);
        }
    }
}
