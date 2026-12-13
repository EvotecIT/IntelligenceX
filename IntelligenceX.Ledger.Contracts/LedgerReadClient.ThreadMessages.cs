namespace IntelligenceX.Ledger.Contracts;

public sealed partial class LedgerReadClient {
    internal Task<CoordinationWakePage> ClaudeMessagesAsync(Guid session, long afterOrder, CancellationToken token) =>
        GetAsync($"api/coordination/v1/messages/claude/{session:D}/due?afterOrder={afterOrder}", LedgerReadJson.Default.CoordinationWakePage, token);

    internal Task<CoordinationWakePage> PendingClaudeMessagesAsync(Guid session, long? beforeOrder, CancellationToken token) =>
        GetAsync($"api/coordination/v1/messages/claude/{session:D}/pending" +
            (beforeOrder.HasValue ? $"?beforeOrder={beforeOrder.Value}" : ""), LedgerReadJson.Default.CoordinationWakePage, token);
    /// <summary>Reads addressed messages visible to this destination host, independently of legacy wakes.</summary>
    public Task<CoordinationWakePage> ThreadMessagesAsync(long afterOrder, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/messages" + DeliveryQuery(afterOrder, null, null), LedgerReadJson.Default.CoordinationWakePage, token);

    /// <summary>Claims an addressed delivery or records its receipt as the destination host.</summary>
    public Task<CoordinationWake> ThreadMessageDeliveryAsync(string id, CoordinationWakeDeliveryCommand command,
        CancellationToken token = default) => PostAsync("messages/" + Uri.EscapeDataString(id) + "/delivery", command,
            LedgerReadJson.Default.CoordinationWakeDeliveryCommand, LedgerReadJson.Default.CoordinationWake, token);

    /// <summary>Submits one immutable message to an exact existing session.</summary>
    public Task<CoordinationThreadMessageStatus> SendThreadMessageAsync(CoordinationThreadMessageRequest command, CancellationToken token = default) =>
        PostAsync("messages", command, LedgerReadJson.Default.CoordinationThreadMessageRequest,
            LedgerReadJson.Default.CoordinationThreadMessageStatus, token);

    /// <summary>Reads the sender-visible delivery state of one addressed message.</summary>
    public Task<CoordinationThreadMessageStatus> ThreadMessageStatusAsync(string id, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/messages/" + Uri.EscapeDataString(id), LedgerReadJson.Default.CoordinationThreadMessageStatus, token, readRejection: true);

    /// <summary>Withdraws an addressed message whose delivery hasn't begun.</summary>
    public Task<CoordinationThreadMessageStatus> CancelThreadMessageAsync(string id, CancellationToken token = default) =>
        PostAsync("messages/" + Uri.EscapeDataString(id) + "/cancel", new CoordinationAcknowledgement(true),
            LedgerReadJson.Default.CoordinationAcknowledgement, LedgerReadJson.Default.CoordinationThreadMessageStatus, token);

    /// <summary>Replies to the original sender of an addressed message.</summary>
    public Task<CoordinationThreadMessageStatus> ReplyToThreadMessageAsync(string id, CoordinationThreadMessageReply command,
        CancellationToken token = default) =>
        PostAsync("messages/" + Uri.EscapeDataString(id) + "/reply", command,
            LedgerReadJson.Default.CoordinationThreadMessageReply, LedgerReadJson.Default.CoordinationThreadMessageStatus, token);
}
