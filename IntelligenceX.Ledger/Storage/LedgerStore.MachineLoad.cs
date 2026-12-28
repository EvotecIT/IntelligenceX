using DBAClientX;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Storage;

public sealed partial class LedgerStore {
    private sealed record LoadWindow(long Revision, DateTimeOffset Observed, DateTimeOffset? HeavySince, DateTimeOffset? AlertSince,
        double? HeavyCpuPercent = null, double? AlertCpuPercent = null, double? SampleFreshMinutes = null);

    private static bool SameLoadThresholds(LoadWindow window, CoordinationPolicy policy) => window.HeavyCpuPercent is null
        ? window.Revision == policy.Revision
        : window.HeavyCpuPercent == policy.Load.HeavyCpuPercent && window.AlertCpuPercent == policy.Load.AlertCpuPercent &&
          window.SampleFreshMinutes == policy.Load.SampleFreshMinutes;

    private static async Task UpdateLoadAsync(SQLiteAsyncSession db, ReporterHealth health, CoordinationPolicy policy, CancellationToken token) {
        var probe = health.Probe;
        if (probe?.State != "available" || probe.SampledAtUtc is not { } sampled ||
            health.ObservedAtUtc - sampled > TimeSpan.FromMinutes(policy.Load.SampleFreshMinutes)) return;
        // A memory-only probe cannot start or extend a CPU window. Preserve the fact that
        // this machine has supplied load telemetry even after a later transport failure.
        if (probe.CpuUse is null) {
            if (probe.MemoryPressure is not null || probe.MemoryUsedBytes is not null || probe.MemoryTotalBytes is not null)
                await db.ExecuteNonQueryAsync("INSERT OR IGNORE INTO machine_memory_observed(machine) VALUES(@machine)",
                    new Dictionary<string, object?> { ["machine"] = health.MachineId }, token);
            return;
        }
        var previous = await ReadLoadAsync(db, health.MachineId, token);
        if (previous is not null && sampled <= previous.Observed) return;
        var continuous = previous is not null && SameLoadThresholds(previous, policy) &&
            sampled - previous.Observed <= TimeSpan.FromMinutes(policy.Load.SampleFreshMinutes);
        var heavy = probe.CpuUse * 100 > policy.Load.HeavyCpuPercent;
        var alert = probe.CpuUse * 100 > policy.Load.AlertCpuPercent;
        DateTimeOffset? heavySince = null, alertSince = null;
        if (heavy) heavySince = continuous ? previous?.HeavySince ?? sampled : sampled;
        if (alert) alertSince = continuous ? previous?.AlertSince ?? sampled : sampled;
        var window = new LoadWindow(policy.Revision, sampled, heavySince, alertSince,
            policy.Load.HeavyCpuPercent, policy.Load.AlertCpuPercent, policy.Load.SampleFreshMinutes);
        await db.ExecuteNonQueryAsync("INSERT INTO machine_load(machine,json) VALUES(@machine,@json) ON CONFLICT(machine) DO UPDATE SET json=excluded.json",
            new Dictionary<string, object?> { ["machine"] = health.MachineId, ["json"] = Json(window) }, token);
    }

    private static async Task<LoadWindow?> ReadLoadAsync(SQLiteAsyncSession db, string machine, CancellationToken token) =>
        await db.ExecuteScalarAsync("SELECT json FROM machine_load WHERE machine=@machine", new Dictionary<string, object?> { ["machine"] = machine }, token)
            is string json ? Read<LoadWindow>(json) : null;

    private static string? FreshAdvice(SessionFact session, CoordinationPolicy policy, DateTimeOffset now) =>
        session.Origin == "agent" && (session.TurnCount >= policy.Session.FreshAfterTurns ||
            session.CreatedAtUtc <= now.AddDays(-policy.Session.FreshAfterDays)) ? "fresh-session-recommended" : null;

