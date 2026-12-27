using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    /// <summary>Change only the provider choice before first admission. Serialized with grants and cancellation.</summary>
    public CoordinationWork Reroute(string id, ProviderReroute command, CoordinationPrincipal caller) {
        Require(state.Work.TryGetValue(id, out var work) && IsAsk(work) && caller.Role == "client" &&
            caller.RequesterId is null && work.Requester == caller.Id && caller.AllowsProject(work.Request.Checkpoint.Project) &&
            work.Request.ReturnTo is { } back && back.MachineId == caller.MachineId && back.Provider == command.SessionProvider &&
            Id(command.SessionId) && CoordinationSessions.Same(back.Provider, back.SessionId, command.SessionId), "reroute-owner-conflict");
        if (work.Reroute?.Approval == command) return work;
        Require(work.State == "queued" && work.Generation == 0 && Unadmitted(work) && state.Policy.Enabled &&
            QueuedDispatchHold(work) is null, "reroute-not-queued");
        var request = work.Request;
        Require(command.ExpectedRevision == (work.Reroute is null ? 0 : work.Reroute.Approval.ExpectedRevision + 1) &&
            request.RequiredProvider == command.ExpectedProvider && command.Provider != command.ExpectedProvider, "reroute-conflict");
        Require(command.Provider is "codex" or "claude" && Id(command.Model) && command.Effort is not null &&
            Effort(command.Effort) && request.Helper?.Output != "visual-review" && request.Helper?.ContinuesRequestId is null &&
            request.Helper?.ForkSessionId is null && !request.ReuseSession && request.WorkerId is null &&
            WatchedReviewSource.BaseCommit(request) is null, "reroute-incompatible");
        var next = Alternate(request, new(command.Provider, command.Model, command.Effort));
        Request(next, caller);
        var targets = state.Policy.Machines.Where(m => m.Enabled && (request.MachineId is null || request.MachineId == m.Id) &&
            m.Capabilities.Contains(request.Capability) && Fits(request.Resources, m, new()) && Fresh(m.Id) &&
            state.Hosts[m.Id].Capabilities.Contains(request.Capability) && CreationProvider(next, m, state.Hosts[m.Id]) == command.Provider)
            .Select(m => m.Id).ToArray();
        Require(targets.Length > 0, "reroute-provider-unavailable");
        CheckModel(command.Provider, targets, next.Helper!.Model, command.Effort, fromAsk: true);
        var change = work.Reroute is { } previous ? previous with { Approval = command, AtUtc = now } :
            new ProviderChange(command.ExpectedProvider, request.Helper?.Model, request.Helper?.Effort, command, now);
        state.Work[id] = work with { Request = next, Reroute = change, Blocker = null, Reason = null };
        Note(id, "provider-rerouted", caller.Id, work.Generation, command.Provider);
        Schedule();
        return state.Work[id];
    }

    private static CoordinationRequest Alternate(CoordinationRequest request, ProviderFallback alternative) =>
        request with { RequiredProvider = alternative.Provider, Helper = (request.Helper ?? new()) with {
            Model = ModelAliases.Name(alternative.Model), Effort = alternative.Effort
        } };

    private CoordinationWork ApplyFallback(CoordinationWork work) {
        var request = work.Request;
        if (work.Fallback is not { } fallback || work.Reroute is not null || work.Generation != 0 ||
            !IsAsk(work) || !Unadmitted(work) || request.MachineId is not { } id || !Fresh(id) ||
            request.ReturnTo is not { } back || request.RequiredProvider is not { } primary) return work;
        var machine = state.Policy.Machines.FirstOrDefault(m => m.Id == id && m.Enabled);
        var host = state.Hosts[id];
        if (machine is null || !machine.Capabilities.Contains(request.Capability) ||
            !host.Capabilities.Contains(request.Capability) || !Fits(request.Resources, machine, new()) ||
            CreationProvider(request, machine, host) is not null && ModelPlaceable(request, id)) return work;
        var next = Alternate(request, fallback);
        if (CreationProvider(next, machine, host) != fallback.Provider || !ModelPlaceable(next, id)) return work;
        var approval = new ProviderReroute(back.Provider, back.SessionId, primary, 0, fallback.Provider, fallback.Model, fallback.Effort);
        var change = new ProviderChange(primary, request.Helper?.Model, request.Helper?.Effort, approval, now);
        Note(request.Id, "provider-fallback", work.Requester, 0, fallback.Provider);
        return state.Work[request.Id] = work with { Request = next, Reroute = change, Blocker = null, Reason = null };
    }

    private QueueDiagnostic Diagnose(CoordinationRequest request, string reason) {
        if (!CanCreateWorker(request) && request.WorkerId is null && !request.ReuseSession && reason == "worker-unavailable")
            return new(reason, request.MachineId, request.RequiredProvider, [], "Check the enrolled workers for this capability.", false);
        var machine = request.MachineId;
        if (machine is null) {
            var possible = state.Policy.Machines.Where(m => m.Enabled && m.Capabilities.Contains(request.Capability) &&
                Fits(request.Resources, m, new()) && ModelPlaceable(request, m.Id) &&
                (request.RequiredProvider is null || m.AllowedCreateProviders?.Contains(request.RequiredProvider) == true))
                .OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
            if (possible.Length == 1) machine = possible[0].Id;
            else if (possible.Length > 1 && reason == "worker-unavailable" && request.RequiredProvider is not null &&
                CanCreateWorker(request)) {
                // Use the named-machine diagnosis for each eligible route. Keep the response bounded
                // even on large fleets, and show actionable routes first.
                var routes = possible.Select(m => Diagnose(request with { MachineId = m.Id }, reason))
                    .OrderByDescending(r => r.NeedsAction).ToArray();
                var groups = routes.GroupBy(r => r.Code).ToArray();
                var summary = string.Join(" ", groups.Select(group => {
                    var first = group.First();
                    var others = group.Count() > 1 ? $" (+{group.Count() - 1})" : "";
                    return $"{first.Machine}{others} [{first.Code}] {first.Recovery}";
                }));
                return new(groups.Length == 1 ? groups[0].Key : "multiple-provider-blocks", null, request.RequiredProvider,
                    routes.SelectMany(r => r.AvailableProviders).Distinct(StringComparer.Ordinal).Take(4).ToArray(),
                    summary, routes.Any(r => r.NeedsAction));
            }
        }
        var provider = request.RequiredProvider;
        var host = machine is not null && Fresh(machine) ? state.Hosts[machine] : null;
        QueueDiagnostic Block(string code, string recovery, bool action = true) =>
            new(code, machine, provider, host?.CreatableProviders ?? [], recovery, action);
        if (reason is "capacity" or "machine-busy") return Block(reason, QueuedNotice(reason), false);
        if (request.WorkerId is not null || request.ReuseSession)
            return Block("session-unavailable", "Check the requested session and its workspace before retrying.");
        if (machine is null)
            return Block(reason, "Check eligible machines, capabilities and provider readiness with machine_status.", false);
        var target = state.Policy.Machines.FirstOrDefault(m => m.Id == machine && m.Enabled);
        if (target is null) return Block("machine-disabled", "Check machine enrollment and policy.");
        if (host is null) return Block("agent-stale", "Waiting for a fresh agent heartbeat. Check machine_status if this persists.", false);
        if (!target.Capabilities.Contains(request.Capability) || !host.Capabilities.Contains(request.Capability) ||
            WatchedReviewSource.BaseCommit(request) is not null && !host.Capabilities.Contains(WatchedReviewSource.Capability))
            return Block("capability-unavailable", "Check the target agent capabilities.");
        if (!Fits(request.Resources, target, new()) || request.Resources.Processors?.Any(p => host.Processors?.Contains(p) != true) == true)
            return Block("resources-unsupported", "Check the requested resources against machine capacity.");
        if (!ModelPlaceable(request, machine))
            return Block("model-unsupported", "Check the model and effort with models before choosing another route.");
        if (provider is not ("codex" or "claude"))
            return Block(reason, "Check the requested worker and machine_status.", false);
        if (target.AllowedCreateProviders?.Contains(provider) != true)
            return Block("provider-disabled", "Check the providers allowed by machine policy.");
        var cause = host.ProviderBlocks?.GetValueOrDefault(provider);
        return cause switch {
            "signed-out" or "expired" => Block("provider-" + cause,
                $"Run {(provider == "claude" ? "claude auth login" : "codex login")} on {machine}. Ledger retries automatically."),
            "refresh-failed" => Block("refresh-failed", "Confirm the intended account in the owning Codex client and check the failed ask before continuing."),
            "usage-limit" => Block("usage-limit", "Waiting for the usage limit to clear. Signing in again will not reset it.", false),
            "app-chat-closed" => Block("app-chat-closed", "Open the Claude chat selected to run Ledger jobs."),
            _ => Block("provider-unavailable", "Check auth_state and machine_status for the target provider.", false)
        };
    }

    private void NotifyBlocked(CoordinationWork work) {
        if (!IsAsk(work) || work.Blocker is not { NeedsAction: true } blocker) return;
        var message = $"Request {work.Request.Id} is queued on {blocker.Machine ?? "eligible machines"} ({blocker.Provider}, {blocker.Code}). " +
            blocker.Recovery + " Check request_status before acting.";
        if (!state.Questions.Values.Any(q => q.RequestId == work.Request.Id && q.Kind == "notice" && q.QueueBlock == QueueKey(work) && q.Text == message))
            AddQueueNotice(work, message);
    }

    private static bool CurrentQueueNotice(CoordinationWork work, CoordinationQuestion question) =>
        question.QueueBlock is null || work.State == "queued" && QueueKey(work) == question.QueueBlock;

    private static string QueueKey(CoordinationWork work) =>
        work.Blocker?.Machine + "/" + work.Request.RequiredProvider + "/" + (work.Blocker?.Code ?? work.Reason ?? "waiting") +
            "/" + (work.Blocker?.Episode ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void AddQueueNotice(CoordinationWork work, string message) {
        var notice = AddQuestion(work, "notice", message);
        state.Questions[QuestionKey(work.Request.Id, notice.Number)] = notice with { QueueBlock = QueueKey(work) };
    }
}
