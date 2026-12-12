using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

internal sealed partial class PullRequestReadinessService {
    internal PullRequestFeedback FeedbackPages { get; } = new();

    private static FeedbackItem ToFeedback(GitHubPullRequestReadiness.Feedback item) {
        const int limit = 4096;
        static string Clip(string value) => value.Length <= limit ? value :
            value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];
        return new(item.Id, item.Path, Clip(item.Body), item.Outdated, item.Comments, Clip(item.Latest),
            item.Body.Length > limit || item.Latest.Length > limit,
            LedgerScope.Id(item.Id, item.Path, item.Body, item.Outdated.ToString(), item.Comments.ToString(), item.Latest));
    }
}

// Store only fingerprints. A restart or eviction forces a complete inventory instead of losing feedback.
internal sealed class PullRequestFeedback {
    private const int PageSize = 5;
    private readonly Dictionary<string, Dictionary<string, string>> _history = new();
    private readonly Queue<string> _order = new();

    internal FeedbackPage Read(PullRequestReadiness read, string? since, string? revision, int offset) {
        FeedbackPage Restart(string reason) => new(reason, null, read.HeadSha, [], [], null, true);
        if (!read.RecheckedAfterObservedHead || read.HeadSha is null || read.Reasons.Contains("base-changed-during-read") ||
            read.Feedback.Length != read.UnresolvedThreads || read.UnresolvedThreadIds.Length != read.UnresolvedThreads ||
            read.Feedback.Any(f => string.IsNullOrEmpty(f.Id)) ||
            read.Feedback.Select(f => f.Id).Distinct(StringComparer.Ordinal).Count() != read.Feedback.Length)
            return Restart("incomplete");
        var items = read.Feedback.OrderBy(f => f.Id, StringComparer.Ordinal).ToArray();
        var scope = read.Repo + "#" + read.Pr + "/";
        var version = LedgerScope.Id(scope, read.HeadSha, string.Join(",", items.Select(f => f.Version)));
        if (offset < 0 || (offset > 0 && revision != version)) return Restart("restart");
        Dictionary<string, string>? previous;
        lock (_history) {
            _history.TryGetValue(scope + since, out previous);
            var key = scope + version;
            if (!_history.ContainsKey(key)) {
                if (_order.Count >= 128) _history.Remove(_order.Dequeue());
                _history.Add(key, items.ToDictionary(i => i.Id, i => i.Version));
                _order.Enqueue(key);
            }
        }
        if (previous is null && !string.IsNullOrEmpty(since)) return Restart("baseline-expired");
        var changed = items.Where(i => previous?.GetValueOrDefault(i.Id) != i.Version).ToArray();
        var removed = previous?.Keys.Except(items.Select(i => i.Id)).Order(StringComparer.Ordinal).ToArray() ?? [];
        var count = changed.Length + removed.Length;
        if (offset > count) return Restart("restart");
        var page = changed.Skip(offset).Take(PageSize).ToArray();
        return new("observed", version, read.HeadSha, page,
            removed.Skip(Math.Max(0, offset - changed.Length)).Take(PageSize - page.Length).ToArray(),
            offset + PageSize < count ? offset + PageSize : null, previous is null);
    }
}
