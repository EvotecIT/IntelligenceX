using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.GitHub;
using Xunit;

namespace IntelligenceX.UnitTests;

public sealed class GitHubPullRequestInboxTests {
    [Fact]
    public async Task OneRequest_ReadsPullRequestsChecksReviewsAndContributions() {
        const string pull = """
            {"number":1,"title":"One","url":"https://github.com/contoso/portal/pull/1","isDraft":false,"updatedAt":"2026-12-20T10:00:00Z","author":{"login":"alex"},
             "repository":{"nameWithOwner":"contoso/portal"},"mergeable":"CONFLICTING","reviewDecision":null,"latestOpinionatedReviews":{"nodes":[{"state":"APPROVED"},{"state":"CHANGES_REQUESTED"}]},
             "commits":{"nodes":[{"commit":{"statusCheckRollup":{"state":"FAILURE","contexts":{"checkRunCountsByState":[{"state":"SUCCESS","count":4},{"state":"SKIPPED","count":1},{"state":"TIMED_OUT","count":1},{"state":"IN_PROGRESS","count":2}],
             "statusContextCountsByState":[{"state":"ERROR","count":1}]}}}}]}}
            """;
        const string bare = """{"number":2,"title":"Two","url":"https://github.com/contoso/portal/pull/2","updatedAt":"2026-12-21T10:00:00Z","author":null,"repository":{"nameWithOwner":"contoso/portal"},"reviewDecision":"APPROVED","commits":{"nodes":[{"commit":{"statusCheckRollup":null}}]}}""";
        var requests = 0;
        using var service = new GitHubDashboardService("fixture", new Replies(() => {
            requests++;
            return """{"data":{"viewer":{"login":"alex","contributionsCollection":{"contributionCalendar":{"weeks":[{"contributionDays":[{"date":"2026-12-21","contributionCount":3}]}]}}},""" +
                "\"mine\":{\"issueCount\":60,\"nodes\":[" + pull + "," + bare + ",{}]},\"asked\":{\"issueCount\":1,\"nodes\":[" + bare + "]},\"merged\":{\"nodes\":[]}}}";
        }));

        var inbox = await service.FetchPullRequestInboxAsync();

        Assert.Equal(1, requests);
        Assert.Equal(("alex", 58), (inbox.Login, inbox.OpenNotListed));
        Assert.Equal(new[] { 2, 1 }, inbox.Open.Select(item => item.Number));
        // Listed under both searches, it stays a request for review.
        Assert.True(inbox.Open[0].ReviewRequested);
        Assert.Equal((GitHubReviewState.Approved, AgentCheckState.Unknown, (string?)null), (inbox.Open[0].Review, inbox.Open[0].Checks, inbox.Open[0].Author));
        var first = inbox.Open[1];
        Assert.Equal((5, 2, 2, AgentCheckState.Failure), (first.ChecksPassed, first.ChecksFailed, first.ChecksRunning, first.Checks));
        Assert.True(first.HasConflicts);
        Assert.Equal(GitHubReviewState.ChangesRequested, first.Review);
        Assert.Equal(3, inbox.Contributions[new DateTime(2026, 12, 21)]);
    }

    [Theory]
    [InlineData(false, GitHubReviewState.Approved)]
    [InlineData(true, GitHubReviewState.None)]
    public async Task Approval_IsSaidOnlyWhenEveryReviewWasRead(bool more, GitHubReviewState expected) {
        var pull = "{\"number\":1,\"url\":\"https://github.com/contoso/portal/pull/1\",\"latestOpinionatedReviews\":{\"pageInfo\":{\"hasNextPage\":" + (more ? "true" : "false") + "},\"nodes\":[{\"state\":\"APPROVED\"}]}}";
        using var service = new GitHubDashboardService("fixture", new Replies(() => "{\"data\":{\"viewer\":{\"login\":\"alex\"},\"mine\":{\"issueCount\":1,\"nodes\":[" + pull + "]}}}"));
        Assert.Equal(expected, Assert.Single((await service.FetchPullRequestInboxAsync()).Open).Review);
    }

    private sealed class Replies(Func<string> reply) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(), Encoding.UTF8, "application/json") });
    }
}
