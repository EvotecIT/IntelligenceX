using System.Collections.Concurrent;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    // Replace snapshots instead of accumulating uploads. A restarted writer repopulates on the next observation.
    private readonly ConcurrentDictionary<string, ModelUsageSnapshot> _usage = new(StringComparer.Ordinal);

    internal static bool ValidUsage(ModelUsageSnapshot value, DateTimeOffset now) =>
        value.ObservedAtUtc <= now.AddSeconds(10) && now - value.ObservedAtUtc < TimeSpan.FromMinutes(30) &&
        value.Files is >= 0 and <= 20000 && value.IncompleteFiles >= 0 && value.MissingUsage >= 0 &&
        value.Rows is { Length: <= 120 } && value.Rows.All(r => r is not null && r.Days is 1 or 7 or 30 &&
            r.Provider is "codex" or "claude" && UsageCounters.Model(r.Model) && UsageCounters.Effort(r.Effort) == r.Effort &&
            r.Samples is > 0 and <= 500000 && r.SessionDays > 0 && r.SessionDays <= r.Samples &&
            r.Input >= 0 && r.Output >= 0 && r.Cached is not < 0 && r.Written is not < 0 && r.Reasoning is not < 0 &&
            !(r.Cached > r.Input || r.Written > r.Input || r.Reasoning > r.Output) &&
            r.ReasoningSamples >= 0 && r.ReasoningSamples <= r.Samples && r.Reasoning.HasValue == (r.ReasoningSamples > 0) &&
            r.MedianSessionDay >= 0 && r.P90SessionDay >= r.MedianSessionDay) &&
        value.Rows.GroupBy(r => r.Days).All(g => g.Count() <= 40) &&
        value.Rows.DistinctBy(r => (r.Days, r.Provider, r.Model, r.Effort)).Count() == value.Rows.Length;

    internal async Task<bool> PublishUsageAsync(string machine, ModelUsageSnapshot snapshot, CancellationToken token) {
        if (!await ReadAsync(s => s.Policy.Machines.Any(m => m.Id == machine), token)) return false;
        _usage.AddOrUpdate(machine, snapshot, (_, before) => before.ObservedAtUtc > snapshot.ObservedAtUtc ? before : snapshot);
        return true;
    }

    internal async Task<ModelUsageReport> UsageAsync(int days, DateTimeOffset now, CancellationToken token) {
        var machines = await ReadAsync(s => s.Policy.Machines.Select(m => m.Id).ToArray(), token);
        return new(now, days, machines.Select(id => new MachineUsage(id,
            _usage.TryGetValue(id, out var item) && now - item.ObservedAtUtc < TimeSpan.FromMinutes(30)
                ? item with { Rows = item.Rows.Where(row => row.Days == days).ToArray() } : null)).ToArray());
    }
}
