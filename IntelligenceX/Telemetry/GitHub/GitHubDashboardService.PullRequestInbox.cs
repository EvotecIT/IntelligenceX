using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Telemetry.GitHub;

/// <summary>Where the review of a pull request stands.</summary>
public enum GitHubReviewState {
    /// <summary>Nobody has decided yet.</summary>
    None,
    /// <summary>The repository requires a review that is still missing.</summary>
    Required,
    /// <summary>A reviewer asked for changes.</summary>
    ChangesRequested,
    /// <summary>The review is done and the change was approved.</summary>
    Approved
}

/// <summary>One pull request of a person: written by them, or waiting for their review.</summary>
public sealed record GitHubInboxPullRequest {
    /// <summary>Repository in owner/name form.</summary>
    public string Repository { get; init; } = string.Empty;
    /// <summary>Number within the repository.</summary>
    public int Number { get; init; }
    /// <summary>Title as written on GitHub.</summary>
    public string Title { get; init; } = string.Empty;
    /// <summary>Page of the pull request.</summary>
    public string Url { get; init; } = string.Empty;
    /// <summary>Login of the author; null when the account is gone.</summary>
    public string? Author { get; init; }
    /// <summary>Whether the author marked it as unfinished.</summary>
    public bool IsDraft { get; init; }
    /// <summary>Whether the person's review was asked for.</summary>
    public bool ReviewRequested { get; init; }
    /// <summary>Whether GitHub reports a conflict with the target branch. False also covers "not worked out yet".</summary>
    public bool HasConflicts { get; init; }
    /// <summary>Where the review stands.</summary>
    public GitHubReviewState Review { get; init; }
    /// <summary>State of all checks on the newest commit together; unknown when it has none.</summary>
    public AgentCheckState Checks { get; init; }
    /// <summary>Checks that passed, including skipped and neutral ones.</summary>
    public int ChecksPassed { get; init; }
    /// <summary>Checks that failed.</summary>
    public int ChecksFailed { get; init; }
    /// <summary>Checks that haven't finished.</summary>
    public int ChecksRunning { get; init; }
    /// <summary>Last change of any kind.</summary>
    public DateTimeOffset? UpdatedAtUtc { get; init; }
    /// <summary>When it was merged; null while it is open.</summary>
    public DateTimeOffset? MergedAtUtc { get; init; }
}

/// <summary>What one request says about a person's pull requests and activity.</summary>
public sealed record GitHubPullRequestInbox {
    /// <summary>Login of the signed-in person.</summary>
    public string Login { get; init; } = string.Empty;
    /// <summary>Open pull requests, the most recently changed first.</summary>
    public IReadOnlyList<GitHubInboxPullRequest> Open { get; init; } = Array.Empty<GitHubInboxPullRequest>();
    /// <summary>Open pull requests that exist beyond the ones in <see cref="Open"/>, including ones the sign-in may not read.</summary>
    public int OpenNotListed { get; init; }
    /// <summary>The person's pull requests that were merged most recently.</summary>
    public IReadOnlyList<GitHubInboxPullRequest> Merged { get; init; } = Array.Empty<GitHubInboxPullRequest>();
    /// <summary>Contributions of the last year by day, in the person's GitHub calendar.</summary>
    public IReadOnlyDictionary<DateTime, int> Contributions { get; init; } = new Dictionary<DateTime, int>();
}

