using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Catalog;

internal static class OwnerDiscussions {
    // The second colon reserves this writer-owned namespace outside ordinary topic updates.
    internal const string Prefix = "topic:discussion:";
    internal static string CardId(string id) => Prefix + OwnerTopics.Revision(id);

    internal static OwnerCard? Card(DiscussionView discussion, DateTimeOffset now) {
        if (discussion.State != "needs-owner" || discussion.ExpiresAtUtc <= now) return null;
        // Only the public topic and project belong here. Never forward the transcript, terms or votes.
        return new(CardId(discussion.Id), discussion.Revision, discussion.Topic, discussion.Project,
            "question", "waiting", "The participants need your direction.", null, discussion.UpdatedAtUtc,
            null, "Choose how to proceed. This does not approve any proposal.", 0, 0) {
            Answers = ["Continue separately", "Pause work"]
        };
    }
}
