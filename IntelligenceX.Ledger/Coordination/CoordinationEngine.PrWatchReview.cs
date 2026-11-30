using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private PrWatchReview ReviewOutcome(PrWatchReview review) => state.Work.TryGetValue(review.RequestId, out var work)
        ? review with { State = work.State, ResultRef = work.ResultRef }
        : review;

    internal PrWatchReview? PullRequestReviewStatus(string project, string repo, int number, string head, string baseCommit,
        CoordinationPrincipal caller) {
        Require(caller.Role == "operator" || caller.Projects.Contains(project, StringComparer.Ordinal), "project-not-authorized");
        return FindReview(project, repo, number, head, baseCommit);
    }

    private static string ReviewId(string project, string repo, int number, string head, string baseCommit) =>
        "pr-review-" + LedgerScope.Id(project, repo.ToLowerInvariant(), number.ToString(), head.ToLowerInvariant(), baseCommit.ToLowerInvariant());

    private PrWatchReview? FindReview(string project, string repo, int number, string head, string baseCommit) =>
        state.PrReviews.TryGetValue(ReviewId(project, repo, number, head, baseCommit), out var review) ? ReviewOutcome(review) : null;

    private (PrWatchReview? Review, string? Hold) ObserveReview(PrWatchEntry entry, PullRequestReadiness read,
        bool ready, string head, string baseCommit) {
        if (entry.Request.Action != "review") return (null, null);
        var request = entry.Request;
        if (FindReview(request.Project, request.Repo, request.Number, head, baseCommit) is { } previous)
            return (previous, null);
        if (!ready) return (null, null);
        if (!request.Repo.Equals(read.HeadRepository, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(read.HeadBranch))
            return (null, "review-source-unavailable");
        var principal = configuredPrincipals?.FirstOrDefault(candidate => candidate.Id == entry.Owner &&
            candidate.Role == "client" && candidate.MachineId == entry.Machine);
        if (principal is null || !principal.Projects.Contains(request.Project) && !state.Policy.Projects.Contains(request.Project))
            return (null, "project-not-authorized");
        var caller = principal with { Projects = principal.Projects.Union(state.Policy.Projects, StringComparer.Ordinal).ToArray() };
        var id = ReviewId(request.Project, request.Repo, request.Number, head, baseCommit);
        var name = request.Repo + "#" + request.Number;
        var task = "Review " + name + " at head " + head + " against base commit " + baseCommit +
            ". Verify both commits are available before reviewing and report blocked if either cannot be verified. " +
            "Review the diff against the recorded base, report actionable findings and validation, and leave the repository and GitHub unchanged.";
        try {
            var work = CreateAsk(new(id, task, request.Project, read.HeadBranch, head, request.SessionProvider,
                request.SessionId, entry.Machine, "codex", ReturnAddress: request.SessionAddress, Output: "review"),
                caller, watchedReviewUrl: "https://github.com/" + request.Repo + "/pull/" + request.Number, watchedBase: baseCommit);
            var receipt = new PrWatchReview(head, baseCommit, work.Request.Id, work.State, work.ResultRef);
            state.PrReviews.Add(id, receipt);
            return (receipt, null);
        } catch (CoordinationConflictException error) {
            return (null, error.Message);
        }
    }
}
