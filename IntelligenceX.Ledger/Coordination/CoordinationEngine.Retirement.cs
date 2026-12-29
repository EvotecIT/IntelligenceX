using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private bool DescendantsResolved(CoordinationSessionBinding binding) =>
        state.Work.Values.Where(w => w.Request.ReturnTo?.ParentRequestId == binding.RequestId &&
            w.Request.ReturnTo.ParentGeneration == binding.Generation).All(w => AcceptedUnadmittedCancellation(w) ||
                Terminal.Contains(w.State) &&
                state.ResultOutbox.TryGetValue(w.Request.Id, out var result) && result.ConsumedAtUtc is not null &&
                (!state.Bindings.TryGetValue(w.Request.Id, out var childBinding) ||
                 (state.Retirements.TryGetValue(w.Request.Id, out var child) && child.CompletedAtUtc is not null ||
                  ReusableAssignmentComplete(childBinding) && DescendantsResolved(childBinding))));

    /// <summary>Records that the requester no longer needs anything in a finished helper's workspace. Its host then deletes
    /// the content instead of holding retirement for review. Repeating the request changes nothing.</summary>
    public CoordinationRetirement RequestWorkspaceRemoval(string id, CoordinationPrincipal caller, long? reviewedRevision = null) {
        Require(state.Work.TryGetValue(id, out var work) && (caller.Role == "operator" ||
            caller.Role == "client" && work.Requester == caller.Id), "removal-owner-conflict");
        Require(Terminal.Contains(work.State) && state.Retirements.TryGetValue(id, out _), "removal-helper-not-finished");
        var job = state.Retirements[id];
        RequireTemporaryWorker(job.Binding);
        if (job.CompletedAtUtc is not null) return job;
        if (reviewedRevision is not null) {
            Require(reviewedRevision == job.Revision && job.WaitingOn is "workspace-changed-after-approval" or
                "workspace-approval-unconfirmed", "removal-review-conflict");
            var refreshed = new Dictionary<string, string>(job.Evidence);
            if (refreshed.Remove("deleting", out var previous)) refreshed["previous-disposal"] = previous;
            job = job with { WaitingOn = null, Evidence = refreshed };
        } else if (job.Evidence.ContainsKey(CoordinationRetirement.RemovalRequested)) return job;
        job = job with {
            ApprovedAtUtc = now, LastAttemptUtc = null, NextRetryUtc = null, ConsecutiveHolds = 0,
            Evidence = new(job.Evidence) { [CoordinationRetirement.RemovalRequested] = caller.Id }, Revision = job.Revision + 1
        };
        state.Retirements[id] = job;
        Note(id, "retirement-" + CoordinationRetirement.RemovalRequested, caller.Id, job.Binding.Generation, caller.Id);
        return job;
    }

    /// <summary>Records independently verified preservation, archive, descendant, process and workspace receipts
    /// for one terminal helper. Waiting requires a named external condition; only a qualified resume receipt clears it.
    /// Final verification rechecks descendants and source safety. This helper's own result consumption is independent.
    /// Child results must be consumed before their return destination retires.</summary>
    public CoordinationRetirement Retire(CoordinationRetirementReceipt receipt, CoordinationPrincipal caller) {
        var binding = receipt.Binding;
        Require(state.Retirements.TryGetValue(binding.RequestId, out var job) &&
            Same(job.Binding, binding) && caller.Role == "host" && caller.MachineId == binding.MachineId &&
            state.Work.TryGetValue(binding.RequestId, out var work) && work.Generation == binding.Generation &&
            work.GrantId == binding.GrantId && Terminal.Contains(work.State) && work.ResultRef == job.ResultRef &&
            Id(receipt.EvidenceRef), "retirement-owner-conflict");
        RequireTemporaryWorker(binding);
        Require(receipt.Stage is "archived" or "source-preserved" or "descendants-resolved" or "processes-released" or
            "workspace-released" or "verified" or "waiting" or "resume" or "deleting", "invalid-retirement-stage");
        if (receipt.Stage is "source-preserved" or "verified")
            Require(!receipt.Dirty && !receipt.Unpublished, "retirement-source-unsafe");
        if (job.Evidence.TryGetValue(receipt.Stage, out var evidence) && evidence == receipt.EvidenceRef &&
            receipt.Stage is not ("waiting" or "resume" or "deleting")) return job;
        Require(receipt.ExpectedRevision is null || receipt.ExpectedRevision == job.Revision,
            "retirement-revision-conflict");
        Require(job.CompletedAtUtc is null, "retirement-already-complete");
        var steps = new Dictionary<string, string>(job.Evidence);
        if (receipt.Stage == "waiting") {
            Require(Id(receipt.WaitingOn), "retirement-wait-condition-required");
            var count = receipt.WaitingOn == job.WaitingOn ? Math.Min(job.ConsecutiveHolds, 1000000) + 1 : 1;
            var delay = TimeSpan.FromSeconds(count switch { 1 => 30, 2 => 120, 3 => 600, 4 => 1800, _ => 3600 });
            job = job with { WaitingOn = receipt.WaitingOn, ConsecutiveHolds = count,
                NextRetryUtc = receipt.WaitingOn is "workspace-changed-after-approval" or "workspace-approval-unconfirmed" ? null : now + delay };
        } else if (receipt.Stage == "resume") {
            Require(job.WaitingOn is not null && receipt.WaitingOn == job.WaitingOn, "retirement-resume-condition-conflict");
            job = job with { WaitingOn = null };
        } else {
            if (receipt.Stage == "deleting") {
                Require(job.ApprovedAtUtc is not null && steps.ContainsKey(CoordinationRetirement.RemovalRequested) &&
                    steps.ContainsKey("archived") && steps.ContainsKey("descendants-resolved") &&
                    steps.ContainsKey("processes-released"), "retirement-release-incomplete");
                Require(DescendantsResolved(binding), "retirement-descendants-unresolved");
                Require(receipt.ExpectedRevision == job.Revision &&
                    (!steps.TryGetValue("deleting", out var manifest) || manifest == receipt.EvidenceRef), "retirement-revision-conflict");
                job = job with { NextRetryUtc = null };
            }
            Require(job.WaitingOn is null || receipt.Stage is "deleting" or "archived" or "source-preserved" or "descendants-resolved" or
                "processes-released", "retirement-waiting");
            if (receipt.Stage is "descendants-resolved" or "workspace-released" or "verified")
                Require(DescendantsResolved(binding), "retirement-descendants-unresolved");
            if (receipt.Stage is "workspace-released" or "verified")
                Require(steps.ContainsKey("source-preserved") && steps.ContainsKey("descendants-resolved") &&
                    steps.ContainsKey("processes-released"), "retirement-release-incomplete");
            if (receipt.Stage == "verified") {
                Require(steps.ContainsKey("archived") && steps.ContainsKey("workspace-released"), "retirement-verification-incomplete");
                job = job with { CompletedAtUtc = now };
            }
        }
        steps[receipt.Stage] = receipt.EvidenceRef;
        job = job with { Evidence = steps, Revision = job.Revision + 1, LastAttemptUtc = now };
        if (job.WaitingOn is null) job = job with { NextRetryUtc = null, ConsecutiveHolds = 0 };
        state.Retirements[binding.RequestId] = job;
        Note(binding.RequestId, "retirement-" + receipt.Stage, caller.Id, binding.Generation, receipt.EvidenceRef);
        Schedule();
        return job;
    }
}
