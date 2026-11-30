using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.GitHub;

internal sealed record GitHubPullRequestOverviewPage(GitHubPullRequestSummary[] Rows, int Total, string? NextCursor);

internal sealed record GitHubPullRequestSummary(int Number, string Url, string BaseBranch, string BaseSha, string HeadSha,
    bool Draft, string Mergeable, string MergeState, GitHubReadinessCheck[]? Checks, string[]? UnresolvedThreadIds);

public sealed partial class GitHubDashboardService {
    private const string OverviewChecks = """
        __typename
        ... on CheckRun { name status conclusion }
        ... on StatusContext { context state }
        """;
    private const string OverviewThreads = "id isResolved";
    private const string OverviewQuery = """
        query($owner: String!, $repo: String!, $after: String) {
          repository(owner: $owner, name: $repo) {
            pullRequests(first: 20, after: $after, states: OPEN, orderBy: {field: CREATED_AT, direction: DESC}) {
              totalCount pageInfo { hasNextPage endCursor }
              nodes {
                number url baseRefName headRefOid isDraft mergeable mergeStateStatus
                baseRef { target { oid } }
                reviewThreads(first: 100) { pageInfo { hasNextPage } nodes {
        """ + OverviewThreads + """
                } }
                commits(last: 1) { nodes { commit {
                  oid statusCheckRollup { contexts(first: 100) { pageInfo { hasNextPage } nodes {
        """ + OverviewChecks + """
                  } } }
                } } }
              }
            }
          }
        }
        """;

    internal async Task<GitHubPullRequestOverviewPage> FetchOpenPullRequestOverviewAsync(string repository, string? after,
        CancellationToken token) {
        var (owner, name) = SplitRepositoryNameWithOwner(repository);
        using var document = await QueryGraphQlAsync(OverviewQuery,
            new Dictionary<string, object?> { ["owner"] = owner, ["repo"] = name, ["after"] = after }, token).ConfigureAwait(false);
        var repo = ReadinessObject(ReadinessObject(document.RootElement, "data"), "repository");
        var connection = ReadinessObject(repo, "pullRequests");
        var rows = await Task.WhenAll(connection.GetProperty("nodes").EnumerateArray()
            .Select(pr => ReadOverviewRowAsync(owner, name, pr, token))).ConfigureAwait(false);
        var next = HasOverviewNextPage(connection) ? ReadString(connection.GetProperty("pageInfo"), "endCursor") : null;
        if (next is not null && (next.Length == 0 || next == after)) throw new InvalidOperationException("GitHub overview cursor did not advance.");
        return new(rows, connection.GetProperty("totalCount").GetInt32(), next);
    }

    private async Task<GitHubPullRequestSummary> ReadOverviewRowAsync(string owner, string name, JsonElement pr, CancellationToken token) {
        var number = pr.GetProperty("number").GetInt32();
        var head = ReadString(pr, "headRefOid");
        var threads = ReadinessObject(pr, "reviewThreads");
        var threadNodes = threads.GetProperty("nodes").EnumerateArray().ToArray();
        string[]? unresolved = ReadUnresolvedIds(threadNodes);
        if (HasOverviewNextPage(threads)) {
            var all = await ReadReadinessPagesAsync(owner, name, number, head, "reviewThreads", OverviewThreads, token).ConfigureAwait(false);
            unresolved = all.HeadChanged ? null : ReadUnresolvedIds(all.Nodes);
        }

        var commit = pr.GetProperty("commits").GetProperty("nodes").EnumerateArray()
            .Select(node => node.GetProperty("commit")).FirstOrDefault(node => ReadString(node, "oid") == head);
        GitHubReadinessCheck[]? checks = null;
        if (commit.ValueKind == JsonValueKind.Object && commit.TryGetProperty("statusCheckRollup", out var rollup)) {
            if (rollup.ValueKind == JsonValueKind.Null) {
                checks = Array.Empty<GitHubReadinessCheck>();
            } else {
                var contexts = ReadinessObject(rollup, "contexts");
                if (HasOverviewNextPage(contexts)) {
                    var all = await ReadReadinessPagesAsync(owner, name, number, head, "contexts", ReadinessChecks, token).ConfigureAwait(false);
                    checks = all.Nodes.Select(ParseReadinessCheck).ToArray();
                } else {
                    checks = contexts.GetProperty("nodes").EnumerateArray().Select(ParseReadinessCheck).ToArray();
                }
            }
        }

        return new(number, ReadString(pr, "url"), ReadString(pr, "baseRefName"), ReadPullRequestBaseTip(pr), head,
            pr.GetProperty("isDraft").GetBoolean(), ReadString(pr, "mergeable"), ReadString(pr, "mergeStateStatus"), checks, unresolved);
    }

    private static bool HasOverviewNextPage(JsonElement connection) => connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean();

    private static string[] ReadUnresolvedIds(IEnumerable<JsonElement> threads) => threads
        .Where(thread => !thread.GetProperty("isResolved").GetBoolean())
        .Select(thread => ReadString(thread, "id")).Where(id => id.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
}
