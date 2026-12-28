using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Deterministic admission and lifecycle rules shared by every command surface.</summary>
public sealed partial class CoordinationEngine(CoordinationState state, DateTimeOffset now,
    IReadOnlyCollection<CoordinationPrincipal>? configuredPrincipals = null) {
    internal IReadOnlyDictionary<string, CoordinationWork> ArchivedDependencies { get; init; } =
        new Dictionary<string, CoordinationWork>(StringComparer.Ordinal);
    internal string? LocalAskMachine { get; init; }
    internal string? ArchivedImportMachine { get; init; }
    internal IReadOnlyDictionary<string, string>? RepositoryAliases { get; init; }
    internal IReadOnlyDictionary<string, string>? ExplicitRepositoryProjects { get; init; }
    internal bool RepositoryCatalogAvailable { get; init; } = true;

    internal void PreserveBranchRepositoryIdentities() {
        foreach (var id in state.BranchRepositoryIdentities.Keys.Where(id => !state.Work.ContainsKey(id)).ToArray())
            state.BranchRepositoryIdentities.Remove(id);
        foreach (var work in state.Work.Values.Where(work => !work.Request.ReadOnly && !IsAsk(work)))
            RememberBranchRepository(work.Request.Id, work.Request.Checkpoint.Project);
    }

    private void RememberBranchRepository(string id, string project) {
        if (state.BranchRepositoryIdentities.ContainsKey(id)) return;
        if (QualifiedBranchRepository(CoordinationProjects.ProjectKey(project)) is { } repository)
            state.BranchRepositoryIdentities[id] = repository;
    }

    private string? QualifiedBranchRepository(string key) => CoordinationProjects.RepositoryOwner(key) is not null ? key
        : RepositoryAliases?.FirstOrDefault(pair => pair.Value == key).Key;

    private string BranchRepository(CoordinationWork work) {
        var key = CoordinationProjects.ProjectKey(work.Request.Checkpoint.Project);
        return state.BranchRepositoryIdentities.GetValueOrDefault(work.Request.Id) ?? QualifiedBranchRepository(key) ?? key;
    }

    private bool MayShareRepository(CoordinationWork first, CoordinationWork second) {
        var left = BranchRepository(first);
        var right = BranchRepository(second);
        if (left == right) return true;
        var leftQualified = CoordinationProjects.RepositoryOwner(left) is not null;
        var rightQualified = CoordinationProjects.RepositoryOwner(right) is not null;
        if (leftQualified == rightQualified) return false;
        // A legacy bare reservation may cover several explicitly mapped repositories. Distinct qualified repositories
        // remain distinct. Without the directory, hold an unresolved mixed pair behind the existing reservation.
        var repository = leftQualified ? left : right;
        var legacy = leftQualified ? right : left;
        return !RepositoryCatalogAvailable || ExplicitRepositoryProjects?.GetValueOrDefault(repository) == legacy;
    }
    public List<CoordinationChange> Changes { get; } = [];
    private static readonly HashSet<string> Occupied = ["admitted", "submitted", "started", "question", "reconcile"];
    private static readonly HashSet<string> Terminal = ["succeeded", "failed", "cancelled"];
    private static bool Same<T>(T left, T right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private void Note(string id, string stage, string principal, long generation, string? evidence = null,
        PolicyValueChange[]? policyChanges = null) =>
        Changes.Add(new(++state.Sequence, id, stage, now, principal, generation, evidence) { PolicyChanges = policyChanges });
    private void Put(CoordinationWork work, string stage, string principal, string? evidence = null) {
        var stages = new Dictionary<string, DateTimeOffset>(work.Stages ?? []);
        stages.TryAdd(stage, now);
        state.Work[work.Request.Id] = work with { Stages = stages };
        Note(work.Request.Id, stage, principal, work.Generation, evidence);
    }

    public CoordinationGoal SetGoal(CoordinationGoal goal, CoordinationPrincipal caller, long expectedRevision) {
        Require(caller.Role is "client" or "operator", "goal-role-denied");
        RequireRequesterScope(caller, goal.Id, goal.AuthorizationRef, requireDispatch:
            !state.Goals.ContainsKey(goal.Id) || !goal.Accepted && !goal.Paused && !goal.Stopped);
        Require(Id(goal.Id) && Id(goal.AuthorizationRef) && goal.AcceptanceCriteria is { Length: > 0 and <= 64 } &&
            goal.AcceptanceCriteria.All(Id) && (goal.ResultRef is null || Id(goal.ResultRef)), "invalid-goal");
        state.Goals.TryGetValue(goal.Id, out var prior);
        Require((prior?.Revision ?? 0) == expectedRevision, "goal-revision-conflict");
        Require(prior is null || prior.Owner == caller.Id || caller.Role == "operator", "goal-owner-conflict");
        Require(prior is null || caller.Role == "operator" || (!prior.Stopped || goal.Stopped) && (!prior.Paused || goal.Paused),
            "retained-goal-control");
        Require(!goal.Accepted || goal.ResultRef is not null && state.Work.Values.Where(w => w.Request.GoalId == goal.Id)
            .All(w => Terminal.Contains(w.State) && w.Stages?.ContainsKey("accepted") == true),
            "goal-acceptance-incomplete");
        var controlsChanged = prior is not null && (goal.Paused != prior.Paused || goal.Stopped != prior.Stopped ||
            goal.AuthorizationRef != prior.AuthorizationRef || goal.Accepted != prior.Accepted ||
            !goal.AcceptanceCriteria.SequenceEqual(prior.AcceptanceCriteria, StringComparer.Ordinal));
        var next = goal with { Owner = prior?.Owner ?? caller.Id, Revision = expectedRevision + 1,
            ControlRevision = prior is null ? 1 : ControlRevision(prior) + (controlsChanged ? 1 : 0) };
        state.Goals[goal.Id] = next;
        Note(goal.Id, goal.Stopped ? "goal-stopped" : goal.Paused ? "goal-paused" : "goal-updated", caller.Id, next.Revision);
        Schedule();
        return next;
    }

    public CoordinationWork Submit(CoordinationRequest request, CoordinationPrincipal caller, CoordinationArchiveEntry? archived = null) {
        Require(caller.Role == "client", "submit-role-denied");
        Request(request, caller);

        // Forking another session's conversation is resolved by the service from an earlier ask, never supplied.
        Require(request.Helper?.ForkSessionId is null, "invalid-helper-options");
        // An archived request keeps its id: an identical retry gets the archived work back, anything else is rejected.
        if (state.Work.TryGetValue(request.Id, out var existing) || archived?.RequestId == request.Id && (existing = archived.Work) is not null) {
            Require(existing.Requester == caller.Id &&
                Same(ResolveRequestProjects(existing.Request, caller.ProjectKey), ResolveRequestProjects(request, caller.ProjectKey)),
                "request-id-conflict");
            return existing;
        }
        var requestedProject = request.Checkpoint.Project;
        request = ResolveRequestProjects(request, caller.ProjectKeyForSubmission);
        // A helper's model and effort are checked like an ask's, against the machines that could run the request. A model
        // name means something only to one provider, so it needs one.
        if (request.Helper is { } options && (options.Model ?? options.Effort) is not null) {
            Require(options.Model is null || request.RequiredProvider is not null, "invalid-helper-options");
            if (request.RequiredProvider is { } helperProvider) {
                var (model, effort) = HelperChoice(helperProvider, options);
                CheckModel(helperProvider, state.Policy.Machines.Where(m => m.Enabled && (request.MachineId is null || m.Id == request.MachineId) &&
                    m.Capabilities.Contains(request.Capability) && Fits(request.Resources, m, new())).Select(m => m.Id),
                    model, effort, fromAsk: options.Model is not null);
            }
        }
        RequireRequesterScope(caller, request.GoalId, request.AuthorizationRef, request.Checkpoint);
        Require(state.Goals.TryGetValue(request.GoalId, out var goal) &&
            ControlRevision(goal) == request.ControlRevision && !goal.Stopped && !goal.Paused && !goal.Accepted &&
            goal.AuthorizationRef == request.AuthorizationRef, "goal-control-conflict");
        ValidateReturnBinding(request, caller);
        Require(goal.Owner == caller.Id || request.ReturnTo?.ParentRequestId is not null, "goal-owner-conflict");
        var resolved = request.Dependencies.Select(id => state.Work.GetValueOrDefault(id) ?? ArchivedDependencies.GetValueOrDefault(id)).ToArray();
        Require(resolved.All(work => work is not null), "dependency-not-found");
        Require(resolved.All(work => SameProject(work!.Request.Checkpoint.Project, request.Checkpoint.Project)), "dependency-project-conflict");
        var archivedIds = request.Dependencies.Where(id => !state.Work.ContainsKey(id)).ToArray();
        // An operator close is final. No future acknowledgment can satisfy a dependent, even before archival.
        Require(resolved.All(work => work!.Stages?.ContainsKey(Unverified) != true) &&
            archivedIds.All(id => DependencyAccepted(ArchivedDependencies[id])), "dependency-not-accepted");
        Require(state.Work.Values.Count(w => w.State == "queued") < state.Policy.MaximumQueued, "queue-full");
        if (request.Checkpoint.PredecessorRequest is { } predecessor) {
            Require(state.Work.TryGetValue(predecessor, out var previous) && Terminal.Contains(previous.State) &&
                previous.Requester == caller.Id && SameProject(previous.Request.Checkpoint.Project, request.Checkpoint.Project) &&
                previous.Request.Checkpoint.Branch == request.Checkpoint.Branch && previous.Request.Checkpoint.Commit == request.Checkpoint.Commit,
                "predecessor-not-reconciled");
        }
        Require(state.Policy.Machines.Any(m => (request.MachineId is null || request.MachineId == m.Id) &&
            m.Capabilities.Contains(request.Capability) && Fits(request.Resources, m, new())), "no-capable-machine");
        RequireLongTaskBriefCapacity(request.TaskBrief);
        var acceptedFromArchive = archivedIds.Length == 0 ? null : archivedIds.ToDictionary(ArchivedDependencyStage, _ => now);
        var work = new CoordinationWork(request, caller.Id, state.Sequence + 1, "queued", now, Stages: acceptedFromArchive);
        if (!request.ReadOnly) RememberBranchRepository(request.Id, requestedProject);
        Put(work, "requested", caller.Id);
        Schedule();
        return state.Work[request.Id];
    }

    private static CoordinationRequest ResolveRequestProjects(CoordinationRequest request, Func<string, string> projectKey) {
        WorkCheckpoint Resolve(WorkCheckpoint checkpoint) => checkpoint with { Project = projectKey(checkpoint.Project) };
        request = request with { Checkpoint = Resolve(request.Checkpoint) };
        if (request.ReturnTo is { Candidate: { } candidate } recipient)
            request = request with { ReturnTo = recipient with { Candidate = Resolve(candidate) } };
        return request;
    }

    public void ObserveHost(CoordinationHost host, CoordinationPrincipal caller) {
        Require(caller.Role == "host" && caller.MachineId == host.MachineId && Id(host.BootId) &&
            state.Policy.Machines.Any(m => m.Id == host.MachineId) && host.Capabilities is { Length: <= 64 } && host.Capabilities.All(Id) &&
            (host.ProviderBlocks is null || host.ProviderBlocks.Count <= 2 && host.ProviderBlocks.All(pair =>
                pair.Key is "codex" or "claude" && (pair.Value is "signed-out" or "expired" or "usage-limit" ||
                    pair.Key == "claude" && pair.Value == "app-chat-closed" || pair.Key == "codex" && pair.Value == "refresh-failed") &&
                host.CreatableProviders?.Contains(pair.Key) != true)) &&
            Providers(host.CreatableProviders) && host.ClaudeApp is null or "waiting" or "ready" or "closed" &&
            host.ObservedAtUtc <= now.AddSeconds(10) && now - host.ObservedAtUtc <= TimeSpan.FromSeconds(30) &&
            (host.Processors is null || host.Processors.Length <= 4096 && host.Processors.All(p => p >= 0)) &&
            (host.ActiveGrants is null || host.ActiveGrants.Length <= MaximumActiveGrants && host.ActiveGrants.All(g =>
                g is not null && Id(g.RequestId) && Id(g.GrantId) && g.Generation > 0)) &&
            (host.LoadHold is null || Id(host.LoadHold)), "invalid-host-observation");
        if (state.Hosts.TryGetValue(host.MachineId, out var previous)) {
            Require(host.ObservedAtUtc > previous.ObservedAtUtc, "host-observation-out-of-order");
            if (previous.BootId != host.BootId) {
                foreach (var worker in state.Workers.Values.Where(w => w.MachineId == host.MachineId).ToArray())
                    state.Workers[worker.Id] = worker with { Eligible = false, UnavailableReason = "host-restarted" };
            }
        }
        // The latest list is kept: it is the host's evidence of which grants it has taken up.
        // Drive health is a transient pulse. Older writers strictly validate the shared projection.
        state.Hosts[host.MachineId] = host with { DriveNotResponding = false };
        RenewActiveGrants(host);
        Schedule();
    }

    /// <summary>Most grants one host observation may list.</summary>
    internal const int MaximumActiveGrants = 256;

    /// <summary>Renews the grants a live host says it is still running. A helper is never stopped for taking long: its
    /// grant lapses only when its host stops reporting it (the helper or the host died), its host restarted, its source
    /// changed, or someone stopped it. Renewal is not journaled; the stage history keeps only real transitions.</summary>
    private void RenewActiveGrants(CoordinationHost host) {
        if (host.ActiveGrants is null) return;
        foreach (var grant in host.ActiveGrants.Where(g => g.Running)) {
            if (!state.Work.TryGetValue(grant.RequestId, out var work) || work.Machine != host.MachineId ||
                work.Generation != grant.Generation || work.GrantId != grant.GrantId || work.BootId != host.BootId ||
                !Occupied.Contains(work.State) || work.State == "reconcile") continue;
            var renewBy = now.AddSeconds(state.Policy.GrantSeconds);
            if (work.RenewByUtc is null || work.RenewByUtc < renewBy) state.Work[work.Request.Id] = work with { RenewByUtc = renewBy };
        }
    }

    /// <summary>Publishes host evidence. Guarded preparation atomically rejects source replacement while
    /// an occupied or unconsumed assignment still owns the worker's current candidate.</summary>
    public void ObserveWorker(CoordinationWorker worker, CoordinationPrincipal caller, bool requireUnassigned = false) {
        ValidateWorkerObservation(worker, caller);
        if (requireUnassigned && state.Workers.TryGetValue(worker.Id, out var prior) && !Same(prior.Candidate, worker.Candidate))
            Require(WorkerAssignment(worker.Id) is null, "worker-assignment-active");
        state.Workers[worker.Id] = worker;
        Schedule();
    }

    private void ValidateWorkerObservation(CoordinationWorker worker, CoordinationPrincipal caller, bool allowDuplicate = false) {
        Require(caller.Role == "host" && caller.MachineId == worker.MachineId && Id(worker.Id) && Id(worker.Provider) &&
            state.Policy.Machines.Any(m => m.Id == worker.MachineId) &&
            (worker.SessionId is null || Id(worker.SessionId)) && (worker.WorkspaceId is null || Id(worker.WorkspaceId)) &&
            (worker.BootId is null || Id(worker.BootId)) &&
            (worker.UnavailableReason is null || Id(worker.UnavailableReason)) && (!worker.Eligible || worker.UnavailableReason is null) &&
            worker.ObservedAtUtc <= now.AddSeconds(10) && now - worker.ObservedAtUtc <= TimeSpan.FromSeconds(30), "invalid-worker-observation");
        Require(!worker.Eligible || HasCurrentHostBoot(worker), "worker-boot-conflict");
        if (worker.Candidate is not null) Checkpoint(worker.Candidate);
        if (state.Workers.TryGetValue(worker.Id, out var previous)) Require(previous.MachineId == worker.MachineId &&
            previous.Provider == worker.Provider && previous.SessionId == worker.SessionId && previous.WorkspaceId == worker.WorkspaceId &&
            previous.TemporaryWorker == worker.TemporaryWorker &&
            (worker.ObservedAtUtc > previous.ObservedAtUtc || allowDuplicate && Same(previous, worker)), "worker-identity-conflict");
        Require(worker.SessionId is null || !state.Workers.Values.Any(w => w.Id != worker.Id &&
            w.MachineId == worker.MachineId && w.Provider == worker.Provider && w.SessionId == worker.SessionId),
            "session-already-enrolled");
    }

    public void ReplacePolicy(CoordinationPolicy policy, CoordinationPrincipal caller, long expectedRevision) {
        Require(caller.Role == "operator", "policy-role-denied");
        Policy(policy);
        Require(expectedRevision == state.Policy.Revision && policy.Revision == expectedRevision + 1, "policy-revision-conflict");
        Require(state.Work.Values.Where(w => Occupied.Contains(w.State)).All(w => policy.Machines.Any(m => m.Id == w.Machine)) &&
            state.Retirements.Values.Where(j => j.CompletedAtUtc is null).All(j => policy.Machines.Any(m => m.Id == j.Binding.MachineId)),
            "occupied-machine-removal");
        var changes = CoordinationPolicyValues.Changes(state.Policy, policy);
        state.Policy = policy;
        Note("policy", "policy-updated", caller.Id, policy.Revision, policyChanges: changes);
        Schedule(); // A reduced ceiling blocks new grants; it never terminates existing work.
    }

    /// <summary>Changes one operator-selected value with revision checking and the ordinary policy audit.</summary>
    public CoordinationPolicy SetPolicyValue(PolicyValueCommand command, CoordinationPrincipal caller) {
        Require(caller.Role == "operator", "policy-role-denied");
        Require(command.ExpectedRevision == state.Policy.Revision, "policy-revision-conflict");
        var updated = CoordinationPolicyValues.Set(state.Policy, command);
        if (ReferenceEquals(updated, state.Policy)) return state.Policy;
        ReplacePolicy(updated, caller, command.ExpectedRevision);
        return updated;
    }

    /// <summary>Builds one scoped work overview. Machine occupancy retains all admitted reservations.</summary>
    public CoordinationSummary Summary(string? project, int limit = 8, Func<CoordinationWork, bool>? include = null) {
        var work = state.Work.Values.Where(w => (project is null || w.Request.Checkpoint.Project == project) &&
            (include is null || include(w))).OrderBy(w => w.Order).ToArray();
        bool Pending(CoordinationWork w) => !Terminal.Contains(w.State) ||
            w.Stages?.ContainsKey("accepted") != true && !RetiredUnverified(w) ||
            state.Retirements.TryGetValue(w.Request.Id, out var retirement) && retirement.CompletedAtUtc is null;
        var envelope = new CoordinationSummary(now, state.Policy.Revision,
            work.GroupBy(w => w.State).ToDictionary(g => g.Key, g => g.Count()),
            state.Policy.Machines.Select(m => new MachineAdmission(m.Id, Used(m.Id), m, Fresh(m.Id))).ToArray(), [], false);
        return CoordinationWorkPages.CompleteSummary(envelope, work.Where(Pending)
            .OrderBy(item => Terminal.Contains(item.State)).ThenByDescending(item => item.State == "question")
            .ThenByDescending(item => item.Blocker?.NeedsAction == true), limit);
    }
}
