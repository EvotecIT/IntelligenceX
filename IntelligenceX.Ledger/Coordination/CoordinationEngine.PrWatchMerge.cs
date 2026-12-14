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
        if (merge.State == "preflight-unavailable")
            return merge with { ReadySince = read.HeadSha == merge.HeadCommit && QuietReady(read) ? merge.ReadySince ?? read.CheckedAtUtc : null };
        if (merge.State is "waiting" or "head-changed")
            return read.HeadSha == merge.HeadCommit
                ? merge with { State = "waiting", ReadySince = QuietReady(read) ? merge.ReadySince ?? read.CheckedAtUtc : null }
                : merge with { State = "head-changed", ReadySince = null };
        return merge;
    }

    internal bool HasMergeWatch(string repo, int number, string? head = null) => state.PrWatches.Values.Any(entry =>
        entry.View.State == "watching" && entry.Request.Action == "merge" &&
        entry.View.Merge?.State is "waiting" or "head-changed" or "preflight-unavailable" && (head is null || entry.Request.ExpectedHead == head) &&
        entry.View.Number == number && entry.View.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase) &&
        MayMerge(entry.Owner, entry.Machine, entry.Request.Project));

    /// <summary>The quiet period counts only from a read with at least one reported check.</summary>
    private static bool QuietReady(PullRequestReadiness read) => WatchReady(read) && read.CheckCount > 0;

    /// <summary>Whether the watch's owner may still have the writer merge for its project, with the project grants it has now:
    /// live policy projects and repository mappings, as when it signs in.</summary>
    private bool MayMerge(string owner, string machine, string project) => state.Policy.Enabled &&
        configuredPrincipals?.Any(principal => principal.Id == owner && principal.MachineId == machine &&
            (principal.Role == "operator" || principal.Role == "client" && (principal.WithProjectPolicy(state.Policy) with {
                RepositoryAliases = RepositoryAliases ?? principal.RepositoryAliases,
                ExplicitRepositoryProjects = ExplicitRepositoryProjects ?? principal.ExplicitRepositoryProjects,
                RepositoryCatalogAvailable = RepositoryCatalogAvailable
            }).AllowsProject(project))) == true;

    /// <summary>Records minor review comments the writer settled for a merge watch, so its owner can follow them up.</summary>
    internal bool NoteFollowUps(string repo, int number, string head, string[] items) {
        var noted = false;
        foreach (var entry in state.PrWatches.Values.Where(entry => entry.Request.Action == "merge" && entry.View.State == "watching" &&
            entry.Request.ExpectedHead == head && entry.View.Number == number &&
            entry.View.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase) && entry.View.Merge is not null).ToArray()) {
            var merge = entry.View.Merge!;
            state.PrWatches[entry.View.Id] = entry with { View = entry.View with {
                Merge = merge with { FollowUps = (merge.FollowUps ?? []).Concat(items).Distinct(StringComparer.Ordinal).ToArray() } } };
            Note(entry.View.Id, "pr-merge-follow-ups", entry.Owner, 0);
            noted = true;
        }
        return noted;
    }

    internal PrWatchReview? ReviewForMerge(PullRequestReadiness read) {
        var project = state.PrWatches.Values.FirstOrDefault(entry => entry.View.Number == read.Pr &&
            entry.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase) && entry.Request.ExpectedHead == read.HeadSha)?.Request.Project;
        if (project is null || read.HeadSha is null || read.BaseSha is null) return null;
        var reviews = FindReviews(project, read.Repo, read.Pr, read.HeadSha, read.BaseSha);
        return reviews.Length == 1 ? reviews[0] : null;
    }

    /// <summary>Claims the merge of a ready candidate. A waiting watch merges only once the candidate has stayed ready for
    /// <paramref name="settle"/>, so reviews that arrive soon after the checks still count.</summary>
    internal PrWatchMergeCommand? ClaimPullRequestMerge(PullRequestReadiness read, DateTimeOffset startedAtUtc, string? approvedReviewRef = null,
        TimeSpan settle = default) {
        if (!WatchReady(read) || read.CheckCount <= 0 || !read.RecheckedAfterObservedHead || read.ChecksHeadSha is not null || read.MergeState != "clean" ||
            read.Reasons.Contains("base-changed-during-read") || !CommitSha(read.HeadSha) || !CommitSha(read.BaseSha) ||
            now - read.CheckedAtUtc > TimeSpan.FromSeconds(15)) return null;
        var matching = state.PrWatches.Values.Where(entry => entry.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase) &&
            entry.View.Number == read.Pr && entry.Request.ExpectedHead == read.HeadSha).ToArray();
        if (matching.Any(entry => entry.View.Merge?.State is "sending" or "uncertain" or "merged")) return null;
        var entry = matching.FirstOrDefault(watch => watch.View.State == "watching" && watch.View.CreatedAtUtc <= startedAtUtc &&
            (watch.View.Merge is { State: "waiting" } || watch.View.Merge is { State: "preflight-unavailable" } retry && retry.BaseCommit == read.BaseSha) &&
            (settle <= TimeSpan.Zero || watch.View.Merge.ReadySince is { } since && read.CheckedAtUtc - since >= settle) &&
            MayMerge(watch.Owner, watch.Machine, watch.Request.Project));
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
        var merge = entry.View.Merge! with { State = "sending", HeadCommit = read.HeadSha!, BaseCommit = read.BaseSha, StartedAtUtc = now };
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
