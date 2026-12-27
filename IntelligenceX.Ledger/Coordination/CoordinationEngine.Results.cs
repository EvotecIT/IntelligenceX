using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    internal const string Unverified = "closed-unverified";

    // Resuming advances the control revision. Retention needs active controls, never renewed permission to send.
    private bool RetentionAllowed(CoordinationWork work) =>
        state.Goals.TryGetValue(work.Request.GoalId, out var goal) && !goal.Paused && !goal.Stopped;

    // A previous writer could accept a worker's acknowledgment after an operator close.
    // Preserve both records and keep the conflict in view until an operator reviews the store.
    internal static bool ConflictingDisposition(CoordinationWork work, CoordinationResultOutbox? result) =>
        (result?.State == Unverified || work.Stages?.ContainsKey(Unverified) == true) &&
        (result?.ConsumedAtUtc is not null || work.Stages?.ContainsKey("accepted") == true);

    private bool RetiredUnverified(CoordinationWork work) => IsAsk(work) && work.Stages?.ContainsKey(Unverified) == true &&
        state.ResultOutbox.GetValueOrDefault(work.Request.Id) is { State: Unverified, ConsumedAtUtc: null } &&
        state.Retirements.GetValueOrDefault(work.Request.Id)?.CompletedAtUtc is not null;

    private static bool NativeHandoff(string? evidence) => evidence == "claude-hook-prompt" ||
        evidence?.StartsWith("codex-queued-", StringComparison.Ordinal) == true ||
        evidence?.StartsWith("codex-steer-", StringComparison.Ordinal) == true;

    // A paused operator review must leave outstanding queue and hook receipts reconcilable.
    // An interrupted send can have reached the same native transport without recording its receipt.
    internal static bool PendingNativePickup(CoordinationResultOutbox result) =>
        NativeHandoff(result.EvidenceRef) || result.EvidenceRef is null or "delivery-interrupted" or "codex-delivery-unresolved" ||
        result.AttemptId?.StartsWith("hook-", StringComparison.Ordinal) == true ||
        result.AttemptId?.StartsWith("pickup-", StringComparison.Ordinal) == true;

    internal CoordinationResultOutbox ClosePausedUnverified(string id, PausedDisposition command, CoordinationPrincipal caller) {
        Require(caller.Role == "operator", "disposition-role-denied");
        Require(command.Review is not null && state.Work.TryGetValue(id, out var work) &&
            work.Request.GoalId == command.GoalId && state.Goals.TryGetValue(command.GoalId, out var goal) &&
            goal.Paused && !goal.Stopped && goal.Revision == command.GoalRevision, "disposition-protected");
        return RecordUnverified(id, command.Review, caller, pausedReview: true);
    }

    /// <summary>Retain an explicit negative disposition without manufacturing delivery, acceptance or consumption.
    /// The original attempt stays fenced. Only ordinary retention may move the record to the archive.</summary>
    internal CoordinationResultOutbox CloseUnverified(string id, UnverifiedDisposition command, CoordinationPrincipal caller) =>
        RecordUnverified(id, command, caller, pausedReview: false);

    private CoordinationResultOutbox RecordUnverified(string id, UnverifiedDisposition command, CoordinationPrincipal caller,
        bool pausedReview) {
        Require(caller.Role == "operator", "disposition-role-denied");
        var result = Result(id, command.Generation);
        var work = state.Work[id];
        Require(IsAsk(work) && Terminal.Contains(work.State) && result.State is "uncertain" or Unverified && result.ConsumedAtUtc is null &&
            result.ResultRef == command.ResultRef && Id(command.AttemptId) && result.AttemptId == command.AttemptId &&
            Id(command.ReviewRef) && work.Stages?.ContainsKey("accepted") != true, "disposition-conflict");
        if (result.State == Unverified) {
            Require(result.HeldOn == command.ReviewRef, "disposition-conflict");
            return result;
        }
        Require((pausedReview ? !PendingNativePickup(result) : RetentionAllowed(work)) &&
            state.Retirements.GetValueOrDefault(id)?.CompletedAtUtc is not null &&
            !state.Work.Values.Any(other => other.Request.Dependencies.Contains(id) ||
                other.Request.Checkpoint.PredecessorRequest == id || other.Request.ReturnTo?.ParentRequestId == id) &&
            !state.Questions.Values.Any(q => q.RequestId == id && q.State == "asked" && q.Kind == "question"),
            "disposition-protected");
        state.ResultOutbox[id] = result = result with { State = Unverified, HeldOn = command.ReviewRef };
        Put(work, Unverified, caller.Id, command.ReviewRef);
        return result;
    }

    private CoordinationResultOutbox Result(string id, long generation) {
        Require(state.ResultOutbox.TryGetValue(id, out var result) && result.Generation == generation &&
            state.Work.TryGetValue(id, out var work) && work.Generation == generation &&
            work.ResultRef == result.ResultRef && SameCandidate(work.Request.Checkpoint, result.Candidate),
            "result-generation-conflict");
        return result;
    }

    private void DeliveryHost(CoordinationResultOutbox result, CoordinationPrincipal caller) =>
        Require(caller.Role == "host" && caller.MachineId == result.ReturnTo.MachineId, "result-host-conflict");

    /// <summary>False while the request's goal is paused, stopped or changed. Such a result isn't offered to the hosts, which
    /// would be refused on every attempt; it returns to their feed once that is lifted. A requester that isn't ready doesn't
    /// hide it, because the host refreshes the requester before it begins the delivery.</summary>
    internal bool DeliveryAllowed(CoordinationWork work) => state.Goals.TryGetValue(work.Request.GoalId, out var goal) &&
        !goal.Stopped && !goal.Paused && Authorized(work, goal);

    /// <summary>Persists the exclusive send intent before a destination host invokes its supported client.
    /// A persisted sending/uncertain attempt cannot be retried, including after restart. A new attempt id is
    /// permitted only after explicit not-submitted reconciliation, or release of a pre-submission hold.</summary>
    public CoordinationResultOutbox BeginResultDelivery(string id, long generation, string attemptId,
        CoordinationPrincipal caller) {
        var result = Result(id, generation);
        DeliveryHost(result, caller);
        Require(Id(attemptId) && result.ConsumedAtUtc is null && result.State is "intent" or "held" && result.AttemptId != attemptId,
            "delivery-needs-reconciliation");
        var attempts = state.ResultDeliveryAttempts?.GetValueOrDefault(id);
        Require(attempts is null || attempts.Generation != generation || !attempts.AttemptIds.Contains(attemptId),
            "delivery-needs-reconciliation");
        var work = state.Work[id];
        Require(DeliveryAllowed(work) && RequesterReady(work) &&
            MatchesRecipient(result.ReturnTo, out var recipient, IsAsk(work) || RootRequesterRecipient(work.Requester, result.ReturnTo)) &&
            Available(recipient), "result-recipient-held");
        if (result.ReturnTo.ParentRequestId is { } parentId) {
            Require(state.Work.TryGetValue(parentId, out var parent) &&
                parent.Generation == result.ReturnTo.ParentGeneration && !Terminal.Contains(parent.State) &&
                SameCandidate(parent.Request.Checkpoint, result.Candidate), "result-parent-held");
        }
        state.ResultDeliveryAttempts ??= [];
        if (attempts is null || attempts.Generation != generation)
            state.ResultDeliveryAttempts[id] = attempts = new(generation, []);
        attempts.AttemptIds.Add(attemptId);
        result = result with { State = "sending", AttemptId = attemptId, DeliveryHost = caller.Id, EvidenceRef = null, HeldOn = null,
            SendingAtUtc = now };
        state.ResultOutbox[id] = result;
        Note(id, "result-sending", caller.Id, generation, attemptId);
        return result;
    }

    /// <summary>Records transport evidence without accepting the result. Held is allowed only before a send;
    /// submitted and uncertain refer to the existing attempt. Not-submitted is an explicit negative observation,
    /// never a timeout. Duplicate receipts are idempotent and do not create another actionable continuation.</summary>
    public CoordinationResultOutbox RecordResultDelivery(string id, long generation, CoordinationDeliveryReceipt receipt,
        CoordinationPrincipal caller) {
        var result = Result(id, generation);
        DeliveryHost(result, caller);
        Require(Id(receipt.EvidenceRef) && Id(receipt.AttemptId), "invalid-delivery-receipt");
        if (result.State == "submitted" && receipt.Stage == "submitted" && result.DeliveryHost == caller.Id &&
            result.AttemptId == receipt.AttemptId && result.EvidenceRef == receipt.EvidenceRef) return result;
        // Old hosts can replay acknowledgements after a writer upgrade. Only native pickup
        // settles a queued, steered or attached result. Keep its original attempt for recovery.
        if (receipt.Stage == "submitted" && NativeHandoff(receipt.EvidenceRef))
            receipt = receipt with { Stage = "uncertain" };
        if (result.EvidenceRef == receipt.EvidenceRef &&
            (receipt.Stage == "held" && result.State == "held" ||
             result.AttemptId == receipt.AttemptId && result.DeliveryHost == caller.Id &&
             (result.State == receipt.Stage || receipt.Stage == "not-submitted" && result.State == "intent")))
            return result;
        if (receipt.Stage == "held") {
            Require(result.State is "intent" or "held", "delivery-needs-reconciliation");
            result = result with { State = "held", HeldOn = receipt.EvidenceRef, EvidenceRef = receipt.EvidenceRef };
        } else {
            Require(result.AttemptId == receipt.AttemptId && result.DeliveryHost == caller.Id &&
                result.State is "sending" or "uncertain", "delivery-attempt-conflict");
            Require(receipt.Stage is "submitted" or "uncertain" or "not-submitted", "invalid-delivery-stage");
            result = result with { State = receipt.Stage == "not-submitted" ? "intent" : receipt.Stage,
                EvidenceRef = receipt.EvidenceRef };
        }
        // An ask ends when its result reaches the asking session; there is no separate consumption step.
        if (IsAsk(state.Work[id]) && result.State == "submitted" && result.ConsumedAtUtc is null) {
            result = result with { ConsumedAtUtc = now };
            Put(state.Work[id], "accepted", caller.Id, result.ResultRef);
        }
        state.ResultOutbox[id] = result;
        Note(id, "result-" + receipt.Stage, caller.Id, generation, receipt.EvidenceRef);
        // A result queued into the asker's own Codex thread waits there for its next turn; a notice about it would only be
        // queued behind it, so none is sent.
        if (result.State == "uncertain" && !NativeHandoff(receipt.EvidenceRef))
            NoticeUncertainResult(id);
        if (result.ConsumedAtUtc is not null) Schedule();
        return result;
    }

    /// <summary>Records substantive consumption by the original enrolled requester for this exact result and
    /// candidate. A transport host cannot acknowledge on its behalf. Consumption can reconcile an uncertain send;
    /// it neither completes retirement nor clears goal controls.</summary>
    public CoordinationResultOutbox ConsumeResult(string id, long generation, string resultRef, WorkCheckpoint candidate,
        CoordinationPrincipal caller) {
        var result = Result(id, generation);
        Require(caller.Role == "client" && state.Work[id].Requester == caller.Id &&
            caller.WorkerId == result.ReturnTo.WorkerId && caller.MachineId == result.ReturnTo.MachineId &&
            MatchesRecipient(result.ReturnTo, out _, RootRequesterRecipient(state.Work[id].Requester, result.ReturnTo)) &&
            (caller.RequesterId is not null || caller.AllowsProject(result.Candidate.Project)) &&
            resultRef == result.ResultRef && candidate is not null && SameCandidate(candidate, result.Candidate),
            "result-consumption-conflict");
        Require(result.State != Unverified, "result-already-closed");
        if (result.ConsumedAtUtc is not null) return result;
        result = result with { ConsumedAtUtc = now };
        state.ResultOutbox[id] = result;
        Put(state.Work[id], "accepted", caller.Id, resultRef);
        Note(id, "result-consumed", caller.Id, generation, resultRef);
        Schedule();
        return result;
    }
}
