using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Local, preview-first review. No supplied message or turn can stand in for native evidence.</summary>
internal static class ResultReviewCommand {
    internal const string Usage = "IntelligenceX.Ledger review-result inventory --config <agent.json>\n" +
        "       IntelligenceX.Ledger review-result pickup|pickup-local --config <agent.json> --request <id> [--apply <digest>]\n" +
        "       IntelligenceX.Ledger review-result close-paused --config <operator-client.json> --request <id> --review <reference> [--apply <digest>]";

    internal static async Task<int> RunAsync(string[] args) {
        var apply = args is [.., "--apply", _];
        var digest = apply ? args[^1] : null;
        var command = apply ? args[..^2] : args;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try {
            if (!apply && command is [_, "inventory", "--config", var settings])
                return await ResultInventory.ReadAsync(AgentHost.Load(settings), limit.Token);
            if (command is [_, "pickup" or "pickup-local", "--config", var agent, "--request", var id])
                return await PickupAsync(AgentHost.Load(agent), command[1], id, digest, limit.Token);
            if (command is [_, "close-paused", "--config", var config, "--request", var request, "--review", var review])
                return await CloseAsync(config, request, review, digest, limit.Token);
            Console.Error.WriteLine(Usage);
            return 2;
        } catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or JsonException or
            UnauthorizedAccessException or InvalidOperationException or TimeoutException or OperationCanceledException or
            System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException or ArgumentException) {
            Console.Error.WriteLine("Review unavailable or evidence changed. Check request status before retrying. " + e.GetType().Name);
            return 1;
        }
    }

    private static async Task<int> PickupAsync(AgentSettings settings, string action, string id, string? digest, CancellationToken token) {
        using var client = action == "pickup-local"
            ? await LocalCoordination.OpenExistingHostAsync(settings, token)
            : LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(settings.CoordinationConfig));
        if (client == null) return Held();
        var result = await client.ResultAsync(id, token);
        if (result.RequestId != id || result.ReturnTo.MachineId != settings.MachineId ||
            result.ReturnTo.Provider != "codex" || !Guid.TryParseExact(result.ReturnTo.SessionId, "D", out _) ||
            Evidence(result) == PickupEvidence.None || result.SendingAtUtc is not { } sent || result.AttemptId is not { } attempt)
            return Held();
        var artifact = await client.DeliveryResultContentAsync(id, token);
        var runner = new CodexRunner(settings.CodexExecutable, settings.CodexControlSocket);
        var turns = await runner.ReadTurnsAsync(result.ReturnTo.SessionId, sent, token);
        if (Match(result, artifact, turns) is not { } match) return Held();
        var turn = match.Turn;
        if (!match.AttemptVerified) {
            if (digest != null) return Held();
            Console.WriteLine(JsonSerializer.Serialize(new { action, id, attempt, turn, state = "pending",
                warning = "Untagged text cannot prove pickup. The original requester must check the answer." }));
            return 0;
        }
        // Historical review must never broaden the automatic receiving agent's feed.
        if (!await OfferedAsync(result, after => client.ResultsAsync(token, after))) return Held();
        if (!Approve(new { action, id, result.Generation, result.ResultRef, attempt, result.DeliveryHost,
            result.ReturnTo.SessionId, sent, turn, warning = "Recording a proven ask result also accepts and consumes it." }, digest)) return 0;
        var recorded = await client.ResultReceiptAsync(id, new(result.Generation, new(attempt, "submitted", "codex-turn-" + turn)), token);
        Console.WriteLine(JsonSerializer.Serialize(new { recorded.State, recorded.ConsumedAtUtc }));
        return recorded.State == "submitted" ? 0 : 1;
    }

    internal static async Task<bool> OfferedAsync(CoordinationResultOutbox result, Func<long, Task<CoordinationResultPage>> read) {
        long after = 0;
        while (true) {
            var page = await read(after);
            if (page.Items.Contains(result)) return true;
            if (page.NextOrder is not { } next || next <= after) return false;
            after = next;
        }
    }

    internal sealed record PickupMatch(string Turn, bool AttemptVerified);

    internal enum PickupEvidence { None, Legacy, Tagged }

    internal static PickupEvidence Evidence(CoordinationResultOutbox result) {
        if (result.State != "uncertain" || result.ConsumedAtUtc != null || result.SendingAtUtc == null ||
            result.AttemptId is not { } attempt) return PickupEvidence.None;
        var queued = result.EvidenceRef?.StartsWith("codex-queued-", StringComparison.Ordinal) == true;
        if (attempt.StartsWith("pickup-", StringComparison.Ordinal) && Guid.TryParseExact(attempt[7..], "N", out var tag) &&
            tag != Guid.Empty && (queued || CoordinationEngine.UnconfirmedCodexEvidence(result.EvidenceRef)))
            return PickupEvidence.Tagged;
        // Legacy untagged notices can only provide a manual preview of the first generation.
        return queued && result.Generation == 1 && attempt == "result-" + LocalFiles.Hash(result.RequestId, 1, null)[..32]
            ? PickupEvidence.Legacy : PickupEvidence.None;
    }

    internal static PickupMatch? Match(CoordinationResultOutbox result, CoordinationArtifact artifact, JsonElement turns) {
        var evidence = Evidence(result);
        if (evidence == PickupEvidence.None || result.SendingAtUtc is not { } sent ||
            result.ResultRef != artifact.ResultRef || result.AttemptId is not { } attempt ||
            turns.ValueKind != JsonValueKind.Array) return null;
        var tagged = evidence == PickupEvidence.Tagged;
        var expected = tagged ? AgentService.ResultText(result, artifact, attempt) : CoordinationResultNotice.Format(result, artifact);
        string? match = null;
        foreach (var turn in turns.EnumerateArray()) {
            if (!turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in items.EnumerateArray()) {
                if (!item.TryGetProperty("type", out var type) || type.GetString() != "userMessage" ||
                    !item.TryGetProperty("content", out var parts) || parts.ValueKind != JsonValueKind.Array ||
                    parts.GetArrayLength() != 1 || !parts[0].TryGetProperty("type", out var part) || part.GetString() != "text" ||
                    !parts[0].TryGetProperty("text", out var value) || value.GetString() != expected) continue;
                if (match != null || CodexRunner.Status(turn) != "completed" ||
                    !turn.TryGetProperty("startedAt", out var at) || !at.TryGetInt64(out var start) || start < sent.ToUnixTimeSeconds() ||
                    (!tagged && start == sent.ToUnixTimeSeconds()) ||
                    !turn.TryGetProperty("id", out var key) || !Guid.TryParseExact(key.GetString(), "D", out var native) ||
                    native == Guid.Empty) return null;
                match = key.GetString();
            }
        }
        return match == null ? null : new(match, tagged);
    }

    private static async Task<int> CloseAsync(string config, string id, string review, string? digest, CancellationToken token) {
        using var client = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(config));
        var view = await client.RequestAsync(id, token);
        if (view.Result is not { State: "uncertain", ConsumedAtUtc: null, AttemptId: { } attempt } result ||
            view.Retirement?.CompletedAtUtc == null || string.IsNullOrWhiteSpace(review)) return Held();
        var goal = await client.GoalAsync(view.Work.Request.GoalId, token);
        if (!goal.Paused || goal.Stopped || CoordinationEngine.PendingNativePickup(result)) return Held();
        var command = new PausedDisposition(goal.Id, goal.Revision, new(result.Generation, result.ResultRef, attempt, review));
        if (!Approve(new { action = "close-paused", id, result.ReturnTo.SessionId, command,
            warning = "The writer rechecks dependencies and open questions on apply and may refuse closure." }, digest)) return 0;
        var recorded = await client.ClosePausedUnverifiedAsync(id, command, token);
        Console.WriteLine(JsonSerializer.Serialize(new { recorded.State, recorded.ConsumedAtUtc }));
        return recorded is { State: "closed-unverified", ConsumedAtUtc: null } ? 0 : 1;
    }

    private static bool Approve(object plan, string? supplied) {
        var digest = LocalFiles.Hash(JsonSerializer.Serialize(plan));
        if (supplied == null) {
            Console.WriteLine(JsonSerializer.Serialize(new { plan, digest }));
            return false;
        }
        if (digest != supplied) throw new InvalidDataException("review-changed");
        return true;
    }

    private static int Held() {
        Console.Error.WriteLine("No eligible attempt with sufficient evidence. Leave the delivery pending.");
        return 1;
    }
}
