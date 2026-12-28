using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Storage;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Hosting;

internal static class LeaseEndpoints {
    /// <summary>One machine's status, or null for a machine with no expected reporter.</summary>
    internal static async Task<MachineStatus?> ReadMachineStatusAsync(LedgerStore store, LedgerSettings settings, string id,
        DateTimeOffset now, CancellationToken ct, MachineAgentStatus? agent = null, bool forAdmission = false) {
        if (!settings.ExpectedReporters.TryGetValue(id, out var expected)) {
            if (agent is null || agent.State is "not-enrolled" or "not-configured") return null;
            return await store.MachineStatusAsync(id, "not-configured", now, agent, ct, forAdmission);
        }
        var health = await store.HeartbeatsAsync(ct);
        var state = expected.All(health.ContainsKey) && expected.All(r => now - health[r] <= settings.Rules.ReporterTimeout)
            ? "healthy" : expected.Any(health.ContainsKey) ? "reporter-silent" : "not-enrolled";
        return await store.MachineStatusAsync(id, state, now, agent, ct, forAdmission);
    }

    /// <summary>Keep metadata-only operation possible when a configured reporter loses telemetry.
    /// Hosts without a configured reporter retain policy-only scheduling.</summary>
    internal static async Task<string?> HelperLoadHoldAsync(LedgerStore store, LedgerSettings settings, string id, CancellationToken ct) {
        try {
            // Only enforce reporter load and explicit reservations. Process names are advisory.
            var status = await ReadMachineStatusAsync(store, settings, id, DateTimeOffset.UtcNow, ct, forAdmission: true);
            if (status is null) return null;
            if (status.Resources?.Reason is "memory-pressure" or "sustained-cpu" or "slots-full" or "benchmark-active")
                return status.Resources.Reason;
            if (status.Reporter == "reporter-silent") return "load-unknown";
            // A probe is optional. Before the first sample (including bootstrap) enforce configured slots and
            // reservations only. Once telemetry exists, its loss must not look like additional capacity.
            if (status.Resources is { HasLoadHistory: false } && status.Probe is { State: "unavailable",
                SampledAtUtc: null, Reason: "not-reported" or "not-configured" or "transport-unavailable" or "pairing-pending" }) return null;
            return status.Resources is null or { Reason: "load-unknown" } ? "load-unknown" : null;
        } catch (Exception error) when (error is not OperationCanceledException) {
            return "load-unknown";
        }
    }

