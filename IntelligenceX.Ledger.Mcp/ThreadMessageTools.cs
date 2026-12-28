using System.ComponentModel;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Addressed delivery to an existing session through the destination host's normal client.</summary>
[McpServerToolType]
public sealed class ThreadMessageTools(LedgerReadClient client, LocalRoute? localRoute = null) {
    [McpServerTool(Name = "message", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Send user-authorized text to one exact existing session on an enrolled machine. Provide a stable id, project, machine, provider and full session UUID. mode=now allows 30 seconds for pickup. mode=queue allows later delivery and reaches a chat that is open in the Codex app; mode=now is refused there. Claude requires its enrolled native inbox. A Claude app job sharing the host inbox must return follow-ups with its result. apply=true is required. Specify your own senderSessionId and senderProvider if the current client does not supply them. Acceptance is not delivery. Never reuse an id with changed text or routing.")]
    public Task<CoordinationThreadMessageStatus> Send(string id, string project, string machine, string provider,
        string sessionId, string text, string mode, bool apply = false, string? senderSessionId = null, string? senderProvider = null,
        CancellationToken token = default) {
        RequireApply(apply);
        var from = Sender(id, senderSessionId, senderProvider);
        localRoute?.RequireDistinctInbox(from);
        return Command(client.SendThreadMessageAsync(new(id, Project(project), machine, provider, sessionId, text, mode, from.Provider, from.SessionId), token),
            id, "message", token);
    }

    [McpServerTool(Name = "message_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check one addressed message by its immutable id. Accepted, held, sending, queued, delivered, refused, cancelled and uncertain are distinct. Queued means the session has not taken it yet: never report it as received. Claude delivery requires a matching native inbox receipt and assistant turn.")]
    public Task<object> Status(string id, CancellationToken token = default) =>
        ReadLookup.ReadAsync(client.ThreadMessageStatusAsync(id, token), nameof(id), id, "message-not-found");

    [McpServerTool(Name = "message_cancel", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Withdraw a message you sent whose delivery has not begun. One already handed to the session's client is refused with message-delivery-started.")]
    public Task<CoordinationThreadMessageStatus> Cancel(string id, CancellationToken token = default) =>
        Command(client.CancelThreadMessageAsync(id, token), id, "message_cancel", token);

    [McpServerTool(Name = "message_reply", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Send an authorized reply to the original sender of a Ledger message. Use a new stable reply id, the original message id, and an explicit mode of now or queue. Claude replies made before Stop must use queue and remain held until the original turn is observed. apply=true is required.")]
    public Task<CoordinationThreadMessageStatus> Reply(string id, string originalId, string text, string mode,
        bool apply = false, string? senderSessionId = null, string? senderProvider = null, CancellationToken token = default) {
        RequireApply(apply);
        var from = Sender(id, senderSessionId, senderProvider);
        localRoute?.RequireDistinctInbox(from);
        return Command(client.ReplyToThreadMessageAsync(originalId, new(id, text, mode, from.Provider, from.SessionId), token),
            id, "message_reply", token);
    }

    // Keep an explicit project ID as written and pass qualified repository identities to the service.
    internal static string Project(string? project) =>
        DeclarationValidation.Identifier(project) ? project! : AskTools.ProjectName(project ?? "") ?? project ?? "";

    // The sending session, refused as invalid-message-sender with its hint when it is missing or names an unknown provider.
    private static (string Provider, string SessionId) Sender(string id, string? sessionId, string? provider) {
        try { return AskTools.CurrentSession(sessionId, provider); }
        catch (McpException error) {
            throw new McpException(JsonSerializer.Serialize(new {
                id, outcome = "refused", reason = "invalid-message-sender", hint = Hints["invalid-message-sender"]
            }), error);
        }
    }

    /// <summary>What to change for the refusals a caller can fix itself.</summary>
    private static readonly Dictionary<string, string> Hints = new(StringComparer.Ordinal) {
        ["invalid-message-id"] = "id is a stable identifier of letters, digits, '.', '-', '_' or ':', at most 120 characters. IDs matching peer- plus 64 lowercase hex characters are reserved.",
        ["invalid-message-project"] = "project is a repository name such as CanopyX, owner/name, or a clone URL.",
        ["invalid-message-machine"] = "Use a machine ID listed in the Ledger policy.",
        ["invalid-message-provider"] = "provider is codex or claude.",
        ["invalid-message-session"] = "sessionId is the target session's full UUID (session_status gives it).",
        ["invalid-message-sender"] = "Pass senderSessionId (this session's full UUID) and senderProvider (codex or claude).",
        ["invalid-message-text"] = "text is not empty and at most 8 KB of UTF-8.",
        ["invalid-message-mode"] = "mode is now or queue."
    };

    private static void RequireApply(bool apply) {
        if (!apply) throw new McpException("{\"outcome\":\"refused\",\"reason\":\"apply-required\"}");
    }

    private static async Task<CoordinationThreadMessageStatus> Command(Task<CoordinationThreadMessageStatus> task, string id,
        string tool, CancellationToken token) {
        try { return await task.ConfigureAwait(false); }
        catch (LedgerUnreachableException error) { throw Unreachable.Exception(error, id, tool, retried: true); }
        catch (CoordinationCommandRejectedException error) {
            throw new McpException(Hints.TryGetValue(error.ErrorCode, out var hint)
                ? JsonSerializer.Serialize(new { id, outcome = "refused", reason = error.ErrorCode, hint })
                : JsonSerializer.Serialize(new { id, outcome = "refused", reason = error.ErrorCode }), error);
        } catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) {
            throw new McpException(JsonSerializer.Serialize(new { id, outcome = "refused", reason = "credentials-refused" }), error);
        } catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or JsonException or OperationCanceledException) {
            throw new McpException(JsonSerializer.Serialize(new {
                id, outcome = "uncertain", retry = "Call " + tool + " again with the same id and arguments."
            }), error);
        }
    }
}
