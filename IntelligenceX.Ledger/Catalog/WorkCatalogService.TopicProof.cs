using System.Net;
using System.Text.Json;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Catalog;

internal sealed partial class WorkCatalogService {
    private string _lastTopic = "";

    // Rotate two candidates at most per refresh. Never spend the catalog's reserve on a closeout.
    private async Task ReconcileTopicsAsync(WorkCatalogSnapshot snapshot, HttpClient http, CancellationToken token) {
        if (_ledger.TopicToken == null || snapshot.Coverage.Length != 0) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        try {
            await CheckPendingTopicsAsync(snapshot, http, limit.Token);
        } catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException) {
            // A damaged optional rule or unavailable store must not invalidate an already published catalog.
            Console.Error.WriteLine("Ledger topic verification deferred: " + ex.GetType().Name);
        }
    }

    private async Task CheckPendingTopicsAsync(WorkCatalogSnapshot snapshot, HttpClient http, CancellationToken token) {
        var pending = await _store.PendingTopicChecksAsync(_lastTopic, token);
        if (pending.Length == 0) return;
        var cards = await _store.OwnerCardsAsync(token);
        foreach (var candidate in pending) {
            token.ThrowIfCancellationRequested();
            _lastTopic = candidate.Card.Id;
            if (!TopicReconciliation.Qualified(candidate.Card, candidate.Policy, cards) ||
                !snapshot.Repositories.Any(r => !r.Archived && !r.Fork &&
                    r.Repo.Equals(candidate.Card.Repo, StringComparison.OrdinalIgnoreCase))) continue;
            var url = candidate.Card.PullRequests[0];
            if (snapshot.PullRequests.Any(p => p.Url.Equals(url, StringComparison.OrdinalIgnoreCase)) ||
                snapshot.IssueReferences.Values.Any(urls => urls.Contains(url, StringComparer.OrdinalIgnoreCase)) ||
                snapshot.Board.Any(item => !item.Archived && (string.Equals(item.ContentUrl, url, StringComparison.OrdinalIgnoreCase) ||
                    WorkCatalogReader.PullRequestLinks(item.PullRequestLinks).Contains(url, StringComparer.OrdinalIgnoreCase)))) continue;
            try {
                var proof = await new TopicProofReader(http, _budget, _clock).VerifyAsync(candidate, token);
                if (proof != null) await _store.CompleteVerifiedTopicAsync(candidate, proof, _clock, token);
            } catch (GitHubBudgetExhaustedException) { return; }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or JsonException or
                InvalidDataException or IOException or KeyNotFoundException or InvalidOperationException or FormatException or OperationCanceledException) {
                // Incomplete or ambiguous proof never changes the card. Retry on a later pass.
            }
        }
    }
}

/// <summary>Fresh, writer-owned evidence only. Never follow URLs supplied by a topic or an API response.</summary>
internal sealed class TopicProofReader(HttpClient http, GitHubRequestBudget budget, TimeProvider clock) {
    internal async Task<TopicProof?> VerifyAsync(TopicCandidate candidate, CancellationToken token) {
        var card = candidate.Card;
        var policy = candidate.Policy;
        if (!PullRequestCatalog.TryParse(card.PullRequests.Single(), out var repo, out var number)) return null;
        var api = "https://api.github.com/repos/" + repo;
        var started = clock.GetUtcNow();
        var pr = await GetAsync(api + "/pulls/" + number, token);
        if (pr.GetProperty("number").GetInt32() != number || Text(pr, "state") != "closed" ||
            pr.GetProperty("merged").ValueKind != JsonValueKind.True || Time(pr, "merged_at") is not { } merged || merged > started ||
            !string.Equals(Text(pr.GetProperty("base").GetProperty("repo"), "full_name"), repo, StringComparison.OrdinalIgnoreCase) ||
            Text(pr.GetProperty("head"), "sha") != policy.HeadSha || Text(pr, "merge_commit_sha") is not { } sha ||
            !TopicReconciliation.Sha(sha)) return null;
        if (policy.Environment == TopicReconciliation.Writer)
            return Program.BuildCommit == sha ? new(card.Revision, sha, null, started) : null;

        // A SHA filter would hide a newer deployment or rollback. Read both identities twice.
        var latest = api + "/deployments?environment=" + Uri.EscapeDataString(policy.Environment) + "&per_page=1";
        async Task<(long Id, DateTimeOffset Created)?> LatestAsync() {
            var row = await GetAsync(latest, token, list: true);
            return Text(row, "environment") == policy.Environment && Text(row, "sha") == sha &&
                Time(row, "created_at") is { } created && created >= merged && created <= started &&
                row.GetProperty("id").GetInt64() is > 0 and var id ? (id, created) : null;
        }
        if (await LatestAsync() is not { } deployment) return null;
        var target = api + "/deployments/" + deployment.Id;
        async Task<(long Id, DateTimeOffset Created)?> LatestSuccessAsync() {
            var status = await GetAsync(target + "/statuses?per_page=1", token, list: true);
            return Text(status, "state") == "success" && Text(status, "environment") == policy.Environment &&
                string.Equals(Text(status, "deployment_url"), target, StringComparison.OrdinalIgnoreCase) &&
                Time(status, "created_at") is { } confirmed && confirmed >= deployment.Created &&
                status.GetProperty("id").GetInt64() is > 0 and var id ? (id, confirmed) : null;
        }
        if (await LatestSuccessAsync() is not { } success || !TopicReconciliation.FreshStatus(success.Created, started) ||
            await LatestAsync() != deployment || await LatestSuccessAsync() != success ||
            !TopicReconciliation.FreshStatus(success.Created, clock.GetUtcNow())) return null;
        return new(card.Revision, sha, deployment.Id, started, success.Created);
    }

    private async Task<JsonElement> GetAsync(string url, CancellationToken token, bool list = false) {
        budget.Reserve();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-GitHub-Api-Version", GitHubCatalogClient.DefaultApiVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        budget.Observe(response);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Topic proof unavailable.");
        await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = document.RootElement;
        if (list) {
            if (root.GetArrayLength() != 1) throw new InvalidDataException("No unique latest observation.");
            root = root[0];
        }
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid proof shape.");
        return root.Clone();
    }

    private static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static DateTimeOffset? Time(JsonElement row, string field) =>
        row.GetProperty(field).TryGetDateTimeOffset(out var value) ? value : null;
}
