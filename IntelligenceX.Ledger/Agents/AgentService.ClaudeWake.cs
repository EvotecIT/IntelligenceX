using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    /// <summary>Signals a Claude hook without taking the wake off the durable delivery feed.</summary>
    private void SignalClaudeWake(CoordinationWake wake, CancellationToken stop) {
        if (LedgerInbox.WakeSignalPath(_settings.HookState, wake.SessionId) is not { } signal) {
            const string evidence = "claude-native-session-id-required";
            if (wake.Delivery?.EvidenceRef != evidence)
                Start("hold:" + wake.Id, () => _ledger.WakeDeliveryAsync(wake.Id,
                    new("hold-" + LocalFiles.Hash(wake.Id)[..24], "held", evidence), stop));
            return;
        }
        if (!File.Exists(signal)) return;
        // The same file serves the shared and local stores. A hook checks both queues when it runs.
        var key = "claude-wake-signal:" + Path.GetFileNameWithoutExtension(signal);
        Start(key, () => {
            Defer(key);
            LocalFiles.WriteAtomic(signal, Guid.NewGuid().ToString("N"));
            return Task.CompletedTask;
        });
    }
}
