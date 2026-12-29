using System.Collections.Concurrent;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    private readonly DateTimeOffset _monitoringSince = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Last, int? Gap, string? Version, ComponentBuild? Build, DateTimeOffset? DriveWarning)> _pulses = new();
    private readonly ConcurrentDictionary<(string, string), (long Hits, long Misses, long Conflicts)> _lookups = new();

    internal void RecordPulse(string machine, DateTimeOffset at, string? version, string? build = null, DateTimeOffset? driveWarning = null) {
        if (version is not { Length: > 0 and <= 80 } || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-'))
            version = null;
        var observed = ComponentBuild.Read(build, at);
        _pulses.AddOrUpdate(machine, (at, null, version, observed, driveWarning), (_, last) => {
            // HTTP handlers may finish out of order. Only a warning matching the committed host time is displayed.
            var latest = driveWarning is null || last.DriveWarning > driveWarning ? last.DriveWarning : driveWarning;
            return at <= last.Last ? last with { DriveWarning = latest } :
                (at, Math.Max(last.Gap ?? 0, Seconds(at - last.Last)), version, observed, latest);
        });
    }

    private void RecordLookup(string project, string caller, int matches) {
        var key = (project, caller);
        if (_lookups.Count >= 4096 && !_lookups.ContainsKey(key)) return;
        _lookups.AddOrUpdate(key, _ => Add(default), (_, prior) => Add(prior));

        (long, long, long) Add((long Hits, long Misses, long Conflicts) current) => matches switch {
            0 => (current.Hits, current.Misses + 1, current.Conflicts),
            1 => (current.Hits + 1, current.Misses, current.Conflicts),
            _ => (current.Hits, current.Misses, current.Conflicts + 1)
        };
    }

    private static int Seconds(TimeSpan value) => (int)Math.Clamp(Math.Ceiling(value.TotalSeconds), 0, int.MaxValue);

    internal async Task<FleetDashboard> DashboardAsync(CoordinationPrincipal caller, string project, DateTimeOffset now,
        Func<string, string> reporter, CancellationToken token, bool diagnose = false, string? request = null, long after = 0) {
        var scope = FeedProject(caller, project);
        var key = caller.ProjectKey(project);
        var catalog = diagnose ? await CatalogEvidenceAsync(scope, token) : default;
        return await ReadAsync(state => {
            var engine = new CoordinationEngine(state, now, configuredPrincipals) {
                RepositoryAliases = caller.RepositoryAliases, ExplicitRepositoryProjects = caller.ExplicitRepositoryProjects,
                RepositoryCatalogAvailable = caller.RepositoryCatalogAvailable
            };
            var view = engine.Summary(null, limit: 0, include: w =>
                (caller.Role == "operator" || w.Requester == caller.Id) && caller.ProjectKey(w.Request.Checkpoint.Project) == key);
            var machines = view.Machines.Where(m => caller.Role == "operator" || engine.HostsCover(m.Id, scope)).Select(m => {
                var host = state.Hosts.GetValueOrDefault(m.Id);
                var status = CoordinationEngine.AgentStatus(host, state.Policy.GrantSeconds, now);
                var pulse = _pulses.GetValueOrDefault(m.Id);
                var observed = ReporterBuilds(m.Id);
                return new FleetNode(m.Id, status.State, reporter(m.Id), status.CreatableProviders,
                    m.Fresh ? host?.LoadHold : null, m.Used.AgentSlots, m.Capacity.AgentSlots, m.Used.BuildSlots,
                    m.Capacity.BuildSlots, host is null ? null : Seconds(now - host.ObservedAtUtc), pulse.Gap,
                    status.Scratch?.Pending, pulse.Version, m.Capacity.Enabled) {
                        AgentBuild = pulse.Build, ReporterBuild = observed.Count == 1 ? observed.Values.Single() : null,
                        ReporterBuilds = observed,
                        ProviderBlocks = m.Fresh ? host?.ProviderBlocks : null, Cleanup = status.Scratch
                    };
            }).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
            var work = state.Work.Values.Where(w => (caller.Role == "operator" || w.Requester == caller.Id) &&
                caller.ProjectKey(w.Request.Checkpoint.Project) == key).ToArray();
            var completed = work.Where(w => w.State == "succeeded").ToArray();
            var measured = completed.Where(w => state.Usage.TryGetValue(w.Request.Id, out var u) &&
                u.Any(v => v.Kind == "worker" && v.TotalTokens > 0)).ToArray();
            var tokens = measured.SelectMany(w => state.Usage[w.Request.Id]).Sum(u => (decimal)u.TotalTokens);
            var usage = work.SelectMany(w => state.Usage.GetValueOrDefault(w.Request.Id) ?? []).ToArray();
            var waits = work.Where(w => w.Stages?.ContainsKey("admitted") == true)
                .Select(w => Seconds(w.Stages!["admitted"] - w.RequestedAtUtc)).Order().ToArray();
            var oldest = work.Where(w => w.State == "queued").Select(w => (int?)Seconds(now - w.RequestedAtUtc)).Max();
            var questions = _lookups.GetValueOrDefault((scope, caller.Id));
            return new FleetDashboard(now, scope, state.Policy.Enabled, state.Policy.Revision, machines, view.Counts,
                completed.Length, measured.Length, measured.Length == 0 ? null : Math.Round(tokens / measured.Length, 1),
                usage.Sum(u => u.Provider == "claude" ? u.InputTokens : Math.Max(0M, (decimal)u.InputTokens - u.CachedInputTokens)),
                usage.Sum(u => (decimal)u.OutputTokens),
                usage.Where(u => u.Kind == "wake").Sum(u => (decimal)u.TotalTokens), work.Count(w => w.Reroute is not null),
                waits.Length == 0 ? null : waits[(int)Math.Ceiling(waits.Length * 0.95) - 1], oldest,
                work.Count(w => state.ResultOutbox.GetValueOrDefault(w.Request.Id) is { ConsumedAtUtc: null, State: not CoordinationEngine.Unverified }),
                questions.Hits, questions.Misses, questions.Conflicts, _monitoringSince) {
                    Diagnosis = diagnose ? Diagnose(state, work, now, request, after, catalog, caller) : null
                };
        }, token);
    }
}
