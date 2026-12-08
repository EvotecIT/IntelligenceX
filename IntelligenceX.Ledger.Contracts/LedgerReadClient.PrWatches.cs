namespace IntelligenceX.Ledger.Contracts;

public sealed partial class LedgerReadClient {
    public Task<CoordinationPrWatch> WatchPullRequestAsync(CoordinationPrWatchRequest request, CancellationToken token = default) =>
        PostAsync("pr-watches", request, LedgerReadJson.Default.CoordinationPrWatchRequest, LedgerReadJson.Default.CoordinationPrWatch, token);

    public Task<CoordinationPrWatch> PullRequestWatchStatusAsync(string id, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/pr-watches/" + Uri.EscapeDataString(id), LedgerReadJson.Default.CoordinationPrWatch, token, readRejection: true);

    public Task<CoordinationPrWatch> CancelPullRequestWatchAsync(string id, CancellationToken token = default) =>
        PostAsync("pr-watches/" + Uri.EscapeDataString(id) + "/cancel", new CoordinationAcknowledgement(true),
            LedgerReadJson.Default.CoordinationAcknowledgement, LedgerReadJson.Default.CoordinationPrWatch, token);

    public Task<PrWatchReviewLookup> PullRequestReviewStatusAsync(string project, string repo, int number, string head,
        string baseCommit, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/pr-watches/review?project=" + Uri.EscapeDataString(project) + "&repo=" + Uri.EscapeDataString(repo) +
            "&number=" + number + "&head=" + Uri.EscapeDataString(head) + "&baseCommit=" + Uri.EscapeDataString(baseCommit),
            LedgerReadJson.Default.PrWatchReviewLookup, token);
}
