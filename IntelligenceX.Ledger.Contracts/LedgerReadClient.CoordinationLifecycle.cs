using System.Text.Json.Serialization.Metadata;

namespace IntelligenceX.Ledger.Contracts;

public sealed partial class LedgerReadClient {
    /// <summary>Operator review of a single retired ask. This never acknowledges its result.</summary>
    public Task<CoordinationResultOutbox> CloseUnverifiedAsync(string id, UnverifiedDisposition command, CancellationToken token = default) =>
        ResultCommandAsync(id, "close-unverified", command, LedgerReadJson.Default.UnverifiedDisposition, token);

    /// <summary>Record a negative disposition for a retired ask under an exact paused goal revision, without resuming it.</summary>
    public Task<CoordinationResultOutbox> ClosePausedUnverifiedAsync(string id, PausedDisposition command, CancellationToken token = default) =>
        ResultCommandAsync(id, "close-paused-unverified", command, LedgerReadJson.Default.PausedDisposition, token);

    public Task<CoordinationWork> RerouteAsync(string id, ProviderReroute command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/reroute", command,
            LedgerReadJson.Default.ProviderReroute, LedgerReadJson.Default.CoordinationWork, token);

    /// <summary>Cancels this original requester's queued generation-zero intent with an immutable reason.</summary>
    public Task<CoordinationWork> CancelAsync(string id, CoordinationCancellation command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/cancel", command,
            LedgerReadJson.Default.CoordinationCancellation, LedgerReadJson.Default.CoordinationWork, token);

    /// <summary>Records qualified exclusion for an expired or old-boot grant without retrying native execution.</summary>
    public Task<CoordinationWork> ReconcileAsync(CoordinationReconciliation command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(command.RequestId) + "/reconcile", command,
            LedgerReadJson.Default.CoordinationReconciliation, LedgerReadJson.Default.CoordinationWork, token);

    /// <summary>Uses an operator principal to reauthorize exact unsent pending work after an authorized Resume.</summary>
    public Task<CoordinationWork> ReauthorizeAsync(CoordinationReauthorization command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(command.RequestId) + "/reauthorize", command,
            LedgerReadJson.Default.CoordinationReauthorization, LedgerReadJson.Default.CoordinationWork, token);

    /// <summary>Publishes one bounded substantive result for the exact bound native assignment.</summary>
    public Task<CoordinationArtifact> PublishResultAsync(string id, CoordinationArtifactCommand command, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/result/content", command,
            LedgerReadJson.Default.CoordinationArtifactCommand, LedgerReadJson.Default.CoordinationArtifact, token);

    /// <summary>Retrieves the actual answer for an authorized terminal request, independently of delivery acknowledgement.</summary>
    public Task<CoordinationArtifact> ResultContentAsync(string id, CancellationToken token = default) =>
        GetAsync(RequestRoute(id) + "/result/content", LedgerReadJson.Default.CoordinationArtifact, token);

    /// <summary>Reads result content with its verified work state for a receiving chat's notice.</summary>
    public Task<CoordinationArtifact> DeliveryResultContentAsync(string id, CancellationToken token = default) =>
        GetAsync(RequestRoute(id) + "/result/content?delivery=true", LedgerReadJson.Default.CoordinationArtifact, token);

    /// <summary>Reads bounded result intents visible to this requester or the enrolled destination host.</summary>
    public Task<CoordinationResultPage> ResultsAsync(CancellationToken token = default, long afterOrder = 0) =>
        ResultsAsync(afterOrder, null, null, token);

    /// <summary>Reads one recipient's deliverable results before the service applies its page limit.</summary>
    public Task<CoordinationResultPage> ResultsAsync(long afterOrder, string? provider, string? sessionId, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/results" + DeliveryQuery(afterOrder, provider, sessionId),
            LedgerReadJson.Default.CoordinationResultPage, token);

