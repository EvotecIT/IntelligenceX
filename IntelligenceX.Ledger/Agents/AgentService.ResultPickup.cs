using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    private const string ResultPickupKey = "confirm-result-pickup";

    // Match the exact notice including the attempt. A later assignment can return identical content.
    internal static string ResultText(CoordinationResultOutbox result, CoordinationArtifact artifact, string attempt) =>
        CoordinationResultNotice.Format(result, artifact) + "\n[Ledger result receipt " + attempt + "]";

    private async Task ConfirmResultsAsync(CoordinationResultOutbox[] pending, CancellationToken stop) {
        Defer(ResultPickupKey);
        foreach (var group in pending.GroupBy(r => r.ReturnTo.SessionId)) {
            if (!Guid.TryParse(group.Key, out _)) continue;
            var key = ResultPickupKey + ":" + group.Key;
            if (Deferred(key)) continue;
            try {
                var since = group.Min(r => r.SendingAtUtc!.Value);
                var turns = await _codex.ReadTurnsAsync(group.Key, since, stop).ConfigureAwait(false);
                var confirmed = false;
                foreach (var result in group) {
                    var attempt = result.AttemptId!;
                    try {
                        var artifact = await _ledger.DeliveryResultContentAsync(result.RequestId, stop).ConfigureAwait(false);
                        const string steer = "codex-steer-";
                        var expected = result.EvidenceRef?.StartsWith(steer, StringComparison.Ordinal) == true
                            ? result.EvidenceRef[steer.Length..] : null;
                        if (CodexRunner.WakePickupTurn(turns, ResultText(result, artifact, attempt), result.SendingAtUtc!.Value,
                            usingWriterClock: true, exactText: true, expectedTurnId: expected) is not { } turn) continue;
                        await _ledger.ResultReceiptAsync(result.RequestId, new(result.Generation,
                            new(attempt, "submitted", "codex-turn-" + turn)), stop).ConfigureAwait(false);
                        confirmed = true;
                    } catch (HttpRequestException error) {
                        Log("result-pickup-held", result.RequestId + " " + error.GetType().Name);
                    }
                }
                if (confirmed) Succeeded(key);
                else Backoff(key);
            } catch (Exception error) when (QuestionPickupReadUnavailable(error)) {
                Backoff(key);
                Log("result-pickup-read-held", group.Key + " " + error.GetType().Name);
            }
        }
    }
}
