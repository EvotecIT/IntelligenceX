using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Sorts review comments by the severity their reviewer gave them. Only an explicit low label lets a merge go ahead
/// without a fix: Codex's P3, CodeRabbit's Minor, Trivial and Nitpick, or a comment that starts with "nit". A comment without
/// a label, or one that also names a higher severity, holds the merge.</summary>
internal static partial class ReviewSeverity {
    private static readonly string[] SeriousLabels = ["P0", "P1", "P2", "Critical", "Major", "Blocker"];
    private static readonly string[] LowLabels = ["P3", "Minor", "Trivial", "Nitpick"];

    /// <summary>Codex's badge, such as "P2 Badge", at the start of the comment.</summary>
    [GeneratedRegex(@"^\W*(P[0-3])\s+Badge\b")]
    private static partial Regex Badge();

    [GeneratedRegex(@"^\W*nit\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingNit();

    [GeneratedRegex(@"^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$")]
    private static partial Regex Decoration();

    /// <summary>The labels on a comment's first line: a Codex badge, or a CodeRabbit header such as "🟡 Minor · Quick win",
    /// where a label is a whole segment between separators. The same words inside a sentence are prose, not labels.</summary>
    private static string[] Labels(string line) => Badge().Match(line) is { Success: true } badge ? [badge.Groups[1].Value] :
        line.Split('|', '·').Select(part => Decoration().Replace(part, "")).Where(part => part.Length > 0).ToArray();

    internal static bool IsMinor(string body) {
        var first = body.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
        var labels = Labels(first);
        return !labels.Any(SeriousLabels.Contains) && (labels.Any(LowLabels.Contains) || LeadingNit().IsMatch(first));
    }

    /// <summary>Whether the writer may settle a thread itself: it is labelled minor and nobody has replied to it, since a reply
    /// can raise its severity or ask for a fix.</summary>
    internal static bool Settleable(FeedbackItem item) => !item.Clipped && item.Comments <= 1 && IsMinor(item.Body);

    /// <summary>Whether the pull request would be ready if its open comments, all of them minor, were settled.</summary>
    internal static bool OnlyMinorThreadsHold(PullRequestReadiness read) =>
        read.State == "open" && read.Draft == false && read.Checks == "green" && read.CheckCount > 0 && read.PendingCheckCount == 0 &&
        read.Mergeable == "mergeable" && !read.ReviewerPending && read.UnresolvedThreads > 0 &&
        read.Reasons.All(reason => reason == "unresolved-review-threads") &&
        read.Feedback.Length == read.UnresolvedThreads && read.Feedback.All(Settleable);

    /// <summary>One line for the follow-up list: the file and the comment's title, without the reviewer's labels.</summary>
    internal static string Summary(FeedbackItem item) {
        var title = item.Body.Split('\n').Select(line => line.Trim())
            .Skip(1).FirstOrDefault(line => line.Length > 0) ?? "";
        var text = item.Path + ": " + title;
        return text.Length > 200 ? text[..199] + "…" : text;
    }
}
