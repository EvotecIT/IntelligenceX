namespace IntelligenceX.Ledger.Contracts;

public sealed partial class LedgerReadClient {
    private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal Task<CoordinationWork> RecoverAskAsync(CoordinationAsk ask, CancellationToken token) =>
        PostAsync("ask/recover", ask, LedgerReadJson.Default.CoordinationAsk, LedgerReadJson.Default.CoordinationWork, token,
            LedgerJson.MaximumBatchBytes);

    /// <summary>Creates the goal and help request for one ask in a single call.</summary>
    public Task<CoordinationWork> AskAsync(CoordinationAsk ask, CancellationToken token = default) =>
        PostAsync("ask", ask, LedgerReadJson.Default.CoordinationAsk, LedgerReadJson.Default.CoordinationWork, token,
            LedgerJson.MaximumBatchBytes);

    /// <summary>Returns the provider, machine, model and effort an ask would get, without creating it. The ask is
    /// validated as <see cref="AskAsync"/> would validate it, so a rejection here is the rejection the ask would get.</summary>
    public Task<CoordinationAskPreview> PreviewAskAsync(CoordinationAsk ask, CancellationToken token = default) =>
        PostAsync("ask/preview", ask, LedgerReadJson.Default.CoordinationAsk, LedgerReadJson.Default.CoordinationAskPreview, token,
            LedgerJson.MaximumBatchBytes);

    /// <summary>Reads every machine's model catalog and the policy defaults through the coordination route.</summary>
    public Task<ModelCatalogReport> AskModelsAsync(CancellationToken token = default) =>
        GetAsync("api/coordination/v1/models", LedgerReadJson.Default.ModelCatalogReport, token, maximumBytes: MaximumCoordinationRecordBytes);

    /// <summary>Asks for this session to be woken once: when a pull request's checks finish, or after a delay.</summary>
    public Task<CoordinationWake> WakeAsync(CoordinationWakeRequest wake, CancellationToken token = default) =>
        PostAsync("wakes", wake, LedgerReadJson.Default.CoordinationWakeRequest, LedgerReadJson.Default.CoordinationWake, token);

