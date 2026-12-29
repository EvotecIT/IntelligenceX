using System.Net;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Compare the two receiving feeds without importing active requests or reading result bodies.</summary>
internal static class ResultInventory {
    internal sealed record Finding(string Id, long Generation, string Project, string State, string? Evidence,
        string Destination, string? Comparison, string Next);

    internal static async Task<int> ReadAsync(AgentSettings settings, CancellationToken token) {
        using var shared = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(settings.CoordinationConfig));
        var findings = new List<Finding>();
        var localState = "absent";
        try {
            using var local = await LocalCoordination.OpenExistingHostAsync(settings, token);
            if (local != null) {
                await Collect(settings.MachineId, local, shared, findings, token);
                localState = "read";
            }
        } catch (Exception e) when (Unavailable(e) && !token.IsCancellationRequested) { localState = "incomplete"; }
        var sharedState = "read";
        try { await Collect(settings.MachineId, shared, null, findings, token); }
        catch (Exception e) when (Unavailable(e) && !token.IsCancellationRequested) { sharedState = "incomplete"; }
        var complete = localState != "incomplete" && sharedState == "read" && findings.All(f => f.Comparison != "unavailable");
        Console.WriteLine(JsonSerializer.Serialize(new { scope = "eligible-receiving-feeds", localState, sharedState, complete, findings }, LedgerJson.Options));
        return complete ? 0 : 1;
    }

    private static bool Unavailable(Exception error) => error is IOException or InvalidDataException or HttpRequestException
        or JsonException or UnauthorizedAccessException or OperationCanceledException or TimeoutException;

    private static async Task Collect(string machine, LedgerReadClient client, LedgerReadClient? compare, List<Finding> findings,
        CancellationToken token) {
        long cursor = 0;
        while (true) {
            var page = await client.ResultsAsync(token, cursor);
            foreach (var result in page.Items) {
                if (result.ReturnTo.MachineId != machine) continue;
                var comparison = compare is null ? null : await Compare(compare, result, token);
                var next = comparison is "conflict" or "unavailable" ? "verify-both-stores" :
                    result.State == "held" ? "inspect-destination-hold" :
                    result.State == "intent" ? "await-destination" :
                    result.State == "submitted" ? "verify-consumption" :
                    NextReview(result, compare != null);
                findings.Add(new(result.RequestId, result.Generation, result.Candidate.Project, result.State,
                    result.EvidenceRef, result.ReturnTo.MachineId, comparison, next));
            }
            if (page.NextOrder is not { } nextOrder) break;
            if (nextOrder <= cursor) throw new InvalidDataException("result-cursor-stalled");
            cursor = nextOrder;
        }
    }

    internal static string NextReview(CoordinationResultOutbox result, bool local) {
        if (result.EvidenceRef is "recipient-archived" or "codex-thread-archived") return "check-superseding-work";
        if (result.State != "uncertain") return "check-delivery-state";
        if (result.ReturnTo.Provider == "claude") return "verify-hook-turn";
        if (result.ReturnTo.Provider == "codex" && Guid.TryParseExact(result.ReturnTo.SessionId, "D", out var session) &&
            session != Guid.Empty) {
            switch (ResultReviewCommand.Evidence(result)) {
                case ResultReviewCommand.PickupEvidence.Tagged: return local ? "preview-pickup-local" : "preview-pickup";
                case ResultReviewCommand.PickupEvidence.Legacy: return local ? "manual-preview-local" : "manual-preview";
            }
        }
        return "review-original-attempt-without-resend";
    }

    private static async Task<string> Compare(LedgerReadClient shared, CoordinationResultOutbox result, CancellationToken token) {
        try {
            var central = (await shared.RequestAsync(result.RequestId, token)).Result;
            return central == result ? "matching" : "conflict";
        } catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { return "missing-or-hidden"; }
        catch (Exception e) when (Unavailable(e) && !token.IsCancellationRequested) { return "unavailable"; }
    }
}