    internal Task<InboxPickupPage> InboxPickupsAsync(Guid session, long? before, CancellationToken token) =>
        GetAsync("api/coordination/v1/inbox-pickups/" + session.ToString("D") +
            (before is null ? "" : "?before=" + before.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            LedgerReadJson.Default.InboxPickupPage, token);

    /// <summary>Reads outstanding cleanup obligations independently of active worker capacity.</summary>
    public Task<CoordinationRetirementPage> RetirementsAsync(CancellationToken token = default, long afterOrder = 0) =>
        GetAsync("api/coordination/v1/retirements?afterOrder=" + afterOrder.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LedgerReadJson.Default.CoordinationRetirementPage, token);

    /// <summary>Reads the exact original recipient and delivery receipts for one substantive result.</summary>
    public Task<CoordinationResultOutbox> ResultAsync(string id, CancellationToken token = default) =>
        GetAsync(RequestRoute(id) + "/result", LedgerReadJson.Default.CoordinationResultOutbox, token);

    /// <summary>Reads the exact helper's retained cleanup steps and any protected-workspace hold.</summary>
    public Task<CoordinationRetirement> RetirementAsync(string id, CancellationToken token = default) =>
        GetAsync(RequestRoute(id) + "/retirement", LedgerReadJson.Default.CoordinationRetirement, token);

    /// <summary>Binds a host-observed native session and workspace before that helper executes the request.</summary>
    public Task<CoordinationSessionBinding> BindSessionAsync(CoordinationSessionBinding binding, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(binding.RequestId) + "/binding", binding,
            LedgerReadJson.Default.CoordinationSessionBinding, LedgerReadJson.Default.CoordinationSessionBinding, token);

    /// <summary>Commits the exclusive result-send intent before calling the native destination.</summary>
    public Task<CoordinationResultOutbox> BeginResultAsync(string id, CoordinationDeliveryIntent command, CancellationToken token = default) =>
        ResultCommandAsync(id, "begin", command, LedgerReadJson.Default.CoordinationDeliveryIntent, token);

    /// <summary>Records submitted, uncertain or qualified negative delivery evidence without replaying input.</summary>
    public Task<CoordinationResultOutbox> ResultReceiptAsync(string id, CoordinationDeliveryCommand command, CancellationToken token = default) =>
        ResultCommandAsync(id, "receipts", command, LedgerReadJson.Default.CoordinationDeliveryCommand, token);

    /// <summary>Records original-requester consumption during useful work, separately from transport acknowledgement.</summary>
    public Task<CoordinationResultOutbox> ConsumeResultAsync(string id, CoordinationConsumption command, CancellationToken token = default) =>
        ResultCommandAsync(id, "consume", command, LedgerReadJson.Default.CoordinationConsumption, token);

    /// <summary>Records one verified retirement step; it does not perform native archive or deletion itself.</summary>
    public Task<CoordinationRetirement> RetireAsync(CoordinationRetirementReceipt receipt, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(receipt.Binding.RequestId) + "/retirement", receipt,
            LedgerReadJson.Default.CoordinationRetirementReceipt, LedgerReadJson.Default.CoordinationRetirement, token);

    /// <summary>Asks the owning machine to delete a finished helper's workspace with everything in it.</summary>
    public Task<CoordinationRetirement> RemoveWorkspaceAsync(string id, CancellationToken token = default) =>
        RemoveWorkspaceAsync(id, null, token);

    /// <summary>Renew disposal authority after reviewing changes at the exact held revision.</summary>
    public Task<CoordinationRetirement> RemoveWorkspaceAsync(string id, long? reviewedRevision, CancellationToken token) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/workspace/remove", new(true) { ReviewedRevision = reviewedRevision },
            LedgerReadJson.Default.CoordinationWorkspaceRemoval, LedgerReadJson.Default.CoordinationRetirement, token);

    private static string RequestRoute(string id) => "api/coordination/v1/requests/" + Uri.EscapeDataString(id);

    private Task<CoordinationResultOutbox> ResultCommandAsync<T>(string id, string action, T command,
        JsonTypeInfo<T> type, CancellationToken token) => PostAsync("requests/" + Uri.EscapeDataString(id) + "/result/" + action,
            command, type, LedgerReadJson.Default.CoordinationResultOutbox, token);
}

/// <summary>Operator's exact historical review, conditional on the original delivery attempt.</summary>
public sealed record UnverifiedDisposition(long Generation, string ResultRef, string AttemptId, string ReviewRef);

/// <summary>Explicit operator review while the goal remains paused. A stopped goal cannot be reviewed this way.</summary>
public sealed record PausedDisposition(string GoalId, long GoalRevision, UnverifiedDisposition Review);