    /// <summary>Reads one wake (its owner, the delivering host or an operator).</summary>
    public Task<CoordinationWake> WakeStatusAsync(string id, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/wakes/" + Uri.EscapeDataString(id), LedgerReadJson.Default.CoordinationWake, token, readRejection: true);

    /// <summary>Cancels a wake that has not been delivered (its owner or an operator).</summary>
    public Task<CoordinationWake> CancelWakeAsync(string id, CancellationToken token = default) =>
        PostAsync("wakes/" + Uri.EscapeDataString(id) + "/cancel", new CoordinationWakeDeliveryCommand("cancel", "cancel"),
            LedgerReadJson.Default.CoordinationWakeDeliveryCommand, LedgerReadJson.Default.CoordinationWake, token);

    /// <summary>Reads the due wakes this host has to deliver, optionally only one session's.</summary>
    public Task<CoordinationWakePage> WakesAsync(CancellationToken token = default, long afterOrder = 0, string? sessionId = null) =>
        GetAsync("api/coordination/v1/wakes?afterOrder=" + afterOrder.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            (sessionId is null ? "" : "&sessionId=" + Uri.EscapeDataString(sessionId)), LedgerReadJson.Default.CoordinationWakePage, token);

    internal Task<CoordinationWakePage> QueuedClaudeWakesAsync(Guid session, long? beforeOrder, CancellationToken token) =>
        GetAsync("api/coordination/v1/wakes/claude/queued?sessionId=" + session.ToString("D") +
            (beforeOrder is { } before ? "&beforeOrder=" + before.ToString(System.Globalization.CultureInfo.InvariantCulture) : ""),
            LedgerReadJson.Default.CoordinationWakePage, token);

    /// <summary>Reads whether this host has pending work for the exact Codex chat.</summary>
    public Task<CodexArchiveGuard> CodexArchiveGuardAsync(Guid threadId, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/wakes/codex/archive-guard/" + threadId.ToString("D"),
            LedgerReadJson.Default.CodexArchiveGuard, token);

    /// <summary>Queued Codex wakes this host can confirm without resending.</summary>
    public Task<CoordinationWakePage> QueuedCodexWakesAsync(long afterOrder = 0, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/wakes/codex/queued?afterOrder=" + afterOrder.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LedgerReadJson.Default.CoordinationWakePage, token);

    /// <summary>Starts or records one wake delivery (host).</summary>
    public Task<CoordinationWake> WakeDeliveryAsync(string id, CoordinationWakeDeliveryCommand command, CancellationToken token = default) =>
        WakeDeliveryAsync(id, command, null, token);

    // Older writers ignore the query parameter and never refresh an existing due result.
    internal async Task<CoordinationWake> WakeDeliveryAsync(string id, CoordinationWakeDeliveryCommand command, long? expectedOrder,
        CancellationToken token) {
        var route = "wakes/" + Uri.EscapeDataString(id) + "/delivery";
        if (expectedOrder is { } order) route += "?expectedOrder=" + order.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Task<CoordinationWake> RecordAsync(CoordinationWakeDeliveryCommand receipt) => PostAsync(route, receipt,
            LedgerReadJson.Default.CoordinationWakeDeliveryCommand, LedgerReadJson.Default.CoordinationWake, token);
        try {
            return await RecordAsync(command).ConfigureAwait(false);
        } catch (HttpRequestException error) when (command.Stage == "queued" &&
            (error is CoordinationCommandRejectedException { ErrorCode: "invalid-delivery-stage" } ||
                (command.QueueSendStartedAtUtc is not null || command.QueueTranscriptStartByte is not null) &&
                    error.StatusCode == System.Net.HttpStatusCode.BadRequest)) {
            // Older writers can reject the field before validating the stage. Record the same attempt in the
            // old format. This retries only the receipt, never the wake.
            return await RecordAsync(command with { Stage = "uncertain", QueueSendStartedAtUtc = null, QueueTranscriptStartByte = null })
                .ConfigureAwait(false);
        }
    }

    /// <summary>Raises a helper's question for its exact grant (host).</summary>
    public Task<CoordinationQuestion> RaiseQuestionAsync(string id, CoordinationQuestionCommand command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/questions", command,
            LedgerReadJson.Default.CoordinationQuestionCommand, LedgerReadJson.Default.CoordinationQuestion, token);

    /// <summary>Answers one open question (original requester).</summary>
    public Task<CoordinationQuestion> AnswerAsync(string id, int number, CoordinationAnswerCommand command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/questions/" + Number(number) + "/answer", command,
            LedgerReadJson.Default.CoordinationAnswerCommand, LedgerReadJson.Default.CoordinationQuestion, token);

    /// <summary>Starts or records one question-side or answer-side delivery (host).</summary>
    public async Task<CoordinationQuestion> QuestionDeliveryAsync(string id, int number, CoordinationQuestionDeliveryCommand command,
        CancellationToken token = default) {
        var route = "requests/" + Uri.EscapeDataString(id) + "/questions/" + Number(number) + "/delivery";
        Task<CoordinationQuestion> RecordAsync(CoordinationQuestionDeliveryCommand receipt) => PostAsync(route, receipt,
            LedgerReadJson.Default.CoordinationQuestionDeliveryCommand, LedgerReadJson.Default.CoordinationQuestion, token);
        try {
            return await RecordAsync(command).ConfigureAwait(false);
        } catch (HttpRequestException error) when (command.SendStartedAtUtc is not null &&
            error.StatusCode == System.Net.HttpStatusCode.BadRequest) {
            // An older writer rejects the optional clock evidence before recording the receipt.
            return await RecordAsync(command with { SendStartedAtUtc = null }).ConfigureAwait(false);
        }
    }

    /// <summary>Records native queue or turn evidence for the original question attempt (recipient host).</summary>
    public Task<CoordinationQuestion> QuestionPickupAsync(string id, int number, CoordinationQuestionPickupCommand command,
        CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/questions/" + Number(number) + "/pickup", command,
            LedgerReadJson.Default.CoordinationQuestionPickupCommand, LedgerReadJson.Default.CoordinationQuestion, token);

    /// <summary>Reads open questions whose native Codex pickup can be verified by this host.</summary>
    public Task<CoordinationQuestionPage> CodexQuestionsAwaitingPickupAsync(long afterOrder = 0, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/questions/codex/pickup" + DeliveryQuery(afterOrder, null, null),
            LedgerReadJson.Default.CoordinationQuestionPage, token);

    /// <summary>Reads the questions, notices and answers this host has to deliver.</summary>
    public Task<CoordinationQuestionPage> QuestionsAsync(CancellationToken token = default, long afterOrder = 0) =>
        QuestionsAsync(afterOrder, null, null, token);

    /// <summary>Reads one recipient's questions and notices before the service applies its page limit.</summary>
    public Task<CoordinationQuestionPage> QuestionsAsync(long afterOrder, string? provider, string? sessionId, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/questions" + DeliveryQuery(afterOrder, provider, sessionId),
            LedgerReadJson.Default.CoordinationQuestionPage, token);

    private static string DeliveryQuery(long afterOrder, string? provider, string? sessionId) =>
        "?afterOrder=" + afterOrder.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        (provider is null ? "" : "&provider=" + Uri.EscapeDataString(provider)) +
        (sessionId is null ? "" : "&sessionId=" + Uri.EscapeDataString(sessionId));

    /// <summary>Records tokens spent for one request (host).</summary>
    public Task<CoordinationUsageView> RecordUsageAsync(string id, CoordinationUsage usage, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/usage", usage,
            LedgerReadJson.Default.CoordinationUsage, LedgerReadJson.Default.CoordinationUsageView, token);

    /// <summary>Reports a problem with the Ledger itself; repeated reports of one problem count toward a single issue.</summary>
    public Task<LedgerProblemView> ReportProblemAsync(LedgerProblemReport report, CancellationToken token = default) =>
        PostAsync("problems", report, LedgerReadJson.Default.LedgerProblemReport, LedgerReadJson.Default.LedgerProblemView, token);

    /// <summary>Reads the tokens recorded for one request.</summary>
    public Task<CoordinationUsageView> UsageAsync(string id, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/requests/" + Uri.EscapeDataString(id) + "/usage", LedgerReadJson.Default.CoordinationUsageView, token);

    /// <summary>Reads token totals for one UTC day.</summary>
    public Task<CoordinationUsageReport> UsageReportAsync(DateOnly day, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/usage?date=" + day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            LedgerReadJson.Default.CoordinationUsageReport, token);
}
