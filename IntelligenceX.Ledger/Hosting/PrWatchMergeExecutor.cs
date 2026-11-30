using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Opt-in writer configuration for ordinary, direct GitHub merges.</summary>
public sealed record PrWatchMergeSettings {
    public string[] Repositories { get; init; } = [];
    public string Method { get; init; } = "squash";

    internal void Validate() {
        if (Repositories is not { Length: > 0 and <= 100 } || Repositories.Any(repo => repo?.Split('/') is not [var owner, var name] ||
            !Catalog.WorkCatalogSettings.ValidName(owner) || !Catalog.WorkCatalogSettings.ValidName(name)) ||
            Method is not ("merge" or "squash" or "rebase"))
            throw new InvalidDataException("Invalid pull request merge settings.");
    }
}

internal sealed class PrWatchMergeExecutor(PrWatchMergeSettings? settings, string resultDirectory) {
    private const string TokenName = "INTELLIGENCEX_LEDGER_MERGE_TOKEN";

    internal bool EnabledFor(string? repo) => repo is not null && settings?.Repositories.Contains(repo, StringComparer.OrdinalIgnoreCase) == true &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TokenName));

    internal async Task<(string State, string? Commit)> MergeAsync(PrWatchMergeCommand command, CancellationToken stop) {
        if (!EnabledFor(command.Repo)) return ("rejected", null);
        var credential = Environment.GetEnvironmentVariable(TokenName);
        if (string.IsNullOrWhiteSpace(credential)) return ("rejected", null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var github = new GitHubDashboardService(credential, new HttpClientHandler { AllowAutoRedirect = false });
        try {
            return await github.MergePullRequestAtHeadAsync(command.Repo, command.Number, command.HeadCommit, command.BaseCommit,
                settings!.Method, deadline.Token).ConfigureAwait(false);
        } catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException) {
            return ("uncertain", null);
        }
    }

    internal async Task<string?> ApprovedReviewAsync(CoordinationStore store, PrWatchReview? review, CancellationToken token) {
        if (review is not { State: "succeeded", ResultRef: { } reference }) return null;
        var work = await store.ReadAsync(state => state.Work.GetValueOrDefault(review.RequestId), token).ConfigureAwait(false) ??
            (await store.ArchivedAsync(review.RequestId, token).ConfigureAwait(false))?.Work;
        if (work is not { State: "succeeded", GrantId: { } grant } || work.ResultRef != reference ||
            work.Request.Checkpoint.Commit != review.HeadCommit || WatchedReviewSource.BaseCommit(work.Request) != review.BaseCommit)
            return null;
        var artifact = new CoordinationArtifactStore(resultDirectory).ReadForAssignment(review.RequestId, work.Generation, grant, reference);
        if (artifact is null) return null;
        try {
            using var data = JsonDocument.Parse(artifact.Content);
            var value = data.RootElement;
            return value.ValueKind == JsonValueKind.Object && value.TryGetProperty("pass", out var pass) && pass.ValueKind == JsonValueKind.True &&
                value.TryGetProperty("verdict", out var verdict) && verdict.ValueKind == JsonValueKind.String && verdict.GetString() == "approve"
                ? reference : null;
        } catch (JsonException) { return null; }
    }
}
