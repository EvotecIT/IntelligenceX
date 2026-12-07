using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

internal sealed record PrWatchMergeCommand(string Id, string Repo, int Number, string HeadCommit, string BaseCommit);

public sealed partial class CoordinationEngine {
    private static bool CommitSha(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);
    private static bool WatchReady(PullRequestReadiness read) =>
        read.State == "open" && read.Draft != true && read.Checks == "green" &&
        read.UnresolvedThreads == 0 && read.Mergeable == "mergeable" && read.Verdict == "ready";

    private PrWatchMerge ObservedMerge(PrWatchMerge merge, PullRequestReadiness read) {
        if (merge.State is "merged" or "rejected" or "base-changed") return merge;
        if (read.State == "merged" && merge.HeadCommit == read.HeadSha)
            return merge with { State = "merged", MergeCommit = read.MergeCommit };
        if (merge.State == "sending" && now - merge.StartedAtUtc > TimeSpan.FromMinutes(5))
            return merge with { State = "uncertain" };
        if (merge.State == "preflight-unavailable" && read.BaseSha != merge.BaseCommit)
            return merge with { State = "base-changed" };
        if (merge.State is "waiting" or "head-changed")
            return merge with { State = read.HeadSha == merge.HeadCommit ? "waiting" : "head-changed" };
        return merge;
    }

    internal bool HasMergeWatch(string repo, int number) => state.PrWatches.Values.Any(entry =>
        entry.View.State == "watching" && entry.Request.Action == "merge" &&
        entry.View.Merge?.State is "waiting" or "head-changed" or "preflight-unavailable" &&
        entry.View.Number == number && entry.View.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase));

    internal PrWatchReview? ReviewForMerge(PullRequestReadiness read) {
        var project = state.PrWatches.Values.FirstOrDefault(entry => entry.View.Number == read.Pr &&
            entry.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase) && entry.Request.ExpectedHead == read.HeadSha)?.Request.Project;
        if (project is null || read.HeadSha is null || read.BaseSha is null) return null;
        var reviews = FindReviews(project, read.Repo, read.Pr, read.HeadSha, read.BaseSha);
        return reviews.Length == 1 ? reviews[0] : null;
    }

    internal PrWatchMergeCommand? ClaimPullRequestMerge(PullRequestReadiness read, DateTimeOffset startedAtUtc, string? approvedReviewRef = null) {
        if (!WatchReady(read) || read.CheckCount <= 0 || !read.RecheckedAfterObservedHead || read.ChecksHeadSha is not null || read.MergeState != "clean" ||
            read.Reasons.Contains("base-changed-during-read") || !CommitSha(read.HeadSha) || !CommitSha(read.BaseSha) ||
            now - read.CheckedAtUtc > TimeSpan.FromSeconds(15)) return null;
        var matching = state.PrWatches.Values.Where(entry => entry.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase) &&
            entry.View.Number == read.Pr && entry.Request.ExpectedHead == read.HeadSha).ToArray();
        if (matching.Any(entry => entry.View.Merge?.State is "sending" or "uncertain" or "merged")) return null;
        var entry = matching.FirstOrDefault(watch => watch.View.State == "watching" && watch.View.CreatedAtUtc <= startedAtUtc &&
            (watch.View.Merge?.State == "waiting" ||
                watch.View.Merge is { State: "preflight-unavailable" } retry && retry.BaseCommit == read.BaseSha) &&
            configuredPrincipals?.Any(principal => principal.Id == watch.Owner && principal.Role == "operator" &&
                principal.MachineId == watch.Machine) == true);
        if (entry is null || !state.Policy.Enabled) return null;
        var reviews = FindReviews(entry.Request.Project, read.Repo, read.Pr, read.HeadSha!, read.BaseSha!);
        if (reviews.Length > 1 || state.PrReviews.Values.Any(possible =>
                SameReviewCandidate(possible, read.HeadSha!, read.BaseSha!) && ReviewTarget(possible) is null &&
                !reviews.Any(match => match.RequestId == possible.RequestId))) return null;
        var review = reviews.SingleOrDefault();
        if (entry.MergeReviewRef is { } previousApproval && review?.ResultRef != previousApproval) return null;
        if (review is not null && (review.State != "succeeded" || review.ResultRef is null || review.ResultRef != approvedReviewRef)) return null;
        if (review is null && state.PrWatches.Values.Any(watch => watch.Request.Action == "review" &&
            watch.View.State == "watching" && watch.View.Number == read.Pr &&
            watch.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase))) return null;
        var merge = new PrWatchMerge("sending", read.HeadSha!, read.BaseSha, now);
        state.PrWatches[entry.View.Id] = entry with { View = entry.View with { Merge = merge }, MergeReviewRef = review?.ResultRef };
        Note(entry.View.Id, "pr-merge-sending", entry.Owner, 0);
        return new(entry.View.Id, entry.View.Repo, entry.View.Number, merge.HeadCommit, read.BaseSha!);
    }

    internal bool FinishPullRequestMerge(PrWatchMergeCommand command, string outcome, string? mergeCommit) {
        if (!state.PrWatches.TryGetValue(command.Id, out var entry) || entry.View.Merge is not { State: "sending" } pending ||
            pending.HeadCommit != command.HeadCommit || pending.BaseCommit != command.BaseCommit) return false;
        var merge = pending with { State = outcome, MergeCommit = mergeCommit };
        state.PrWatches[command.Id] = entry with { View = entry.View with { Merge = merge } };
        Note(command.Id, "pr-merge-" + outcome, entry.Owner, 0);
        return true;
    }
}
