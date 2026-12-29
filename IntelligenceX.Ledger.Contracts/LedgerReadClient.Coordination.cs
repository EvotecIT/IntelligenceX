using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace IntelligenceX.Ledger.Contracts;

public sealed partial class LedgerReadClient {
    // Full question history and a single previously admitted assignment can exceed the ordinary response budget after JSON escaping.
    private const int MaximumCoordinationRecordBytes = 8 * 1024 * 1024;
    /// <summary>Uses the same bounded transport with a separately enrolled coordination principal.</summary>
    public static LedgerReadClient ForCoordination(CoordinationClientSettings settings) => new(settings.TransportSettings());
    internal static LedgerReadClient ForCoordination(CoordinationClientSettings settings, LedgerTransportLimits limits) =>
        new(settings.TransportSettings(), limits);
    internal Task<ScratchResult> ScratchAsync(ScratchCommand command, CancellationToken token) =>
        PostAsync("scratch", command, LedgerReadJson.Default.ScratchCommand, LedgerReadJson.Default.ScratchResult, token);

    public Task<CoordinationSummary> CoordinationStatusAsync(string project, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/summary?project=" + Uri.EscapeDataString(project), LedgerReadJson.Default.CoordinationSummary, token);
    /// <summary>Confirms that a permitted catalog project identifies the caller's exact GitHub checkout.</summary>
    public async Task<bool> IsCheckoutProjectAsync(string project, string repository, CancellationToken token = default) =>
        (await GetAsync("api/coordination/v1/requests/checkout-project?project=" + Uri.EscapeDataString(project) +
            "&repository=" + Uri.EscapeDataString(repository), LedgerReadJson.Default.CoordinationAcknowledgement, token).ConfigureAwait(false)).Acknowledged;
    public Task<CoordinationRequestView> RequestAsync(string id, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/requests/" + Uri.EscapeDataString(id), LedgerReadJson.Default.CoordinationRequestView, token,
            maximumBytes: MaximumCoordinationRecordBytes);
    public Task<CoordinationWorkPage> AssignedAsync(CancellationToken token = default, long afterOrder = 0) =>
        GetAsync("api/coordination/v1/requests?afterOrder=" + afterOrder.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LedgerReadJson.Default.CoordinationWorkPage, token, maximumBytes: MaximumCoordinationRecordBytes);
    /// <summary>Reads queued review candidates that this enrolled host may prepare, without admitting work.</summary>
    public Task<CoordinationWorkPage> ReviewCandidatesAsync(CancellationToken token = default, long afterOrder = 0) =>
        GetAsync("api/coordination/v1/requests/review-candidates?afterOrder=" + afterOrder.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LedgerReadJson.Default.CoordinationWorkPage, token, maximumBytes: MaximumCoordinationRecordBytes);
    public Task<CoordinationChanges> ChangesAsync(long after, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/changes?after=" + after, LedgerReadJson.Default.CoordinationChanges, token);
    public Task<CoordinationGoal> GoalAsync(string id, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/goals/" + Uri.EscapeDataString(id), LedgerReadJson.Default.CoordinationGoal, token);
    public Task<CoordinationPolicy> PolicyAsync(CancellationToken token = default) =>
        GetAsync("api/coordination/v1/policy", LedgerReadJson.Default.CoordinationPolicy, token);
    /// <summary>The policy narrowed to the calling host's own machine.</summary>
    public Task<CoordinationPolicy> HostPolicyAsync(CancellationToken token = default) =>
        GetAsync("api/coordination/v1/hosts/policy", LedgerReadJson.Default.CoordinationPolicy, token);
    /// <summary>Reads policy through the ordinary read credential.</summary>
    public Task<CoordinationPolicy> ReadPolicyAsync(CancellationToken token = default) =>
        GetAsync("api/ledger/v1/policy", LedgerReadJson.Default.CoordinationPolicy, token);
    public Task<CoordinationGoal> SetGoalAsync(CoordinationGoalCommand command, CancellationToken token = default) =>
        PostAsync("goals", command, LedgerReadJson.Default.CoordinationGoalCommand, LedgerReadJson.Default.CoordinationGoal, token);
    public Task<CoordinationPolicy> SetPolicyAsync(CoordinationPolicyCommand command, CancellationToken token = default) =>
        PostAsync("policy", command, LedgerReadJson.Default.CoordinationPolicyCommand, LedgerReadJson.Default.CoordinationPolicy, token);
    public Task<CoordinationPolicy> SetPolicyValueAsync(PolicyValueCommand command, CancellationToken token = default) =>
        PostAsync("policy/value", command, LedgerReadJson.Default.PolicyValueCommand, LedgerReadJson.Default.CoordinationPolicy, token);
    /// <summary>Operator only: reservations waiting because they asked for longer than policy allows.</summary>
    public Task<LeaseApprovalList> PendingLeaseApprovalsAsync(CancellationToken token = default) =>
        GetAsync("api/coordination/v1/lease-approvals", LedgerReadJson.Default.LeaseApprovalList, token);
    /// <summary>Operator only: approves (optionally with a different TTL) or denies one waiting reservation.</summary>
    public Task<LeaseReply> ApproveLeaseAsync(LeaseApproval approval, CancellationToken token = default) =>
        PostAsync("lease-approvals", approval, LedgerReadJson.Default.LeaseApproval, LedgerReadJson.Default.LeaseReply, token);
    public Task<CoordinationWork> SubmitAsync(CoordinationRequest request, bool apply = false, CancellationToken token = default) =>
        PostAsync(apply ? "requests" : "requests/preview", request, LedgerReadJson.Default.CoordinationRequest,
            LedgerReadJson.Default.CoordinationWork, token, LedgerJson.MaximumBatchBytes);
    public Task<CoordinationWork> AcceptAsync(string id, string resultRef, CancellationToken token = default) =>
        PostAsync("requests/" + Uri.EscapeDataString(id) + "/accept", new(resultRef), LedgerReadJson.Default.CoordinationAcceptance, LedgerReadJson.Default.CoordinationWork, token);
    public async Task<CoordinationWork> ReceiptAsync(string id, string stage, ExecutionReceipt receipt, CancellationToken token = default) {
        var route = "requests/" + Uri.EscapeDataString(id) + "/receipts/" + Uri.EscapeDataString(stage);
        Task<CoordinationWork> RecordAsync(ExecutionReceipt value) => PostAsync(route, value,
            LedgerReadJson.Default.ExecutionReceipt, LedgerReadJson.Default.CoordinationWork, token);
        try {
            return await RecordAsync(receipt).ConfigureAwait(false);
        } catch (HttpRequestException error) when (stage == "terminal" && receipt is { Succeeded: false, FailureCode: not null } &&
            error.StatusCode == System.Net.HttpStatusCode.BadRequest) {
            // An older writer rejects the optional field before dispatch. Complete the same failed receipt;
            // the immutable result still contains the cause and the recovery location.
            return await RecordAsync(receipt with { FailureCode = null }).ConfigureAwait(false);
        }
    }
    /// <summary>Records a request finished in a machine's local store, under its own id. Never schedules it again. A whole
    /// archive entry (questions, answers and the result) can exceed a command's bound, so it may use the service's request
    /// body limit.</summary>
    public Task<CoordinationAcknowledgement> ImportAsync(CoordinationImport import, CancellationToken token = default) =>
        PostAsync("imports", import, LedgerReadJson.Default.CoordinationImport, LedgerReadJson.Default.CoordinationAcknowledgement, token,
            CoordinationImport.MaximumRequestBytes);
    /// <summary>Publishes this machine's client model lists and the models its recent sessions ran.</summary>
    public Task<CoordinationAcknowledgement> PublishModelCatalogAsync(MachineModelSnapshot snapshot, CancellationToken token = default) =>
        PostAsync("hosts/model-catalog", snapshot, LedgerReadJson.Default.MachineModelSnapshot, LedgerReadJson.Default.CoordinationAcknowledgement, token,
            LedgerJson.MaximumBatchBytes);
    public Task<CoordinationAcknowledgement> PublishModelUsageAsync(ModelUsageSnapshot snapshot, CancellationToken token = default) =>
        PostAsync("hosts/model-usage", snapshot, LedgerReadJson.Default.ModelUsageSnapshot, LedgerReadJson.Default.CoordinationAcknowledgement, token);
    public Task<CoordinationAcknowledgement> HostAsync(CoordinationHost host, CancellationToken token = default) =>
        PostAsync("hosts", host, LedgerReadJson.Default.CoordinationHost, LedgerReadJson.Default.CoordinationAcknowledgement, token);

    /// <summary>Report the running executable's build separately from the durable grant state.</summary>
    public Task<CoordinationAcknowledgement> HostAsync(CoordinationHost host, CancellationToken token, Guid buildId) =>
        PostAsync("hosts", host, LedgerReadJson.Default.CoordinationHost, LedgerReadJson.Default.CoordinationAcknowledgement, token,
            buildId: buildId);
    public Task<CoordinationAcknowledgement> WorkerAsync(CoordinationWorker worker, CancellationToken token = default) =>
        PostAsync("workers", worker, LedgerReadJson.Default.CoordinationWorker, LedgerReadJson.Default.CoordinationAcknowledgement, token);
    /// <summary>Prepares a source only while the worker has no occupied or unconsumed assignment.
    /// Refreshes retaining the same candidate remain valid during an assignment.</summary>
    public Task<CoordinationAcknowledgement> PrepareWorkerAsync(CoordinationWorker worker, CancellationToken token = default) =>
        PostAsync("workers/prepare", worker, LedgerReadJson.Default.CoordinationWorker, LedgerReadJson.Default.CoordinationAcknowledgement, token);
    /// <summary>Registers or renews a hash-only requester through its explicitly enabled authenticated host.</summary>
    public Task<RequesterEnrollment> EnrollRequesterAsync(RequesterEnrollment enrollment, CancellationToken token = default) =>
        PostAsync("requesters", enrollment, LedgerReadJson.Default.RequesterEnrollment, LedgerReadJson.Default.RequesterEnrollment, token);
    /// <summary>Looks up a native session on the caller host. Only an explicit successful null denotes absence.</summary>
    public Task<CoordinationWorkerStatus> WorkerStatusAsync(string provider, string sessionId, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/workers/" + Uri.EscapeDataString(provider) + "/" + Uri.EscapeDataString(sessionId),
            LedgerReadJson.Default.CoordinationWorkerStatus, token);

    private async Task<TResult> PostAsync<T, TResult>(string route, T value, JsonTypeInfo<T> inputType,
        JsonTypeInfo<TResult> outputType, CancellationToken token, int maximumBytes = 65536, Guid? buildId = null) {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, inputType);
        if (bytes.Length > maximumBytes) throw new InvalidDataException("Coordination command exceeds its bound.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_requestLimit);
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/coordination/v1/" + route) { Content = content };
        if (value is CoordinationHost { DriveNotResponding: true }) message.Headers.Add(CoordinationHost.DriveWarningHeader, "1");
        if (value is LedgerProblemReport && !buildId.HasValue) message.Headers.Add(ComponentBuild.Header, ComponentBuild.Describe());
        if (buildId.HasValue) {
            message.Headers.Add("X-Ledger-Version", buildId.Value.ToString("N"));
            message.Headers.Add(ComponentBuild.Header, ComponentBuild.Describe());
        }
        using var response = await SendAsync(_commands, message, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            await ThrowCommandRejectionAsync(response, deadline.Token).ConfigureAwait(false);
        return await ReadResponseAsync(response, outputType, deadline.Token).ConfigureAwait(false);
    }

    private static async Task ThrowCommandRejectionAsync(HttpResponseMessage response, CancellationToken token) {
        const int maximumErrorBytes = 4096;
        if (response.Content.Headers.ContentLength > maximumErrorBytes) return;
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[maximumErrorBytes + 1];
        var length = 0;
        while (length < bytes.Length) {
            var count = await input.ReadAsync(bytes.AsMemory(length), token).ConfigureAwait(false);
            if (count == 0) break;
            length += count;
        }
        if (length > maximumErrorBytes) return;
        string? code;
        try {
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            var properties = document.RootElement.EnumerateObject().ToArray();
            if (properties.Length != 1 || properties[0].Name != "error" ||
                properties[0].Value.ValueKind != JsonValueKind.String) return;
            code = properties[0].Value.GetString();
        } catch (JsonException) { return; }
        if (code is not { Length: > 0 and <= 128 } ||
            code.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))) return;
        throw new CoordinationCommandRejectedException(code);
    }
}

public sealed record CoordinationAcknowledgement(bool Acknowledged, int? GrantSeconds = null) {
    /// <summary>The current ask policy, returned to hosts with each heartbeat so their limits follow policy changes.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AskPolicy? Ask { get; init; }
    /// <summary>True from a service that renews the grants a host lists in <see cref="CoordinationHost.ActiveGrants"/>.
    /// A host lists them only after this, because an older service rejects the unknown field.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RenewsActiveGrants { get; init; }
    /// <summary>Send scratch totals only after the writer advertises support for the heartbeat field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptsScratch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptsObservations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptsProviderBlocks { get; init; }
    /// <summary>The policy revision, so a host can keep a current copy for its local store (read with
    /// <see cref="LedgerReadClient.HostPolicyAsync"/>). Older services don't send it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? PolicyRevision { get; init; }
    /// <summary>The projects the host's principal may work in, for the principals of its local store.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Projects { get; init; }
    /// <summary>Exact repository-to-project mappings authorized for the authenticated host's local store.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? RepositoryAliases { get; init; }
    /// <summary>Configured forward mappings for explicit grants that do not imply canonical repository identity.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ExplicitRepositoryProjects { get; init; }
}

/// <summary>A finished request a machine handled in its local store while the Ledger was unreachable: its archive entry
/// as the local store wrote it, and the result content its result reference names.</summary>
public sealed record CoordinationImport(JsonElement Entry, string? Content) {
    /// <summary>Wire budget for an archived request, including a long brief and escaped question and result text.</summary>
    public const int MaximumRequestBytes = 1536 * 1024;

    /// <summary>The ask's display title, kept with it so a retry with the same title still matches.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }
}
