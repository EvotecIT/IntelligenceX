using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

// Coalesce repeated sweeps, but never let a previous signal consume a new message's pickup window.
internal sealed class ClaudeMessageSignals {
    private readonly Dictionary<string, (long Order, DateTimeOffset Until)> _sent = new(StringComparer.Ordinal);

    internal bool Due(string key, long order, DateTimeOffset now) {
        if (_sent.TryGetValue(key, out var previous) && previous.Order >= order && now < previous.Until) return false;
        foreach (var stale in _sent.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray()) _sent.Remove(stale);
        _sent[key] = (order, now.AddMinutes(1));
        return true;
    }
}

internal sealed partial class AgentService {
    private readonly ClaudeMessageSignals _messageSignals = new();

    /// <summary>A result, question or notice waiting for a Claude session. Hold records why it still waits.</summary>
    private sealed record ClaudeInboxItem(string Id, string SessionId, string? HeldOn, Func<string, Task> Hold);

    /// <summary>When an item's session was last signalled and how often, kept on disk so a restart doesn't repeat it.
    /// Missed counts the signals repeated because the session's hook got no answer from the Ledger.</summary>
    internal sealed record ClaudeSignal(DateTimeOffset AtUtc, int Count, int Missed = 0);

    private const int MissedPickupRetries = 3;

    private string ClaudeSignalsFile => Path.Combine(_settings.StateDirectory, "claude-signals.json");

    private Dictionary<string, ClaudeSignal> LoadClaudeSignals() {
        try {
            return File.Exists(ClaudeSignalsFile)
                ? JsonSerializer.Deserialize<Dictionary<string, ClaudeSignal>>(File.ReadAllText(ClaudeSignalsFile)) ?? []
                : [];
        } catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Tells sessions that their inbox has something, once per session however much waits. The session's own hook
    /// wakes it and hands it the text, so no model runs to deliver it. An item is signalled again only as often as the
    /// policy allows, because each signal can start a turn; after that it waits for the session's next prompt.</summary>
    private void SignalClaudeInboxes(IReadOnlyCollection<ClaudeInboxItem> items) {
        if (items.Count == 0) return;
        var signals = LoadClaudeSignals();
        var now = DateTimeOffset.UtcNow;
        foreach (var session in items.GroupBy(item => item.SessionId, StringComparer.OrdinalIgnoreCase)) {
            if (Deferred("signal:" + session.Key)) continue;
            var path = LedgerInbox.WakeSignalPath(_settings.HookState, session.Key);
            var evidence = path is null ? "claude-native-session-id-required" : !File.Exists(path) ? "claude-session-not-enrolled" : null;
            var missedPath = evidence is null ? LedgerInbox.MissedPickupPath(_settings.HookState, session.Key) : null;
            var missed = missedPath is not null && File.Exists(missedPath);
            var due = evidence is null ? session.Where(item => ClaudeSignalDue(signals.GetValueOrDefault(item.Id), _policy, now, missed)).ToArray() : [];
            var before = due.Where(item => signals.ContainsKey(item.Id)).ToDictionary(item => item.Id, item => signals[item.Id]);
            foreach (var item in due) signals[item.Id] = NextClaudeSignal(signals.GetValueOrDefault(item.Id), now, missed);
            if (due.Length > 0) {
                // Recorded first: a lost signal leaves the item for the next one, a repeated one could start a turn each sweep.
                LocalFiles.WriteAtomic(ClaudeSignalsFile, JsonSerializer.Serialize(signals));
                try {
                    // Cleared before the signal, so a note from the pickup this one starts is kept.
                    if (missed) File.Delete(missedPath!);
                    LocalFiles.WriteAtomic(path!, Guid.NewGuid().ToString("N"));
                    Succeeded("signal:" + session.Key);
                } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                    // No signal went out, so it doesn't count as one; it is tried again less and less often.
                    if (missed) LedgerInbox.MarkPickupMissed(_settings.HookState, session.Key);
                    foreach (var item in due) {
                        if (before.TryGetValue(item.Id, out var prior)) signals[item.Id] = prior;
                        else signals.Remove(item.Id);
                    }
                    LocalFiles.WriteAtomic(ClaudeSignalsFile, JsonSerializer.Serialize(signals));
                    Backoff("signal:" + session.Key);
                    Log("claude-signal-failed", session.Key + " " + error.GetType().Name);
                    continue;
                }
            }
            foreach (var item in session.Except(due)) {
                // The session gets a minute to collect before the item says that it waits.
                if (evidence is null && now - signals[item.Id].AtUtc < TimeSpan.FromMinutes(1)) continue;
                var hold = evidence ?? "claude-waiting-for-session";
                if (item.HeldOn != hold) Start("hold:" + item.Id, () => item.Hold(hold));
            }
        }
    }

