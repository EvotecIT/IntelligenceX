using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.GitHub;

public sealed partial class GitHubDashboardService {
    private const HttpStatusCode UnprocessableMergeRequest = (HttpStatusCode)422;
    private const string MergeRevisionQuery = """
        query($owner: String!, $repo: String!, $number: Int!) {
          repository(owner: $owner, name: $repo) {
            pullRequest(number: $number) { state isDraft headRefOid baseRef { target { oid } } }
          }
        }
        """;

    private const string ReplyThreadMutation = """
        mutation($thread: ID!, $body: String!) {
          addPullRequestReviewThreadReply(input: { pullRequestReviewThreadId: $thread, body: $body }) { comment { id } }
        }
        """;

    private const string ResolveThreadMutation = """
        mutation($thread: ID!) {
          resolveReviewThread(input: { threadId: $thread }) { thread { isResolved comments(first: 1) { totalCount } } }
        }
        """;

    private const string UnresolveThreadMutation = """
        mutation($thread: ID!) { unresolveReviewThread(input: { threadId: $thread }) { thread { isResolved } } }
        """;

    /// <summary>Replies to a review thread, unless <paramref name="reply"/> is null, and resolves it. When the thread then has
    /// a different number of comments than <paramref name="expectedComments"/>, someone replied meanwhile, so the thread is
    /// opened again and false returned. True once GitHub reports it resolved as expected.</summary>
    internal async Task<bool> ResolveReviewThreadAsync(string threadId, string? reply, int expectedComments, CancellationToken token) {
        if (reply is not null)
            (await QueryGraphQlAsync(ReplyThreadMutation, new Dictionary<string, object?> { ["thread"] = threadId, ["body"] = reply }, token)
                .ConfigureAwait(false)).Dispose();
        using var document = await QueryGraphQlAsync(ResolveThreadMutation,
            new Dictionary<string, object?> { ["thread"] = threadId }, token).ConfigureAwait(false);
        var thread = ReadinessObject(ReadinessObject(ReadinessObject(document.RootElement, "data"), "resolveReviewThread"), "thread");
        if (!TryGetProperty(thread, "isResolved", out var resolved) || resolved.ValueKind != JsonValueKind.True) return false;
        if (TryGetProperty(ReadinessObject(thread, "comments"), "totalCount", out var count) && count.TryGetInt32(out var total) &&
            total == expectedComments) return true;
        (await QueryGraphQlAsync(UnresolveThreadMutation, new Dictionary<string, object?> { ["thread"] = threadId }, token)
            .ConfigureAwait(false)).Dispose();
        return false;
    }

    internal async Task<(string State, string? Commit)> MergePullRequestAtHeadAsync(string repository, int number, string expectedHead,
        string expectedBase, string method, CancellationToken token) {
        var (owner, name) = SplitRepositoryNameWithOwner(repository);
        try {
            using var document = await QueryGraphQlAsync(MergeRevisionQuery,
                new Dictionary<string, object?> { ["owner"] = owner, ["repo"] = name, ["number"] = number }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var pull = ReadinessObject(ReadinessObject(ReadinessObject(document.RootElement, "data"), "repository"), "pullRequest");
            var observedHead = ReadString(pull, "headRefOid");
            var observedBase = ReadPullRequestBaseTip(pull);
            var state = ReadString(pull, "state");
            if (!IsPullRequestCommitSha(observedHead) || state is not ("OPEN" or "CLOSED" or "MERGED") ||
                !TryGetProperty(pull, "isDraft", out var draft) || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return ("preflight-unavailable", null);
            if (state != "OPEN" || draft.ValueKind == JsonValueKind.True || observedHead != expectedHead) return ("rejected", null);
            if (observedBase.Length == 0) return ("preflight-unavailable", null);
            if (observedBase != expectedBase) return ("base-changed", null);
        } catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException) {
            return ("preflight-unavailable", null);
        }

        // GitHub applies the expected head at write time. It has no equivalent base precondition.
        var path = "/repos/" + Uri.EscapeDataString(owner) + "/" + Uri.EscapeDataString(name) + "/pulls/" + number + "/merge";
        using var request = new HttpRequestMessage(HttpMethod.Put, path) {
            Content = new StringContent(JsonSerializer.Serialize(new { sha = expectedHead, merge_method = method }), Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict or UnprocessableMergeRequest)
            return ("rejected", null);
        if (!response.IsSuccessStatusCode) return ("uncertain", null);
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var body = data.RootElement;
        if (!TryGetProperty(body, "merged", out var merged)) return ("uncertain", null);
        if (merged.ValueKind == JsonValueKind.False) return ("rejected", null);
        var commit = ReadString(body, "sha");
        return merged.ValueKind == JsonValueKind.True && commit.Length == 40 ? ("merged", commit) : ("uncertain", null);
    }
}
