using System.ComponentModel;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Host-local tickets. There is deliberately no fallback to the remote writer.</summary>
[McpServerToolType]
public sealed class ScratchTools(LocalRoute local) {
    [McpServerTool(Name = "scratch_allocate", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Allocate disposable storage on this machine before writing. Supply a new operationId UUID per allocation and reuse it on retry. Only write to an allocated result. Keep the ticket ID for cleanup.")]
    public Task<ScratchResult> Allocate(Guid operationId, CancellationToken token = default) =>
        Run("allocate", token, operationId: operationId);

    [McpServerTool(Name = "scratch_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one local ticket owned by this session. Queued is pending. Verify deleted and filesystem absence before closing out.")]
    public Task<ScratchResult> Status(Guid id, CancellationToken token = default) => Run("status", token, id);

    [McpServerTool(Name = "scratch_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List this session's outstanding local tickets and machine-wide totals. Pass next as after. Review means seven days without observed writes, never permission to delete. Use the owning machine's cleanup list CLI for operator review.")]
    public Task<ScratchResult> List(Guid? after = null, CancellationToken token = default) => Run("list", token, after: after);

    [McpServerTool(Name = "scratch_delete", Destructive = true, OpenWorld = false)]
    [Description("Queue permanent removal of this session's exact allocated directory after its last use. Requires authorized cleanup and apply=true. Poll scratch_status.")]
    public Task<ScratchResult> Delete(Guid id, bool apply = false, CancellationToken token = default) =>
        apply ? Run("delete", token, id) : throw new McpException("Confirm disposal with apply=true.");

    [McpServerTool(Name = "scratch_cancel", Destructive = false, OpenWorld = false)]
    [Description("Retain this session's queued or held directory if the agent has not claimed it. Check the returned state.")]
    public Task<ScratchResult> Cancel(Guid id, CancellationToken token = default) => Run("cancel", token, id);

    private async Task<ScratchResult> Run(string action, CancellationToken token, Guid? id = null, Guid? operationId = null, Guid? after = null) {
        var route = local.Current() ?? throw new McpException("Local agent unavailable. Use the owning machine's Ledger cleanup CLI.");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_THREAD_ID")) &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID")))
            throw new McpException("Ambiguous native session. Use the local Ledger cleanup CLI.");
        var (provider, session) = AskTools.CurrentSession();
        if (!Guid.TryParseExact(session, "D", out var owner) || owner == Guid.Empty)
            throw new McpException("Native session UUID unavailable. Use the local Ledger cleanup CLI.");
        return await route.Client.ScratchAsync(new(action, new(provider, owner), id, operationId, after), token).ConfigureAwait(false);
    }
}
