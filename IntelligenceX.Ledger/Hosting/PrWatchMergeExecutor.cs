using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Opt-in writer configuration for ordinary, direct GitHub merges.</summary>
public sealed record PrWatchMergeSettings {
    public string[] Repositories { get; init; } = [];
    public string Method { get; init; } = "squash";
    /// <summary>How long a pull request must stay ready before it is merged, so reviews that arrive soon after the checks count.</summary>
    public int SettleMinutes { get; init; } = 10;

    internal void Validate() {
        if (Repositories is not { Length: > 0 and <= 100 } || Repositories.Any(repo => repo?.Split('/') is not [var owner, var name] ||
            !Catalog.WorkCatalogSettings.ValidName(owner) || !Catalog.WorkCatalogSettings.ValidName(name)) ||
            Method is not ("merge" or "squash" or "rebase") || SettleMinutes is < 0 or > 240)
            throw new InvalidDataException("Invalid pull request merge settings.");
    }
}

internal sealed class PrWatchMergeExecutor(PrWatchMergeSettings? settings, string resultDirectory) {
    private const string TokenName = "INTELLIGENCEX_LEDGER_MERGE_TOKEN";

    internal bool EnabledFor(string? repo) => repo is not null && settings?.Repositories.Contains(repo, StringComparer.OrdinalIgnoreCase) == true;

    internal TimeSpan Settle => TimeSpan.FromMinutes(settings?.SettleMinutes ?? 0);

    /// <summary>The dedicated credential when one is set, otherwise the service's own GitHub sign-in (the GitHub App where it has one).</summary>
    private static async Task<GitHubDashboardService?> GitHubAsync(CancellationToken token) {
        var network = new HttpClientHandler { AllowAutoRedirect = false };
        if (Environment.GetEnvironmentVariable(TokenName) is { Length: > 0 } credential) return new(credential, network);
        try {
            var access = await GitHubCredentialResolver.ResolveRepositoryAccessAsync(token).ConfigureAwait(false);
            if (access.HasToken) return new(access.Token!, access.WrapHandler(network));
        } catch {
            network.Dispose();
            throw;
        }
        network.Dispose();
        return null;
    }

    /// <summary>Replies to and resolves each minor review comment, and returns a line for each one it settled.</summary>
    internal async Task<string[]> SettleMinorThreadsAsync(PullRequestReadiness read, CancellationToken stop) {
        if (!EnabledFor(read.Repo)) return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        GitHubDashboardService? github;
        try { github = await GitHubAsync(deadline.Token).ConfigureAwait(false); }
        catch (Exception error) when (Retryable(error)) { return []; }
        using var client = github;
        if (github is null) return [];
        var settled = new List<string>();
        foreach (var item in read.Feedback.Where(ReviewSeverity.Settleable)) {
            try {
                var replied = ReviewSeverity.RepliedByWriter(item);
                if (await github.ResolveReviewThreadAsync(item.Id, replied ? null : ReviewSeverity.MinorReply,
                        replied ? item.Comments : item.Comments + 1, deadline.Token).ConfigureAwait(false))
                    settled.Add(ReviewSeverity.Summary(item));
            } catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException) {
                Console.Error.WriteLine("pr-merge-follow-up-failed " + error.GetType().Name);
                break;
            }
        }
        return settled.ToArray();
    }

    private static bool Retryable(Exception error) => error is HttpRequestException or IOException or JsonException or
        InvalidOperationException or OperationCanceledException or System.Security.Cryptography.CryptographicException;


    internal async Task<(string State, string? Commit)> MergeAsync(PrWatchMergeCommand command, CancellationToken stop) {
        if (!EnabledFor(command.Repo)) return ("rejected", null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        GitHubDashboardService? github;
        // Nothing was sent to GitHub yet, so a failed sign-in leaves the merge to be tried again.
        try { github = await GitHubAsync(deadline.Token).ConfigureAwait(false); }
        catch (Exception error) when (Retryable(error)) { return ("preflight-unavailable", null); }
        using var client = github;
        if (github is null) return ("rejected", null);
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
