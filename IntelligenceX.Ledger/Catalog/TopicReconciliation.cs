using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Catalog;

internal sealed record TopicCandidate(OwnerCard Card, TopicAutoClose Policy);
internal sealed record TopicProof(string Revision, string MergeSha, long? DeploymentId, DateTimeOffset CheckedAt,
    DateTimeOffset? StatusAt = null);

internal static class TopicReconciliation {
    internal const string Writer = "ledger-writer";
    internal static bool FreshStatus(DateTimeOffset confirmed, DateTimeOffset now) =>
        confirmed <= now && now - confirmed <= TimeSpan.FromDays(1);
    internal static bool Sha(string? sha) => sha is { Length: 40 } && sha.All(char.IsAsciiHexDigitLower) && sha.Any(c => c != '0');

    internal static bool SamePull(string pull, string? other) =>
        other != null && (string.Equals(pull, other, StringComparison.OrdinalIgnoreCase) ||
            PullRequestCatalog.TryParse(pull, out var repo, out var number) &&
            PullRequestCatalog.TryParse(other, out var linkedRepo, out var linkedNumber) &&
            number == linkedNumber && repo.Equals(linkedRepo, StringComparison.OrdinalIgnoreCase));

    internal static bool Qualified(OwnerCard card, TopicAutoClose policy, IEnumerable<OwnerCard> cards) {
        if (card is not { Kind: "work", Status: "active", Url: null, NextAction: null, ParentId: null,
                GoalId: null, RequestId: null, Receipt: null, Answer: null, Answers.Length: 0, PullRequests: [var pull] } ||
            !OwnerTopics.ValidId(card.Id) || !OwnerTopics.Repo(card.Repo) || card.TotalSteps != card.CompletedSteps + 1 ||
            card.Steps.Length != card.TotalSteps || card.Evidence.Length != card.CompletedSteps ||
            !PullRequestCatalog.TryParse(pull, out var repo, out _) || !repo.Equals(card.Repo, StringComparison.OrdinalIgnoreCase) ||
            !Sha(policy.HeadSha) || policy.Environment is not { Length: > 0 and <= 48 } env ||
            !WorkCatalogSettings.ValidName(env) || env.Equals(Writer, StringComparison.OrdinalIgnoreCase) &&
                (env != Writer || !repo.Equals("EvotecIT/IntelligenceX", StringComparison.OrdinalIgnoreCase))) return false;
        return !cards.Any(other => other.Id != card.Id && !OwnerTopics.Terminal(other) &&
            (other.ParentId == card.Id || other.PullRequests.Any(link => SamePull(pull, link)) ||
                SamePull(pull, other.Url)));
    }

    internal static OwnerCard? Complete(TopicCandidate candidate, TopicProof proof, IReadOnlyDictionary<string, OwnerCard> cards,
        DateTimeOffset now) {
        var policy = candidate.Policy;
        if (!cards.TryGetValue(candidate.Card.Id, out var card) || card.Revision != candidate.Card.Revision ||
            proof.Revision != card.Revision ||
            !Qualified(card, policy, cards.Values) || !Sha(proof.MergeSha) ||
            proof.CheckedAt > now || now - proof.CheckedAt > TimeSpan.FromMinutes(1) ||
            (policy.Environment == Writer ? proof.DeploymentId != null || proof.StatusAt != null :
                proof.DeploymentId is not > 0 || proof.StatusAt is not { } status || !FreshStatus(status, now))) return null;
        var target = proof.DeploymentId is { } id ? $"{policy.Environment} deployment {id}" : Writer;
        var evidence = $"Head {policy.HeadSha} merged as {proof.MergeSha}. Verified {target}.";
        return OwnerTopics.Update(new(card.Id, card.Revision, card.Repo, card.Title, card.Kind, "completed",
            "Verified pull request merge and deployment.", SessionId: card.SessionId, PullRequests: card.PullRequests,
            Steps: card.Steps, Evidence: [.. card.Evidence, evidence]), cards, now);
    }
}