public sealed partial class GitHubDashboardService {
    private const string InboxQuery = @"query {
  viewer { login contributionsCollection { contributionCalendar { weeks { contributionDays { date contributionCount } } } } }
  mine: search(query: ""is:pr is:open archived:false author:@me sort:updated-desc"", type: ISSUE, first: 50) { issueCount nodes { ...pull } }
  asked: search(query: ""is:pr is:open archived:false review-requested:@me sort:updated-desc"", type: ISSUE, first: 50) { issueCount nodes { ...pull } }
  merged: search(query: ""is:pr is:merged author:@me sort:updated-desc"", type: ISSUE, first: 10) { nodes { ...brief } }
}
fragment brief on PullRequest { number title url isDraft updatedAt mergedAt author { login } repository { nameWithOwner } }
fragment pull on PullRequest {
  ...brief mergeable reviewDecision
  latestOpinionatedReviews(first: 20) { pageInfo { hasNextPage } nodes { state } }
  commits(last: 1) { nodes { commit { statusCheckRollup { state contexts {
    checkRunCountsByState { state count } statusContextCountsByState { state count }
  } } } } }
}";

    /// <summary>
    /// Reads the signed-in person's open pull requests with their checks and reviews, the reviews asked of them, what was
    /// merged last and their contribution calendar, all in one request.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<GitHubPullRequestInbox> FetchPullRequestInboxAsync(CancellationToken cancellationToken = default) {
        using var document = await QueryGraphQlAsync(InboxQuery, new Dictionary<string, object?>(), cancellationToken).ConfigureAwait(false);
        if (!TryGetProperty(document.RootElement, "data", out var data) || !TryGetProperty(data, "viewer", out var viewer))
            throw new InvalidOperationException("GitHub returned no pull request data.");
        var asked = ReadInboxPulls(data, "asked").Select(static pull => pull with { ReviewRequested = true }).ToArray();
        var mine = ReadInboxPulls(data, "mine").ToArray();
        return new GitHubPullRequestInbox {
            Login = ReadString(viewer, "login"),
            // Someone can be asked to review their own work through a team; it is listed once, as a request.
            Open = asked.Concat(mine).GroupBy(static pull => pull.Url, StringComparer.OrdinalIgnoreCase).Select(static group => group.First())
                .OrderByDescending(static pull => pull.UpdatedAtUtc).ToArray(),
            OpenNotListed = NotListed(data, "asked", asked.Length) + NotListed(data, "mine", mine.Length),
            Merged = ReadInboxPulls(data, "merged").OrderByDescending(static pull => pull.MergedAtUtc).ToArray(),
            Contributions = ReadContributionDays(viewer)
        };
    }

    private static int NotListed(JsonElement data, string name, int read) =>
        TryGetProperty(data, name, out var search) ? Math.Max(0, ReadInt(search, "issueCount") - read) : 0;

    private static IEnumerable<GitHubInboxPullRequest> ReadInboxPulls(JsonElement data, string name) {
        if (!TryGetProperty(data, name, out var search)) yield break;
        foreach (var node in InboxNodes(search)) {
            var url = ReadString(node, "url");
            // A result the sign-in may not read comes back as an empty node.
            if (url.Length == 0) continue;
            var (passed, failed, running, checks) = ReadInboxChecks(node);
            yield return new GitHubInboxPullRequest {
                Url = url, Number = ReadInt(node, "number"), Title = ReadString(node, "title"), IsDraft = ReadBool(node, "isDraft"),
                Repository = TryGetProperty(node, "repository", out var repository) ? ReadString(repository, "nameWithOwner") : string.Empty,
                Author = TryGetProperty(node, "author", out var author) && author.ValueKind == JsonValueKind.Object ? NormalizeOptional(ReadString(author, "login")) : null,
                HasConflicts = ReadString(node, "mergeable") == "CONFLICTING", Review = ReadInboxReview(node),
                Checks = checks, ChecksPassed = passed, ChecksFailed = failed, ChecksRunning = running,
                UpdatedAtUtc = TryParseTimestamp(ReadString(node, "updatedAt")), MergedAtUtc = TryParseTimestamp(ReadString(node, "mergedAt"))
            };
        }
    }

    /// <summary>GitHub gives a decision only where a rule asks for reviews; elsewhere the latest reviews decide.</summary>
    private static GitHubReviewState ReadInboxReview(JsonElement node) {
        switch (ReadString(node, "reviewDecision")) {
            case "APPROVED": return GitHubReviewState.Approved;
            case "CHANGES_REQUESTED": return GitHubReviewState.ChangesRequested;
            case "REVIEW_REQUIRED": return GitHubReviewState.Required;
        }
        if (!TryGetProperty(node, "latestOpinionatedReviews", out var reviews)) return GitHubReviewState.None;
        var states = InboxNodes(reviews).Select(static review => ReadString(review, "state")).ToArray();
        if (states.Contains("CHANGES_REQUESTED")) return GitHubReviewState.ChangesRequested;
        // Someone beyond this list may have asked for changes, so only a whole list says approved.
        var whole = !(TryGetProperty(reviews, "pageInfo", out var page) && ReadBool(page, "hasNextPage"));
        return whole && states.Contains("APPROVED") ? GitHubReviewState.Approved : GitHubReviewState.None;
    }

    private static (int Passed, int Failed, int Running, AgentCheckState State) ReadInboxChecks(JsonElement node) {
        if (!TryGetProperty(node, "commits", out var commits)) return (0, 0, 0, AgentCheckState.Unknown);
        var last = InboxNodes(commits).LastOrDefault();
        if (last.ValueKind != JsonValueKind.Object || !TryGetProperty(last, "commit", out var commit) ||
            !TryGetProperty(commit, "statusCheckRollup", out var rollup) || rollup.ValueKind != JsonValueKind.Object) return (0, 0, 0, AgentCheckState.Unknown);
        int passed = 0, failed = 0, running = 0;
        if (TryGetProperty(rollup, "contexts", out var contexts)) {
            foreach (var list in new[] { "checkRunCountsByState", "statusContextCountsByState" }) {
                if (!TryGetProperty(contexts, list, out var counts) || counts.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in counts.EnumerateArray()) {
                    var count = ReadInt(entry, "count");
                    switch (ReadString(entry, "state")) {
                        case "SUCCESS": case "NEUTRAL": case "SKIPPED": case "COMPLETED": passed += count; break;
                        case "QUEUED": case "IN_PROGRESS": case "PENDING": case "WAITING": case "REQUESTED": case "EXPECTED": running += count; break;
                        case "STALE": break;
                        default: failed += count; break;
                    }
                }
            }
        }
        return (passed, failed, running, ReadString(rollup, "state") switch {
            "SUCCESS" => AgentCheckState.Success, "FAILURE" or "ERROR" => AgentCheckState.Failure,
            "PENDING" or "EXPECTED" => AgentCheckState.Pending, _ => AgentCheckState.Unknown
        });
    }

    private static IReadOnlyDictionary<DateTime, int> ReadContributionDays(JsonElement viewer) {
        var days = new Dictionary<DateTime, int>();
        if (!TryGetProperty(viewer, "contributionsCollection", out var collection) || !TryGetProperty(collection, "contributionCalendar", out var calendar) ||
            !TryGetProperty(calendar, "weeks", out var weeks) || weeks.ValueKind != JsonValueKind.Array) return days;
        foreach (var week in weeks.EnumerateArray()) {
            if (!TryGetProperty(week, "contributionDays", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in entries.EnumerateArray())
                if (DateTime.TryParseExact(ReadString(entry, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    days[day] = ReadInt(entry, "contributionCount");
        }
        return days;
    }

    private static IEnumerable<JsonElement> InboxNodes(JsonElement connection) =>
        connection.ValueKind == JsonValueKind.Object && TryGetProperty(connection, "nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.EnumerateArray().Where(static node => node.ValueKind == JsonValueKind.Object).ToArray() : Array.Empty<JsonElement>();
}
