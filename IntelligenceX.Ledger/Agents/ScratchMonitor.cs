using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Collect separately from the cleanup worker so a large tree cannot delay a deletion or a heartbeat.</summary>
internal sealed class ScratchMonitor {
    internal volatile ScratchResult? Latest;

    internal async Task ObserveAsync(AgentSettings settings, CancellationToken stop) {
        var store = new ScratchCleanupStore(settings);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do {
            try {
                Latest = store.Inventory(DateTimeOffset.UtcNow, stop);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException) {
                Latest = new([], new(DateTimeOffset.UtcNow, 0, 0, 0, 0, 0, 0, 0, Unavailable: true));
                AgentService.Log("scratch-inventory-unavailable", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
    }
}
