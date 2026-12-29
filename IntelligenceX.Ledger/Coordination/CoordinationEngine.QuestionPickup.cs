using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private const string CodexQuestionTurnPrefix = "codex-turn-";
    internal Dictionary<string, CoordinationQuestion> QuestionPickupChanges { get; } = new(StringComparer.Ordinal);

    private CoordinationQuestion WithPickup(CoordinationQuestion question, CoordinationQuestionPickup pickup) {
        question = question with { Pickup = pickup };
        QuestionPickupChanges[QuestionKey(question.RequestId, question.Number)] = question;
        return question;
    }

    internal CoordinationQuestionPage CodexQuestionsAwaitingPickup(CoordinationPrincipal caller, long afterOrder) {
        Require(caller is { Role: "host", MachineId.Length: > 0 }, "questions-role-denied");
        var items = new List<CoordinationQuestionItem>();
        var recentAnswer = now.AddMinutes(-state.Policy.Ask.DeliveryUnconfirmedMinutes);
        foreach (var question in state.Questions.Values.Where(q => q.Order > afterOrder).OrderBy(q => q.Order)) {
            if (!state.Work.TryGetValue(question.RequestId, out var work) ||
                !(question.Kind == "notice" || question.State == "asked" && work.State == "question" || question.AnsweredAtUtc >= recentAnswer) ||
                work.Request.ReturnTo is not { } target || !OwnsCodexQuestion(question, work, caller) ||
                !AwaitingCodexQuestionPickup(question)) continue;
            items.Add(new(question, "question", target, work.Machine, work.Provider));
            if (items.Count > 16) break;
        }
        return new(items.Take(16).ToArray(), items.Count > 16 ? items[15].Question.Order : null);
    }

    internal CoordinationQuestion RecordQuestionPickup(string id, int number, CoordinationQuestionPickupCommand command,
        CoordinationPrincipal caller) {
        var key = QuestionKey(id, number);
        Require(state.Work.TryGetValue(id, out var work) && state.Questions.TryGetValue(key, out var found) &&
            OwnsCodexQuestion(found, work, caller), "question-pickup-owner-conflict");
        var question = state.Questions[key];
        Require(question.Delivery?.AttemptId == command.AttemptId && Id(command.AttemptId), "delivery-attempt-conflict");
        var observedAt = command.ObservedAtUtc ?? now;
        Require((command.TurnId is null || Id(command.TurnId)) && observedAt <= now.AddMinutes(5), "invalid-question-pickup");
        if (SteeredQuestionTurn(question.Delivery) is { } steeredTurn)
            Require(command.TurnId == steeredTurn, "question-pickup-conflict");
        var previous = question.Pickup;
        if (previous is { } known) {
            if (known.TurnId is not null && (command.TurnId is null || known.TurnId == command.TurnId) ||
                command.TurnId is null && known.ObservedAtUtc >= observedAt) return question;
            Require(known.TurnId is null, "question-pickup-conflict");
        }
        Require(AwaitingCodexQuestionPickup(question), "delivery-needs-reconciliation");
        var pickup = new CoordinationQuestionPickup(command.TurnId is null ? "queued" : "turn-observed", observedAt, command.TurnId);
        // Persist observed turns in the durable notice for readers that omit the pickup projection.
        if (question.Kind == "notice" && command.TurnId is { } turn)
            question = question with { Delivery = question.Delivery! with { Stage = "submitted", EvidenceRef = CodexQuestionTurnPrefix + turn } };
        question = WithPickup(question, pickup);
        state.Questions[key] = question;
        if (pickup.State != previous?.State)
            Note(id, "question-" + pickup.State, caller.Id, question.Generation, key);
        return question;
    }

    private static bool OwnsCodexQuestion(CoordinationQuestion question, CoordinationWork work, CoordinationPrincipal caller) =>
        caller.Role == "host" && (question.Kind == "question" && question.Generation == work.Generation ||
            question.Kind == "notice" && question.Generation <= work.Generation) &&
        work.Request.ReturnTo is { Provider: "codex" } target && target.MachineId == caller.MachineId &&
        question.Delivery?.Host == caller.Id;

    internal static CoordinationQuestion ProjectQuestionPickup(CoordinationQuestion question, CoordinationWork? work) =>
        question.Pickup is null && question.Kind == "question" && work?.Request.ReturnTo?.Provider == "codex" &&
        CodexQuestionTurn(question.Delivery, CodexQuestionTurnPrefix) is { } turn
            ? question with { Pickup = new("turn-observed", null, turn) } : question;

    internal static string? SteeredQuestionTurn(CoordinationDelivery? delivery) => CodexQuestionTurn(delivery, "codex-steer-");

    private static string? CodexQuestionTurn(CoordinationDelivery? delivery, string prefix) =>
        delivery is { Stage: "submitted", EvidenceRef: { } reference } &&
        reference.StartsWith(prefix, StringComparison.Ordinal) && Id(reference[prefix.Length..])
            ? reference[prefix.Length..] : null;

    private static bool AwaitingCodexQuestionPickup(CoordinationQuestion question) =>
        question.Pickup?.TurnId is null && (question.Delivery is { Stage: "uncertain" } ||
            question.Delivery is { Stage: "submitted", EvidenceRef: "codex-queued-resumed" or "codex-queued-in-app" } ||
            SteeredQuestionTurn(question.Delivery) is not null);
}
