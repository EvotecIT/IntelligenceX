using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    /// <summary>Proves shared membership in one current authorization. No scheduling, grants or dispatch.</summary>
    internal bool SharedDiscussionTask(string taskId, string project, DiscussionParty a, DiscussionParty b) {
        if (!state.Policy.Enabled || !Id(taskId) || !ProjectId(project) || !ValidParty(a) || !ValidParty(b) || a == b ||
            !state.Goals.TryGetValue(taskId, out var goal) || goal.Id != taskId || goal.Paused || goal.Stopped ||
            goal.Accepted || !Id(goal.AuthorizationRef) || ControlRevision(goal) <= 0 ||
            !MessageMachineEnabled(a.Machine) || !MessageMachineEnabled(b.Machine)) return false;

        bool Current(CoordinationWork work) =>
            work.Request.GoalId == taskId && SameProject(work.Request.Checkpoint.Project, project) &&
            work.State is "submitted" or "started" or "question" && work.Generation > 0 && Id(work.GrantId) &&
            work.RenewByUtc >= now && Authorized(work, goal) && RequesterReady(work) &&
            work.Machine is { } machine && MessageMachineEnabled(machine) && Fresh(machine) &&
            Id(work.BootId) && state.Hosts[machine].BootId == work.BootId &&
            state.Bindings.TryGetValue(work.Request.Id, out var binding) &&
            state.Workers.TryGetValue(binding.WorkerId, out var worker) && CurrentDiscussionBinding(work, binding, worker);

        bool Active(CoordinationWork work) {
            // Validate every nested handoff against the original generation. A cycle cannot prove a root.
            for (var depth = 0; depth < state.Work.Count && Current(work); depth++) {
                if (work.Request.ReturnTo is not { } back)
                    return work.Request.Kind is not ("help" or "review") && work.Requester == goal.Owner;
                if (!SameCandidate(back.Candidate, work.Request.Checkpoint)) return false;
                if (back.ParentRequestId == null) return back.ParentGeneration == 0 && work.Requester == goal.Owner;
                if (!state.Work.TryGetValue(back.ParentRequestId, out var parent) || parent.Request.Id != back.ParentRequestId ||
                    parent.Generation != back.ParentGeneration || parent.Assignee != back.WorkerId ||
                    !MatchesRecipient(back, out _)) return false;
                work = parent;
            }
            return false;
        }

        bool Member(DiscussionParty party) {
            var identities = state.Workers.Values.Where(w => w.MachineId == party.Machine && w.Provider == party.Provider &&
                w.SessionId == party.SessionId).Take(2).ToArray();
            if (identities.Length > 1) return false;
            var worker = identities.SingleOrDefault();
            var bound = false;
            var requester = false;
            foreach (var (id, work) in state.Work) {
                if (id != work.Request.Id || !Active(work)) continue;
                if (state.Bindings.TryGetValue(id, out var binding) && binding.MachineId == party.Machine &&
                    binding.Provider == party.Provider && binding.SessionId == party.SessionId) {
                    if (bound || worker == null || worker.Id != binding.WorkerId) return false;
                    bound = true;
                }
                // A nested requester must qualify by its own current parent binding above. A child's
                // historical return address alone cannot revive its parent's assignment.
                if (work.Request.ReturnTo is not { ParentRequestId: null, ParentGeneration: 0 } back ||
                    back.MachineId != party.Machine || back.Provider != party.Provider || back.SessionId != party.SessionId) continue;
                // Ask return addresses are caller-supplied. Only the authenticated signer of the opening
                // proposal (a) can opt in through that route. A peer needs its own active binding.
                if (IsAsk(work) && party != a) continue;
                // An unenrolled Ask captures a synthetic return ID. Later enrollment can assign
                // a different ID to that same signed native identity on the current boot.
                if (IsAsk(work) && back.WorkerId == party.Provider + "-" + party.SessionId &&
                    !state.Workers.ContainsKey(back.WorkerId)) {
                    if (worker != null && !HasCurrentHostBoot(worker)) return false;
                } else if (worker == null || worker.Id != back.WorkerId || !HasCurrentHostBoot(worker) ||
                    !MatchesRecipient(back, out _, IsAsk(work) || RootRequesterRecipient(work.Requester, back))) return false;
                requester = true;
            }
            return bound || requester;
        }

        return Member(a) && Member(b);
    }

    private bool CurrentDiscussionBinding(CoordinationWork work, CoordinationSessionBinding binding, CoordinationWorker worker) =>
        binding.RequestId == work.Request.Id && binding.Generation == work.Generation && binding.GrantId == work.GrantId &&
        work.Machine == binding.MachineId && work.Assignee == binding.WorkerId && work.Provider == binding.Provider &&
        worker.Id == binding.WorkerId && worker.MachineId == binding.MachineId && worker.Provider == binding.Provider &&
        worker.SessionId == binding.SessionId && worker.WorkspaceId == binding.WorkspaceId && worker.BootId == work.BootId &&
        CanUseSession(work.Request, worker) && worker.Candidate != null && SameCandidate(worker.Candidate, binding.Candidate) &&
        SameCandidate(binding.Candidate, work.Request.Checkpoint);
}
