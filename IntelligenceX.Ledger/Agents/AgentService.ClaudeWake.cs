using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    /// <summary>Signals a Claude hook without taking the wake off the durable delivery feed.</summary>
    private void SignalClaudeWake(CoordinationWake wake, CancellationToken stop) {
        var signal = LedgerInbox.WakeSignalPath(_settings.HookState, wake.SessionId);
        var evidence = signal is null ? "claude-native-session-id-required" :
            !File.Exists(signal) ? "claude-session-not-enrolled" : null;
        if (evidence is not null) {
            if (wake.Delivery?.EvidenceRef != evidence)
                Start("hold:" + wake.Id, () => _ledger.WakeDeliveryAsync(wake.Id,
                    new("hold-" + LocalFiles.Hash(wake.Id)[..24], "held", evidence), stop));
            return;
        }
        // The same file serves the shared and local stores. A hook checks both queues when it runs.
        var key = "claude-wake-signal:" + Path.GetFileNameWithoutExtension(signal);
        Start(key, () => {
            Defer(key);
            LocalFiles.WriteAtomic(signal!, Guid.NewGuid().ToString("N"));
            return Task.CompletedTask;
        });
    }
}
