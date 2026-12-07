using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    private const string ConfirmQueuedQuestionsKey = "confirm-queued-questions";

    private async Task ConfirmQueuedQuestionsAsync(CancellationToken stop) {
        Defer(ConfirmQueuedQuestionsKey);
        List<CoordinationQuestionItem> pending;
        try {
            pending = await PageAsync(after => _ledger.CodexQuestionsAwaitingPickupAsync(after, stop),
                page => page.Items, page => page.NextOrder).ConfigureAwait(false);
        } catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) {
            // Older writers still accept the original question delivery receipt.
            return;
        }

        foreach (var group in pending.Where(item => item.ReturnTo.MachineId == _machineId && item.ReturnTo.Provider == "codex")
            .GroupBy(item => item.ReturnTo.SessionId)) {
            stop.ThrowIfCancellationRequested();
            if (!Guid.TryParse(group.Key, out var threadId)) continue;
            var candidates = group.Select(item => (Item: item, Text: QuestionDeliveryText(item),
                TurnId: CoordinationEngine.SteeredQuestionTurn(item.Question.Delivery))).ToArray();
            var expected = candidates.Where(candidate => candidate.TurnId is null).Select(candidate => candidate.Text)
                .ToHashSet(StringComparer.Ordinal);
            HashSet<string> queued = new(StringComparer.Ordinal);
            try {
                if (expected.Count != 0)
                    queued = await _codex.ReadQueuedInputsAsync(threadId, expected, stop).ConfigureAwait(false);
            } catch (Exception error) when (QuestionPickupReadUnavailable(error)) {
                Log("question-queue-read-held", group.Key + " " + error.GetType().Name);
            }
            foreach (var candidate in candidates.Where(candidate => candidate.TurnId is null && queued.Contains(candidate.Text)))
                await SaveQuestionPickupAsync(candidate.Item.Question, null, stop).ConfigureAwait(false);

            var withoutQueueMatch = candidates.Where(candidate => candidate.TurnId is not null || !queued.Contains(candidate.Text)).ToArray();
            if (withoutQueueMatch.Length == 0) continue;
            JsonElement turns;
            try {
                turns = await _codex.ReadTurnsAsync(group.Key, stop).ConfigureAwait(false);
            } catch (Exception error) when (QuestionPickupReadUnavailable(error)) {
                Log("question-turn-read-held", group.Key + " " + error.GetType().Name);
                continue;
            }
            foreach (var candidate in withoutQueueMatch) {
                var question = candidate.Item.Question;
                var sentAt = question.Delivery?.EvidenceRef == "delivery-unconfirmed" ? null : question.Delivery?.AtUtc;
                if (CodexRunner.WakePickupTurn(turns, candidate.Text, sentAt ?? question.AskedAtUtc,
                    usingWriterClock: sentAt is null, exactText: true, expectedTurnId: candidate.TurnId) is { } turn)
                    await SaveQuestionPickupAsync(question, turn, stop).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveQuestionPickupAsync(CoordinationQuestion question, string? turnId, CancellationToken stop) {
        if (question.Delivery is not { } delivery) return;
        try {
            await _ledger.QuestionPickupAsync(question.RequestId, question.Number, new(delivery.AttemptId, turnId), stop)
                .ConfigureAwait(false);
        } catch (CoordinationCommandRejectedException error) {
            // The question can change or close after this host's read. Keep reconciling the rest of the feed.
            Log("question-pickup-held", question.RequestId + "#" + question.Number + " " + error.ErrorCode);
        }
    }

    private static bool QuestionPickupReadUnavailable(Exception error) => error is IOException or TimeoutException or
        System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException;
}
