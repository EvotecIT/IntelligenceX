using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Sorts review comments by the severity their reviewer gave them. Only an explicit low label lets a merge go ahead
/// without a fix: Codex's P3, CodeRabbit's Minor, Trivial and Nitpick, or a comment that starts with "nit". A comment without
/// a label, or one that also names a higher severity, holds the merge.</summary>
internal static partial class ReviewSeverity {
    /// <summary>The labels sit at the start of a comment; further down, the same words are ordinary prose.</summary>
    private const int LabelArea = 300;

    [GeneratedRegex(@"\bP[0-2]\b|\b(Critical|Major|Blocker)\b")]
    private static partial Regex Serious();

    [GeneratedRegex(@"\bP3\b|\b(Minor|Trivial|Nitpick)\b")]
    private static partial Regex Low();

    [GeneratedRegex(@"^\W*nit\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingNit();

    internal static bool IsMinor(string body) {
        var head = body.Length > LabelArea ? body[..LabelArea] : body;
        return !Serious().IsMatch(head) && (Low().IsMatch(head) || LeadingNit().IsMatch(head));
    }

    /// <summary>Whether the pull request would be ready if its open comments, all of them minor, were settled.</summary>
    internal static bool OnlyMinorThreadsHold(PullRequestReadiness read) =>
        read.State == "open" && read.Draft == false && read.Checks == "green" && read.CheckCount > 0 && read.PendingCheckCount == 0 &&
        read.Mergeable == "mergeable" && !read.ReviewerPending && read.UnresolvedThreads > 0 &&
        read.Reasons.All(reason => reason == "unresolved-review-threads") &&
        read.Feedback.Length == read.UnresolvedThreads && read.Feedback.All(item => !item.Clipped && IsMinor(item.Body));

    /// <summary>One line for the follow-up list: the file and the comment's title, without the reviewer's labels.</summary>
    internal static string Summary(FeedbackItem item) {
        var title = item.Body.Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0 && !line.Contains('·') && !line.Contains("Badge", StringComparison.Ordinal)) ?? "";
        var text = item.Path + ": " + title;
        return text.Length > 200 ? text[..199] + "…" : text;
    }
}