    private static async Task<MachineResourceStatus> MachineResourcesAsync(SQLiteAsyncSession db, string machine,
        ProbeAvailability probe, CoordinationPolicy policy, DateTimeOffset now, CancellationToken token, bool? running) {
        var capacity = policy.Machines.FirstOrDefault(value => value.Id == machine);
        var agents = Convert.ToInt32(await db.ExecuteScalarAsync("""
            SELECT COUNT(*) FROM session_status s JOIN items i ON i.id=s.item
            WHERE s.machine=@machine AND s.open=1 AND s.archived=0
              AND json_extract(i.json,'$.session.origin')='agent'
              AND json_extract(i.json,'$.session.lastActivityAtUtc')>=@cutoff
            """, new Dictionary<string, object?> { ["machine"] = machine,
                ["cutoff"] = now.AddMinutes(-policy.Lease.LiveWithinMinutes).ToString("O") }, token));
        var rows = (await ReservationsAsync(db, now, token)).Where(row => row.Lease.Machine == machine).ToArray();
        var builds = rows.Count(row => row.State == "active" && KeyClass(row.Lease.Key) == "build");
        var tests = rows.Count(row => row.State == "active" && KeyClass(row.Lease.Key) == "test");
        var queued = rows.Count(row => row.State == "queued");
        var window = await ReadLoadAsync(db, machine, token);
        var sampleFresh = probe.State == "available" && probe.SampledAtUtc is { } sampled &&
            now - sampled <= TimeSpan.FromMinutes(policy.Load.SampleFreshMinutes);
        var fresh = sampleFresh && window is not null && SameLoadThresholds(window, policy) &&
            now - window.Observed <= TimeSpan.FromMinutes(policy.Load.SampleFreshMinutes);
        var sustained = fresh && now - window!.AlertSince >= TimeSpan.FromMinutes(policy.Load.AlertMinutes);
        var reason = capacity is { Enabled: false } ? "machine-disabled" :
            running == true && builds + tests >= policy.Bench.HeavySlotsWhileActive ? "benchmark-active" :
            capacity is null ? "machine-capacity-unconfigured" :
            (capacity.BuildSlots > 0 || capacity.TestSlots > 0) &&
            builds >= capacity.BuildSlots && tests >= (capacity.TestSlots ?? capacity.BuildSlots) ? "slots-full" :
            rows.Any(row => row.State == "active" && KeyClass(row.Lease.Key) == "bench") &&
                builds + tests >= policy.Bench.HeavySlotsWhileActive ? "benchmark-active" :
            sampleFresh && probe.MemoryPressure is { } pressure && policy.Load.HeavyMemoryPressure.Contains(pressure, StringComparer.OrdinalIgnoreCase) ? "memory-pressure" :
            fresh && now - window!.HeavySince >= TimeSpan.FromMinutes(policy.Load.HeavySustainedMinutes) ? "sustained-cpu" :
            // A machine too busy to answer its own probe must not look free.
            sampleFresh && probe.CpuUse is not null ? "capacity-available" : "load-unknown";
        return new(capacity?.BuildSlots ?? 0, capacity?.TestSlots ?? capacity?.BuildSlots ?? 0, builds, tests, queued,
            reason switch { "capacity-available" => "yes", "load-unknown" => "unknown", _ => "no" }, reason, sustained) {
            AgentSlots = capacity?.AgentSlots ?? 0, LiveAgents = agents, BenchmarkRunning = running,
            HasLoadHistory = window is not null || await db.ExecuteScalarAsync(
                "SELECT 1 FROM machine_memory_observed WHERE machine=@machine",
                new Dictionary<string, object?> { ["machine"] = machine }, token) is not (null or DBNull)
        };
    }

    // One row per reporter. Process and volume observations are independent of optional CPU telemetry.
    private static (bool? Benchmark, bool Drive) Activity(IEnumerable<ReporterHealth> reports, DateTimeOffset now) {
        bool? running = null;
        var drive = false;
        foreach (var report in reports) {
            if (report.Coverage == null || report.ObservedAtUtc > now.AddSeconds(10) ||
                now - report.ObservedAtUtc > TimeSpan.FromMinutes(2)) continue;
            if (report.Coverage.Contains("benchmark-running")) running = true;
            else if (report.Coverage.Contains("benchmark-idle")) running ??= false;
            drive |= report.Coverage.Contains("drive-not-responding");
        }
        return (running, drive);
    }
}