    internal static bool ClaudeSignalDue(ClaudeSignal? last, AskPolicy policy, DateTimeOffset now, bool missed = false) =>
        last is null || missed && last.Missed < MissedPickupRetries || last.Count <= policy.UnreachableRetries && now - last.AtUtc >= TimeSpan.FromMinutes(policy.UnreachableRetryMinutes);

    /// <summary>A signal repeated after a missed pickup doesn't use up the ones the policy allows.</summary>
    internal static ClaudeSignal NextClaudeSignal(ClaudeSignal? last, DateTimeOffset now, bool missed) =>
        last is null ? new(now, 1) : missed && last.Missed < MissedPickupRetries
            ? last with { AtUtc = now, Missed = last.Missed + 1 }
            : last with { AtUtc = now, Count = last.Count + 1 };

    /// <summary>Forgets settled items. One being collected is briefly missing from the feed, so its entry stays a while.</summary>
    private void ForgetClaudeSignals(IEnumerable<string> waiting) {
        var signals = LoadClaudeSignals();
        var keep = waiting.ToHashSet(StringComparer.Ordinal);
        var settled = signals.Where(pair => !keep.Contains(pair.Key) && DateTimeOffset.UtcNow - pair.Value.AtUtc > TimeSpan.FromMinutes(5)).ToArray();
        if (settled.Length == 0) return;
        foreach (var (id, _) in settled) signals.Remove(id);
        LocalFiles.WriteAtomic(ClaudeSignalsFile, JsonSerializer.Serialize(signals));
    }

    /// <summary>Signals a Claude hook without taking the wake off the durable delivery feed.</summary>
    private void SignalClaudeWake(CoordinationWake wake, CancellationToken stop) {
        var signal = LedgerInbox.WakeSignalPath(_settings.HookState, wake.SessionId);
        var evidence = signal is null ? "claude-native-session-id-required" :
            !File.Exists(signal) ? "claude-session-not-enrolled" : null;
        if (evidence is not null) {
            if (wake.Delivery?.EvidenceRef != evidence) {
                var hold = new CoordinationWakeDeliveryCommand("hold-" + LocalFiles.Hash(wake.Id)[..24], "held", evidence);
                if (wake.Message is null) Start("hold:" + wake.Id, () => _ledger.WakeDeliveryAsync(wake.Id, hold, stop));
                else Start("hold-message:" + wake.Id, () => _ledger.ThreadMessageDeliveryAsync(wake.Id, hold, stop));
            }
            return;
        }
        // The same file serves the shared and local stores. A hook checks both queues when it runs.
        var key = (wake.Message is null ? "claude-wake-signal:" : "claude-message-signal:") + Path.GetFileNameWithoutExtension(signal);
        if (wake.Message != null && (_active.ContainsKey(key) || Deferred(key) ||
            !_messageSignals.Due(key, wake.Order, DateTimeOffset.UtcNow))) return;
        Start(key, () => {
            if (wake.Message == null) Defer(key);
            LocalFiles.WriteAtomic(signal!, Guid.NewGuid().ToString("N"));
            return Task.CompletedTask;
        });
    }
}
