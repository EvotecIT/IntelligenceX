using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Catalog;

internal static class OwnerTopics {
    internal static string Revision(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, LedgerJson.Options))).ToLowerInvariant();

    internal static bool ValidId(string? value) => value is { Length: > 6 and <= 96 } &&
        value.StartsWith("topic:", StringComparison.Ordinal) &&
        value[6..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static bool Repo(string? value) => value?.Split('/') is [var owner, var name] &&
        WorkCatalogSettings.ValidName(owner) && WorkCatalogSettings.ValidName(name);

    internal static bool Terminal(OwnerCard card) => card.Status is "completed" or "retired";

    internal static bool Attention(OwnerCard card) =>
        card.Status == "waiting" && card.Kind is "question" or "decision" or "acceptance";

    private static bool Text(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        value == value.Trim() && !value.Any(char.IsControl);

    private static bool Link(string? url, bool pull) {
        if (!Text(url, 300) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" ||
            u.Host != "github.com" || !u.IsDefaultPort || u.UserInfo != "" || u.Query != "" || u.Fragment != "") return false;
        return url == "https://github.com" + u.AbsolutePath && u.AbsolutePath.Split('/') is ["", var owner, var name, var type, var number] &&
            Repo(owner + "/" + name) && (type == "pull" || !pull && type == "issues") &&
            !number.StartsWith('0') && number.All(char.IsAsciiDigit) && int.TryParse(number, out var n) && n > 0;
    }

    internal static OwnerCard? Update(TopicUpdate input, IReadOnlyDictionary<string, OwnerCard> cards, DateTimeOffset now) {
        var answers = input.Answers ?? [];
        var steps = input.Steps ?? [];
        var evidence = input.Evidence ?? [];
        var pulls = input.PullRequests ?? [];
        if (!ValidId(input.Id) ||
            !Repo(input.Repo) || !Text(input.Title, 160) || !Text(input.Reason, 400) ||
            input.Kind is not ("initiative" or "milestone" or "question" or "decision" or "acceptance" or "work") ||
            input.Status is not ("planned" or "active" or "waiting" or "paused" or "completed" or "retired") ||
            (input.NextAction != null || input.Status is "waiting" or "paused") && !Text(input.NextAction, 240) ||
            input.Url is not null && !Link(input.Url, false) || pulls.Length > 10 || pulls.Any(p => !Link(p, true)) ||
            new[] { input.GoalId, input.RequestId, input.SessionId }.Any(id => id != null && !Text(id, 128)) ||
            steps.Length > 32 || steps.Any(s => !Text(s, 160)) || steps.Distinct().Count() != steps.Length ||
            evidence.Length > steps.Length || evidence.Any(e => !Text(e, 240)) ||
            input.Status == "completed" && (steps.Length == 0 || evidence.Length != steps.Length) ||
            input.Kind == "question" && input.Status == "waiting" && answers.Length < 2 ||
            answers.Length > 0 && (input.Kind != "question" || input.Status != "waiting") ||
            answers.Length > 4 || answers.Distinct().Count() != answers.Length || answers.Any(a => !Text(a, 48)))
            throw new ArgumentException("Invalid checkpoint.");
        cards.TryGetValue(input.Id, out var previous);
        var revision = Revision(input);
        if (previous?.Revision == revision) return previous;
        if (previous?.Revision != input.ExpectedRevision || previous?.Answer != input.ConsumedAnswer ||
            previous != null && (previous.Repo != input.Repo || previous.Kind != input.Kind ||
                previous.Url != null && previous.Url != input.Url ||
                previous.ParentId != input.ParentId || Terminal(previous) || !evidence.Take(previous.CompletedSteps).SequenceEqual(previous.Evidence) ||
                !steps.Take(previous.TotalSteps).SequenceEqual(previous.Steps)) ||
            input.ParentId != null && (!ValidId(input.ParentId) || !cards.TryGetValue(input.ParentId, out var parent) || Terminal(parent)) ||
            input.Status is "completed" or "retired" && cards.Values.Any(c => c.ParentId == input.Id && !Terminal(c)) ||
            input.Url != null && cards.Values.Any(c => ValidId(c.Id) && c.Id != input.Id && !Terminal(c) &&
                string.Equals(c.Url, input.Url, StringComparison.OrdinalIgnoreCase))) return null;
        var card = new OwnerCard(input.Id, revision, input.Title, input.Repo, input.Kind, input.Status, input.Reason,
            input.Url, now, input.ParentId, input.NextAction, evidence.Length, steps.Length) {
            Answers = answers, SessionId = input.SessionId, GoalId = input.GoalId, RequestId = input.RequestId,
            PullRequests = pulls, Steps = steps, Evidence = evidence
        };
        if (input.AutoClose is { } policy && !TopicReconciliation.Qualified(card, policy, cards.Values))
            throw new ArgumentException("Only a final internal deployment step can opt in to automatic completion.");
        return card;
    }

    internal static OwnerCard Current(OwnerCard card, DateTimeOffset now) =>
        card.Receipt == "snoozed" && card.SnoozeUntilUtc <= now ?
            card with { Receipt = null, SnoozeUntilUtc = null, ReceivedAtUtc = null } : card;

    internal static OwnerCard? Respond(OwnerCard card, OwnerReceipt request, DateTimeOffset now) {
        if (request.Id != card.Id || request.Revision != card.Revision || !Attention(card)) return null;
        if (!Text(request.Device, 96) || request.Action is not ("displayed" or "acknowledged" or "snoozed" or "answer") ||
            (request.Action == "answer") != (request.Answer != null) ||
            request.Answer != null && !card.Answers.Contains(request.Answer) ||
            (request.Action == "snoozed") != request.SnoozeUntilUtc.HasValue ||
            request.SnoozeUntilUtc is { } until && (until <= now || until > now.AddDays(7)))
            throw new ArgumentException("Invalid receipt.");
        card = Current(card, now);
        var action = request.Action == "answer" ? "answered" : request.Action;
        if (card.Receipt == action && card.Answer == request.Answer && card.SnoozeUntilUtc == request.SnoozeUntilUtc ||
            action == "displayed" && card.Receipt != null) return card;
        if (card.Answer != null || card.Receipt == "acknowledged" && action == "snoozed") return null;
        return card with { Receipt = action, Answer = request.Answer, SnoozeUntilUtc = request.SnoozeUntilUtc, ReceivedAtUtc = now };
    }
}
