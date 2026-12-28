using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private bool Fresh(string machine) => state.Hosts.TryGetValue(machine, out var host) &&
        HostFresh(host, state.Policy.GrantSeconds, now);

    private static bool HostFresh(CoordinationHost host, int grantSeconds, DateTimeOffset now) =>
        now - host.ObservedAtUtc <= TimeSpan.FromSeconds(grantSeconds);

    internal static MachineAgentStatus AgentStatus(CoordinationHost? host, int? grantSeconds, DateTimeOffset now) {
        if (grantSeconds is null) return new("not-enrolled");
        if (host is null) return new("not-reported");
        var fresh = HostFresh(host, grantSeconds.Value, now);
        var providers = fresh ? host.CreatableProviders : null;
        return new(fresh ? "healthy" : "agent-silent", host.ObservedAtUtc, providers?.Take(4).ToArray()) {
            CreatableProviderCount = providers?.Length,
            DriveNotResponding = fresh && host.DriveNotResponding,
            Scratch = fresh && host.Scratch is { } sample && sample.ObservedAtUtc <= now.AddSeconds(10) &&
                now - sample.ObservedAtUtc < TimeSpan.FromMinutes(15) ? sample : null
        };
    }

    private ResourceDemand Used(string machine) {
        var occupied = state.Work.Values.Where(w => w.Machine == machine && Occupied.Contains(w.State)).Select(w => w.Request.Resources)
            .Concat(state.Retirements.Values.Where(j => j.Binding.MachineId == machine &&
                !j.Evidence.ContainsKey("processes-released")).Select(j =>
                    state.Work[j.Binding.RequestId].Request.Resources with { AgentSlots = 0 })).ToArray();
        return new(occupied.Sum(d => d.AgentSlots), occupied.Sum(d => d.BuildSlots), occupied.Sum(d => d.CpuUnits),
            occupied.Sum(d => d.MemoryMiB), occupied.Any(d => d.Exclusive), occupied.SelectMany(d => d.Processors ?? []).ToArray());
    }
    private static bool Fits(ResourceDemand demand, MachineCapacity m, ResourceDemand used) =>
        !used.Exclusive && (!demand.Exclusive || used.AgentSlots + used.BuildSlots + used.CpuUnits + used.MemoryMiB == 0) &&
        (long)demand.AgentSlots + used.AgentSlots <= m.AgentSlots && (long)demand.BuildSlots + used.BuildSlots <= m.BuildSlots &&
        (long)demand.CpuUnits + used.CpuUnits <= m.CpuUnits && demand.MemoryMiB <= m.MemoryMiB - used.MemoryMiB &&
        (demand.Processors is null || demand.Processors.All(p => m.BenchmarkProcessors?.Contains(p) == true && used.Processors?.Contains(p) != true));

    // A build or benchmark can saturate a host before its first helper starts.
    private static bool Heavy(ResourceDemand demand) => demand.Exclusive || demand.BuildSlots > 0 ||
        demand.CpuUnits > 1 || demand.Processors is { Length: > 0 };

    private bool LoadHeld(CoordinationRequest request, string machine) {
        if (!state.Hosts.TryGetValue(machine, out var host) || host.LoadHold is null) return false;
        if (request.Kind is "build" or "test" or "benchmark" || Heavy(request.Resources) ||
            request.Resources.MemoryMiB > 0 && host.LoadHold is "memory-pressure" or "load-unknown") return true;
        return host.LoadHold != "load-unknown" && request.Resources.AgentSlots > 0 && Used(machine).AgentSlots > 0;
    }

    private double Utilization(MachineCapacity machine) {
        var used = Used(machine.Id);
        return Math.Max(Math.Max((double)used.AgentSlots / Math.Max(1, machine.AgentSlots),
            (double)used.BuildSlots / Math.Max(1, machine.BuildSlots)),
            Math.Max((double)used.CpuUnits / machine.CpuUnits, (double)used.MemoryMiB / machine.MemoryMiB));
    }

    /// <summary>Admitted work that no host has bound, submitted or run, and that its host, in an observation made after
    /// the grant lapsed, reports holding nothing for. The host records a grant before it creates anything for it, so
    /// returning that work to the queue leaves no thread or workspace behind. Anything the host may have started, a
    /// host that stopped answering, and hosts that predate the report keep the never-created reconciliation.</summary>
    private bool NeverStarted(CoordinationWork work) => work.State == "admitted" && work.ExecutionId is null &&
        state.Hosts.TryGetValue(work.Machine!, out var host) && host.ActiveGrants is not null && Fresh(work.Machine!) &&
        host.ObservedAtUtc > work.RenewByUtc && host.BootId == work.BootId &&
        !host.ActiveGrants.Any(g => g.RequestId == work.Request.Id && g.Generation == work.Generation) &&
        !(state.Bindings.TryGetValue(work.Request.Id, out var binding) && binding.Generation == work.Generation);

    private static bool AwaitingCreatedWorker(CoordinationWork work) => Occupied.Contains(work.State) &&
        work.Request.Kind is "help" or "review" && work.Assignee is null && work.Provider is not null;

    private static bool CanCreateWorker(CoordinationRequest request) =>
        !request.ReuseSession && request.Kind is "help" or "review" && request.WorkerId is null;

    private static string? CreationProvider(CoordinationRequest request, MachineCapacity machine, CoordinationHost host) =>
        CanCreateWorker(request)
            ? (machine.AllowedCreateProviders ?? []).Where(p => host.CreatableProviders?.Contains(p, StringComparer.Ordinal) == true &&
                (request.RequiredProvider is null || request.RequiredProvider == p)).OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault()
            : null;

    private string? QueuedDispatchHold(CoordinationWork work) {
        if (!RequesterReady(work)) return "requester-held";
        var goal = state.Goals[work.Request.GoalId];
        if (goal.Paused || goal.Stopped || goal.Accepted || !Authorized(work, goal)) return "goal-held-or-changed";
        return work.Request.Dependencies.Any(id => state.Work.TryGetValue(id, out var dependency)
            ? !DependencyAccepted(dependency) : work.Stages?.ContainsKey(ArchivedDependencyStage(id)) != true)
            ? "dependency-not-accepted" : null;
    }

    private static bool DependencyAccepted(CoordinationWork work) =>
        work.State == "succeeded" && work.Stages?.ContainsKey("accepted") == true && !work.Stages.ContainsKey(Unverified);

    private static string ArchivedDependencyStage(string id) => "archive-dependency-accepted:" + id;

    /// <summary>Reads bounded queued reviews that this host may prepare within its project and machine scope.
    /// Source preparation grants no native assignment. The normal scheduler and binding checks retain admission.</summary>
    public CoordinationWorkPage ReviewCandidates(CoordinationPrincipal caller, long afterOrder = 0) {
        Require(caller.Role == "host", "review-candidates-role-denied");
        var machine = state.Policy.Machines.FirstOrDefault(m => m.Id == caller.MachineId && m.Enabled);
        if (!state.Policy.Enabled || machine is null) return new([], null);
        var page = state.Work.Values.Where(work => work.Order > Math.Max(0, afterOrder) && work.State == "queued" &&
            work.Request.Kind == "review" && work.Request.ReadOnly && work.Request.ReuseSession &&
            caller.AllowsProject(work.Request.Checkpoint.Project) &&
            (work.Request.MachineId is null || work.Request.MachineId == machine.Id) &&
            (work.Request.WorkerId is null || state.Workers.TryGetValue(work.Request.WorkerId, out var worker) &&
                worker.MachineId == machine.Id) && machine.Capabilities.Contains(work.Request.Capability) &&
            Fits(work.Request.Resources, machine, new()) && QueuedDispatchHold(work) is null)
            .OrderBy(work => work.Order);
        return CoordinationWorkPages.Create(page);
    }

    public void Schedule() {
        ArchiveFinished();
        ApplyAskWaits();
        ApplyWakes();
        foreach (var work in state.Work.Values.Where(w => Occupied.Contains(w.State) && w.State != "reconcile").ToArray()) {
            var goal = state.Goals[work.Request.GoalId];
            var bootChanged = state.Hosts.TryGetValue(work.Machine!, out var host) && work.BootId is not null && work.BootId != host.BootId;
            var sourceChanged = state.Bindings.TryGetValue(work.Request.Id, out var currentBinding) &&
                (!state.Workers.TryGetValue(currentBinding.WorkerId, out var currentWorker) || currentWorker.Candidate is null ||
                 !SameCandidate(currentBinding.Candidate, currentWorker.Candidate));
            var requesterHeld = !RequesterReady(work);
            if (now > work.RenewByUtc && !bootChanged && !sourceChanged && !requesterHeld && !goal.Stopped && !goal.Paused &&
                Authorized(work, goal) && work.State == "admitted" && work.ExecutionId is null) {
                // A peer can schedule between expiry and the owning host's next sample. Keep the
                // original expired grant occupied (and impossible to bind) for at most one grant period.
                if (host is { ActiveGrants: not null } && host.ObservedAtUtc <= work.RenewByUtc &&
                    now - work.RenewByUtc <= TimeSpan.FromSeconds(state.Policy.GrantSeconds) &&
                    !host.ActiveGrants.Any(g => g.RequestId == work.Request.Id && g.Generation == work.Generation) &&
                    !state.Bindings.ContainsKey(work.Request.Id)) continue;
                if (NeverStarted(work)) {
                    // Admitted work whose host never took it up goes back to the queue instead of failing; it is admitted
                    // again, with a new grant, when a host can start it.
                    Put(work with { State = "queued", Machine = null, Assignee = null, Provider = null, GrantId = null, RenewByUtc = null,
                        BootId = null, Reason = "grant-lapsed-before-start" }, "requeued", "service");
                    continue;
                }
            }
            if (now > work.RenewByUtc || bootChanged || sourceChanged || requesterHeld || goal.Stopped || goal.Paused || !Authorized(work, goal))
                Put(work with { State = "reconcile", Reason = bootChanged ? "boot-changed" : sourceChanged ? "worker-source-changed" : requesterHeld ? "requester-held" : goal.Stopped || goal.Paused ? "goal-held" :
                    !Authorized(work, goal) ? "control-changed" : "grant-overdue" }, "reconciliation-required", "service");
        }
        if (!state.Policy.Enabled) {
            foreach (var queued in state.Work.Values.Where(w => w.State == "queued").ToArray())
                state.Work[queued.Request.Id] = queued with { Reason = "coordination-disabled", Blocker = null };
            RemindQueuedAsks();
            return;
        }
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var queued in state.Work.Values.Where(w => w.State == "queued").OrderBy(w => w.Order).ToArray()) {
            if (QueuedDispatchHold(queued) is { } hold) {
                state.Work[queued.Request.Id] = queued with { Reason = hold, Blocker = null }; continue;
            }
            var work = ApplyFallback(queued);
            var r = work.Request;
            var native = r.Kind is "help" or "review";
            var needsWorker = native || r.WorkerId is not null || r.RequiredProvider is not null;
            var workers = state.Workers.Values.Where(w => Available(w) &&
                (r.WorkerId is null || w.Id == r.WorkerId) && (r.RequiredProvider is null || w.Provider == r.RequiredProvider) &&
                (!native || CanUseSession(r, w) && w.SessionId is not null && w.WorkspaceId is not null && w.Candidate is not null &&
                    SameCandidate(w.Candidate, r.Checkpoint)) && w.Id != r.ReturnTo?.WorkerId &&
                // An ask always gets a helper the target machine's agent service creates for it, unless it asks to reuse one.
                (!IsAsk(work) || ExplicitlyReusesSession(r, w)) &&
                !state.Work.Values.Any(other => Occupied.Contains(other.State) && other.Assignee == w.Id) &&
                !state.Work.Values.Any(other => AwaitingCreatedWorker(other) && other.Machine == w.MachineId &&
                    other.Provider == w.Provider && w.Candidate is not null && SameCandidate(other.Request.Checkpoint, w.Candidate)) &&
                !state.Bindings.Values.Any(b => b.WorkerId == w.Id && !ReusableAssignmentComplete(b)))
                .OrderBy(w => w.Id, StringComparer.Ordinal).ToArray();
            // An ask's helper works in its own empty workspace, so it never occupies the asker's branch.
            if (!r.ReadOnly && !IsAsk(work) && state.Work.Values.Any(other => !other.Request.ReadOnly && !IsAsk(other) &&
                (Occupied.Contains(other.State) || state.Retirements.TryGetValue(other.Request.Id, out var job) &&
                    !job.Evidence.ContainsKey("workspace-released")) &&
                MayShareRepository(other, work) &&
                other.Request.Checkpoint.Branch == r.Checkpoint.Branch)) {
                state.Work[r.Id] = work with { Reason = "branch-occupied", Blocker = null }; continue;
            }
            var candidates = state.Policy.Machines.Where(m => m.Enabled && (r.MachineId is null || m.Id == r.MachineId) &&
                m.Capabilities.Contains(r.Capability) && Fits(r.Resources, m, new()) && ModelPlaceable(r, m.Id) &&
                Fresh(m.Id) && state.Hosts[m.Id].Capabilities.Contains(r.Capability) &&
                (WatchedReviewSource.BaseCommit(r) is null || state.Hosts[m.Id].Capabilities.Contains(WatchedReviewSource.Capability)) &&
                (r.Resources.Processors is null || r.Resources.Processors.All(p => state.Hosts[m.Id].Processors?.Contains(p) == true)) &&
                (!needsWorker || workers.Any(w => w.MachineId == m.Id) || CreationProvider(r, m, state.Hosts[m.Id]) is not null))
                .OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
            var ready = candidates.Where(m => !blocked.Contains(m.Id) && Fits(r.Resources, m, Used(m.Id)) && !LoadHeld(r, m.Id))
                .OrderBy(m => state.Hosts[m.Id].LoadHold is not null)
                .ThenBy(Utilization).ToArray();
            var machine = ready.FirstOrDefault(m => !needsWorker || workers.Any(w => w.MachineId == m.Id)) ?? ready.FirstOrDefault();
            if (machine is null) {
                var reason = candidates.Length == 0
                    ? needsWorker && workers.Length == 0 ? "worker-unavailable" : "machine-unavailable"
                    : candidates.All(m => LoadHeld(r, m.Id)) ? "machine-busy" : "capacity";
                var diagnostic = Diagnose(r, reason);
                if (diagnostic.NeedsAction && IsAsk(work)) {
                    var same = work.Blocker is { Episode: > 0 } previous && previous.Code == diagnostic.Code &&
                        previous.Machine == diagnostic.Machine && previous.Provider == diagnostic.Provider && previous.Recovery == diagnostic.Recovery;
                    diagnostic = diagnostic with { Episode = same ? work.Blocker!.Episode : state.Sequence + 1 };
                }
                var waiting = work with { Reason = reason, Blocker = diagnostic };
                state.Work[r.Id] = waiting;
                NotifyBlocked(waiting);
                // Reserve the queue position for capacity conflicts. A policy hold that cannot clear
                // by freeing capacity should still let a light request progress on that host.
                foreach (var candidate in candidates)
                    if (!LoadHeld(r, candidate.Id)) blocked.Add(candidate.Id);
                continue;
            }
            var assignee = needsWorker ? workers.FirstOrDefault(w => w.MachineId == machine.Id) : null;
            var provider = assignee?.Provider ?? CreationProvider(r, machine, state.Hosts[machine.Id]);
            Put(work with { State = "admitted", Blocker = null, Machine = machine.Id, Generation = work.Generation + 1,
                GrantId = Guid.NewGuid().ToString("N"), RenewByUtc = now.AddSeconds(state.Policy.GrantSeconds),
                BootId = state.Hosts[machine.Id].BootId,
                Assignee = assignee?.Id, Provider = provider,
                Reason = needsWorker && assignee is null ? "worker-creation-required" : null }, "admitted", "service");
        }
        RemindQueuedAsks();
    }

    /// <summary>Records one independently observed execution stage. A verified terminal result can establish
    /// execution identity while earlier submission and start receipts remain unknown.</summary>
    public CoordinationWork Receipt(string id, string stage, ExecutionReceipt receipt, CoordinationPrincipal caller) {
        Require(state.Work.TryGetValue(id, out var work), "request-not-found");
        Require(caller.Role == "host" && work!.Machine == caller.MachineId && receipt.GrantId == work.GrantId &&
            receipt.Generation == work.Generation && Id(receipt.ExecutionId) && Id(receipt.BootId) &&
            receipt.BootId == work.BootId && (receipt.ResultRef is null || Id(receipt.ResultRef)), "stale-or-foreign-grant");
        Require(receipt.FailureCode is null || stage == "terminal" && receipt.Succeeded == false &&
            (receipt.FailureCode == ExecutionReceipt.CodexRefreshFailed && work.Provider == "codex" ||
                receipt.FailureCode == ExecutionReceipt.GitHubAuthBlocked &&
                    (work.Request.Kind == "help" || work.Request.Helper?.Output == "visual-review")),
            "invalid-execution-failure-code");
        Require(work.ExecutionId is null || work.ExecutionId == receipt.ExecutionId, "execution-identity-conflict");
        Require(state.Hosts.TryGetValue(work.Machine!, out var host) && host.BootId == receipt.BootId, "host-boot-conflict");
        Require(work.Request.Kind is not ("help" or "review") || state.Bindings.TryGetValue(id, out var binding) &&
            binding.Generation == work.Generation && binding.GrantId == work.GrantId &&
            state.Workers.TryGetValue(binding.WorkerId, out var nativeWorker) && CanUseSession(work.Request, nativeWorker) && nativeWorker.Candidate is not null &&
            SameCandidate(binding.Candidate, nativeWorker.Candidate), "native-binding-required");
        if (state.Bindings.TryGetValue(id, out var boundSession)) RequireExecutionWorker(work, boundSession);
        if (Terminal.Contains(work.State)) {
            Require(stage == "terminal" && work.ResultRef == receipt.ResultRef &&
                work.State == (receipt.Succeeded == true ? "succeeded" : "failed") &&
                (receipt.FailureCode is null || work.Reason is null || work.Reason == receipt.FailureCode),
                "terminal-receipt-conflict");
            return work;
        }
        if (stage == "terminal") {
            Require(receipt.Succeeded is not null && receipt.ResultRef is not null &&
                receipt.ExclusionVerified, "terminal-exclusion-required");
            Put(work with { State = receipt.Succeeded.Value ? "succeeded" : "failed", ResultRef = receipt.ResultRef,
                ExecutionId = receipt.ExecutionId, RenewByUtc = null, Reason = receipt.FailureCode },
                "terminal", caller.Id, receipt.ResultRef);
            PreserveTerminalLifecycle(state.Work[id], caller.Id);
        } else {
            Require(stage is "submitted" or "started" or "renew", "invalid-execution-stage");
            var goal = state.Goals[work.Request.GoalId];
            Require(!goal.Stopped && !goal.Paused && Authorized(work, goal) && RequesterReady(work) && work.State != "reconcile" &&
                now <= work.RenewByUtc && Fresh(work.Machine!), "grant-needs-reconciliation");
            Require(stage switch {
                "submitted" => work.State is "admitted" or "submitted",
                "started" => work.State is "submitted" or "started",
                _ => work.State is "admitted" or "submitted" or "started" or "question"
            }, "delivery-stage-order");
            Put(work with { State = stage == "renew" ? work.State : stage, ExecutionId = receipt.ExecutionId,
                RenewByUtc = now.AddSeconds(state.Policy.GrantSeconds) }, stage, caller.Id);
        }
        Schedule();
        return state.Work[id];
    }

    public CoordinationWork Accept(string id, string resultRef, CoordinationPrincipal caller) {
        Require(state.Work.TryGetValue(id, out var work) && work.Requester == caller.Id && caller.Role == "client", "accept-owner-conflict");
        Require(Terminal.Contains(work!.State) && work.ResultRef == resultRef, "accept-result-conflict");
        Require(work.Request.ReturnTo is null, "use-result-consumption");
        if (work.Stages?.ContainsKey("accepted") != true) Put(work, "accepted", caller.Id, resultRef);
        Schedule();
        return state.Work[id];
    }
}
