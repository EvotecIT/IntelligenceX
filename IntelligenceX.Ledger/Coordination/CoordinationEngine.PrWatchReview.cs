using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private PrWatchReview ReviewOutcome(PrWatchReview review) => state.Work.TryGetValue(review.RequestId, out var work)
        ? review with { State = work.State, ResultRef = work.ResultRef }
        : review;

    internal PrWatchReview? PullRequestReviewStatus(string project, string repo, int number, string head, string baseCommit,
        CoordinationPrincipal caller, bool exactProjectOnly = false) {
        Require(caller.Role == "operator" || caller.AllowsProject(project), "project-not-authorized");
        if (exactProjectOnly)
            return state.PrReviews.TryGetValue(ReviewId(project, repo, number, head, baseCommit), out var retained)
                ? ReviewOutcome(retained) : null;
        var matches = FindReviews(project, repo, number, head, baseCommit, caller);
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string ReviewId(string project, string repo, int number, string head, string baseCommit) =>
        "pr-review-" + LedgerScope.Id(project, repo.ToLowerInvariant(), number.ToString(), head.ToLowerInvariant(), baseCommit.ToLowerInvariant());

    private static string ReviewUrl(string repo, int number) => "https://github.com/" + repo + "/pull/" + number;

    private string? ReviewTarget(PrWatchReview review) =>
        state.Work.TryGetValue(review.RequestId, out var work) && WatchedReviewSource.BaseCommit(work.Request) is not null
            ? work.Request.Checkpoint.PullRequest : state.ArchivedPrReviewTargets.GetValueOrDefault(review.RequestId);

    private PrWatchReview[] FindReviews(string project, string repo, int number, string head, string baseCommit,
        CoordinationPrincipal? caller = null) {
        var id = ReviewId(project, repo, number, head, baseCommit);
        var url = ReviewUrl(repo, number);
        return state.PrReviews.Where(pair => SameReviewCandidate(pair.Value, head, baseCommit) &&
            (pair.Key == id || string.Equals(ReviewTarget(pair.Value), url, StringComparison.OrdinalIgnoreCase) &&
                (caller is null || caller.Role == "operator" || ReviewProject(pair.Value) is { } owner && caller.AllowsProject(owner))))
            .Select(pair => ReviewOutcome(pair.Value)).ToArray();
    }

    private string? ReviewProject(PrWatchReview review) =>
        state.Work.TryGetValue(review.RequestId, out var work) ? work.Request.Checkpoint.Project :
            state.ArchivedPrReviewProjects.GetValueOrDefault(review.RequestId);

    private static bool SameReviewCandidate(PrWatchReview review, string head, string baseCommit) =>
        review.HeadCommit.Equals(head, StringComparison.OrdinalIgnoreCase) &&
        review.BaseCommit.Equals(baseCommit, StringComparison.OrdinalIgnoreCase);

    private (PrWatchReview? Review, string? Hold) ObserveReview(PrWatchEntry entry, PullRequestReadiness read,
        bool ready, string head, string baseCommit) {
        if (entry.Request.Action != "review") return (null, null);
        var request = entry.Request;

        var principal = configuredPrincipals?.FirstOrDefault(candidate => candidate.Id == entry.Owner &&
            candidate.Role == "client" && candidate.MachineId == entry.Machine);
        var caller = principal?.WithProjectPolicy(state.Policy);
        if (caller is not null)
            caller = caller with { RepositoryAliases = new Dictionary<string, string>(StringComparer.Ordinal) {
                [CoordinationProjects.ProjectKey(request.Repo)] = request.Project
            }, ExplicitRepositoryProjects = ExplicitRepositoryProjects };
        if (caller is null || !caller.AllowsProject(request.Project)) return (null, "project-not-authorized");
        var previous = FindReviews(request.Project, request.Repo, request.Number, head, baseCommit, caller);
        if (previous.Length != 0) return previous.Length == 1 ? (previous[0], null) : (null, "review-scope-ambiguous");
        if (!ready) return (null, null);
        if (!request.Repo.Equals(read.HeadRepository, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(read.HeadBranch))
            return (null, "review-source-unavailable");
        var id = ReviewId(request.Project, request.Repo, request.Number, head, baseCommit);
        var name = request.Repo + "#" + request.Number;
        var task = "Review " + name + " at head " + head + " against base commit " + baseCommit +
            ". Verify both commits are available before reviewing and report blocked if either cannot be verified. " +
            "Review the diff against the recorded base, report actionable findings and validation, and leave the repository and GitHub unchanged.";
        try {
            var work = CreateAsk(new(id, task, request.Project, read.HeadBranch, head, request.SessionProvider,
                request.SessionId, entry.Machine, "codex", ReturnAddress: request.SessionAddress, Output: "review"),
                caller, watchedReviewUrl: ReviewUrl(request.Repo, request.Number), watchedBase: baseCommit);
            var receipt = new PrWatchReview(head, baseCommit, work.Request.Id, work.State, work.ResultRef);
            state.PrReviews.Add(id, receipt);
            return (receipt, null);
        } catch (CoordinationConflictException error) {
            return (null, error.Message);
        }
    }
}