    internal static void Map(WebApplication app, LedgerStore store, LedgerSettings settings, CoordinationStore? coordination) {
        const string api = "/api/ledger/v1";
        app.MapGet(api + "/leases", async (string key, bool? prefix, CancellationToken ct) =>
            Results.Ok(await store.WhoAsync(key, prefix ?? false, DateTimeOffset.UtcNow, ct)));
        app.MapPost(api + "/leases/acquire", async (LeaseAcquire value, CancellationToken ct) =>
            Results.Ok(await store.AcquireLeaseAsync(value, DateTimeOffset.UtcNow, ct)));
        app.MapPost(api + "/leases/renew", async (LeaseRenew value, CancellationToken ct) =>
            Results.Ok(await store.RenewLeaseAsync(value, DateTimeOffset.UtcNow, ct)));
        app.MapPost(api + "/leases/release", async (LeaseRelease value, CancellationToken ct) =>
            Results.Ok(await store.ReleaseLeaseAsync(value, DateTimeOffset.UtcNow, ct)));
        // Approving a longer reservation is an operator decision, so it sits behind coordination authentication
        // rather than the lease write token every session holds.
        const string approvals = "/api/coordination/v1/lease-approvals";
        app.MapGet(approvals, async (HttpContext http, CancellationToken ct) => {
            Coordination.CoordinationValidation.Require(CoordinationEndpoints.Caller(http).Role == "operator", "lease-approval-role-denied");
            return Results.Ok(await store.PendingLeaseApprovalsAsync(DateTimeOffset.UtcNow, ct));
        });
        app.MapPost(approvals, async (LeaseApproval value, HttpContext http, CancellationToken ct) => {
            Coordination.CoordinationValidation.Require(CoordinationEndpoints.Caller(http).Role == "operator", "lease-approval-role-denied");
            return Results.Ok(await store.ApproveLeaseAsync(value, DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(api + "/machine-status/{id}", async (string id, CancellationToken ct) => {
            var now = DateTimeOffset.UtcNow;
            var agent = coordination is null ? new MachineAgentStatus("not-configured")
                : await coordination.ReadAgentStatusAsync(id, now, ct);
            var status = await ReadMachineStatusAsync(store, settings, id, now, ct, agent);
            return status is null ? Results.NotFound() : Results.Ok(status);
        });
        app.MapGet(api + "/budget-status", async (CancellationToken ct) => {
            // Session limits are observed from every reporter; account windows and credits come from this host's own clients.
            var observed = store.BudgetStatusAsync(ct);
            var accounts = AccountLimits.ReadAsync(ct);
            var status = await observed;
            var now = DateTimeOffset.UtcNow;
            return Results.Ok(status with {
                Accounts = await accounts,
                Models = coordination is null ? [] : new[] { "codex", "claude" }.SelectMany(provider => coordination.RecentModelUsage(provider, now)
                    .Select(t => new BudgetModelUsage(provider, t.Model, t.Effort, t.Input, t.Output))).ToArray(),
                Coverage = status.Coverage.Replace("credits-and-reset-unknown", "accounts:ledger-host-only", StringComparison.Ordinal)
            });
        });
        app.MapGet(api + "/model-usage", async (int? days, CancellationToken ct) => {
            if (days is not (null or 1 or 7 or 30)) return Results.BadRequest();
            if (coordination is null) return Results.NotFound();
            return Results.Ok(await coordination.UsageAsync(days ?? 7, DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(api + "/models", async (CancellationToken ct) => coordination is null ? Results.NotFound()
            : Results.Ok(await coordination.ModelCatalogAsync(DateTimeOffset.UtcNow, ct)));
        app.MapGet(api + "/auth-state", async (string? machine, int? changes, CancellationToken ct) => {
            var now = DateTimeOffset.UtcNow;
            var view = await store.AuthStateAsync(now, settings.ExpectedReporters, settings.Rules.ReporterTimeout, machine,
                Math.Clamp(changes ?? 50, 0, 500), ct);
            if (coordination is not null) {
                var samples = await coordination.ReadObservationsAsync(now, ct);
                view = view with { Machines = view.Machines.Select(m => {
                    var sample = samples.GetValueOrDefault(m.Machine);
                    return m with { Scratch = sample.Scratch, ClaudeApp = sample.ClaudeApp, Blocked = sample.Blocked };
                }).ToArray() };
            }
            return Results.Ok(view);
        });
        app.MapGet(api + "/github-budget", async (CancellationToken ct) => Results.Ok(await store.GitHubBudgetAsync(DateTimeOffset.UtcNow, ct)));
        async Task<string[]> RepositoryCoverage(CancellationToken ct) {
            var reporting = await store.ReportedRepositoryMachinesAsync(ct);
            var health = await store.HeartbeatsAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var coverage = settings.ExpectedReporters.Keys.Except(reporting, StringComparer.Ordinal)
                .Select(machine => "repository-metadata-unobserved:" + machine).ToList();
            foreach (var pair in settings.ExpectedReporters) {
                if (pair.Value.All(reporter => !health.ContainsKey(reporter))) coverage.Add("reporter-not-enrolled:" + pair.Key);
                else if (pair.Value.Any(reporter => !health.TryGetValue(reporter, out var at) || now - at > settings.Rules.ReporterTimeout))
                    coverage.Add("reporter-silent:" + pair.Key);
            }
            return coverage.ToArray();
        }
        app.MapGet(api + "/repo-activity", async (string repo, bool? recent24h, bool? details, CancellationToken ct) => {
            var result = await store.RepositoryActivityAsync(repo, DateTimeOffset.UtcNow, ct, recent24h ?? false,
                details: true, expectedReporters: settings.ExpectedReporters);
            result = result with {
                Coverage = result.Coverage.Concat(await RepositoryCoverage(ct)).ToArray(),
                ExpectedCheckoutMachines = details == true ? settings.ExpectedReporters.Keys.Order(StringComparer.Ordinal).ToArray() : null
            };
            return Results.Ok(details == true ? result : RepositoryActivityFormatting.Compact(result));
        });
        app.MapGet(api + "/overlap", async (string repo, string? branch, string[]? files, string? text, bool? recent24h, bool? details, CancellationToken ct) => {
            var activity = await store.RepositoryActivityAsync(repo, DateTimeOffset.UtcNow, ct, recent24h ?? false,
                details: true, expectedReporters: settings.ExpectedReporters);
            activity = activity with { Coverage = activity.Coverage.Concat(await RepositoryCoverage(ct)).ToArray() };
            var result = RepositoryOverlapEvaluator.Evaluate(activity, branch, files, text);
            return Results.Ok(details == true ? result : RepositoryActivityFormatting.Compact(result));
        });
        app.MapPost(api + "/project-evidence", async (LedgerEvent value, CancellationToken ct) => {
            var now = DateTimeOffset.UtcNow;
            if (!EventAdmission.Valid(value, settings, now) || value.GlobalWork is null) return Results.BadRequest();
            await store.IngestAsync([value], now, ct, journal: false);
            return Results.Ok(new { ok = true });
        });
        app.MapPost(api + "/reporters/health", async (ReporterHealth value, HttpContext http, CancellationToken ct) => {
            var now = DateTimeOffset.UtcNow;
            if (value is null || !settings.ExpectedReporters.TryGetValue(value.MachineId ?? "", out var reporters) ||
                !reporters.Contains(value.ReporterId) || !LedgerStore.LeaseKey(value.SourceVersion) ||
                value.ObservedAtUtc.Offset != TimeSpan.Zero || value.ObservedAtUtc > now.AddMinutes(2) ||
                value.Coverage is null || value.Coverage.Length > 32 || value.Coverage.Any(c => !LedgerStore.LeaseKey(c)) ||
                value.Progress?.Length > 128 || value.Progress?.Any(p => p is null || !LedgerStore.LeaseKey(p.ItemId) || !LedgerStore.LeaseKey(p.TurnId) ||
                    p.LastActivityAtUtc.Offset != TimeSpan.Zero || p.LastActivityAtUtc > value.ObservedAtUtc) == true ||
                !GitHubUsageValidation.Valid(value.GitHubUsage, now) || !AuthStateValidation.Valid(value.Auth, now) ||
                !LedgerStore.ValidCheckoutCensus(value.Checkouts, now))
                return Results.BadRequest(new { error = "invalid-health" });
            if (!ValidProbe(value.Probe, now)) value = value with { Probe = new("unavailable", "invalid-source-data") { ObservedAtUtc = now } };
            await store.UpdateReporterHealthAsync(value, ct);
            coordination?.RecordReporter(value.MachineId!, value.ReporterId!, now,
                http.Request.Headers[ComponentBuild.Header].FirstOrDefault());
            var policy = await store.ReadPolicyAsync(ct);
            return Results.Ok(new ReporterHealthReceipt(true, policy.Revision, policy.Session));
        });
    }

    private static bool ValidProbe(ProbeAvailability? probe, DateTimeOffset now) => probe is null ||
        probe.State is "available" or "unavailable" or "paused" &&
        (probe.Reason is null || probe.Reason.Length <= 128 && LedgerStore.LeaseKey(probe.Reason)) &&
        (probe.CpuUse is null || double.IsFinite(probe.CpuUse.Value) && probe.CpuUse is >= 0 and <= 1) &&
        probe.MemoryPressure?.Length is not > 64 && probe.MemoryUsedBytes is not < 0 && probe.MemoryTotalBytes is not < 0 && probe.SwapUsedBytes is not < 0 &&
        (probe.LoadAverage is null || probe.LoadAverage.Length <= 3 && probe.LoadAverage.All(n => double.IsFinite(n) && n >= 0)) &&
        (probe.Volumes is null || probe.Volumes.Length <= 8 && probe.Volumes.All(v => v is not null && v.Mount is { Length: <= 256 } && v.FreeBytes >= 0 && v.TotalBytes >= 0)) &&
        (probe.ObservedAtUtc is null || probe.ObservedAtUtc <= now.AddMinutes(2)) &&
        (probe.SampledAtUtc is null || probe.SampledAtUtc <= now.AddMinutes(2));
}
