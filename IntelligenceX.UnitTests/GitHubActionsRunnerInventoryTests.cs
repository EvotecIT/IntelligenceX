using System.Net;
using System.Text;
using System.Text.Json;
using IntelligenceX.Telemetry.GitHub;
using Xunit;

namespace IntelligenceX.UnitTests;

public sealed class GitHubActionsRunnerInventoryTests {
    [Fact]
    public async Task RunnerInventoryCountsFullLabelMatchesAcrossPagesAndKeepsUnknownBusyState() {
        var unrelated = Enumerable.Range(100, 96).Select(id => Runner(id, "online", false, "self-hosted", "linux", "x64"));
        var first = new[] {
            Runner(1, "online", true, "Self-Hosted", "Windows", "X64"),
            Runner(2, "online", false, "self-hosted", "windows", "x64"),
            Runner(3, "offline", false, "self-hosted", "windows", "x64"),
            Runner(4, "online", null, "self-hosted", "windows", "x64")
        }.Concat(unrelated);
        using var github = new GitHubDashboardService("fixture", new Replies(request => {
            var uri = request.RequestUri!;
            Assert.Equal("/orgs/example/actions/runners", uri.AbsolutePath);
            return uri.Query switch {
                "?per_page=100&page=1" => Page(101, first),
                "?per_page=100&page=2" => Page(101, [Runner(5, "online", true, "self-hosted", "windows", "x64")]),
                _ => throw new InvalidOperationException("Unexpected inventory page.")
            };
        }));

        var inventory = await github.FetchRunnerInventoryAsync("example/project", ["self-hosted", "windows", "x64"],
            organization: true, CancellationToken.None);

        Assert.Equal("observed", inventory.State);
        Assert.Equal((2, 1, 1, 1), (inventory.OnlineBusy, inventory.OnlineIdle, inventory.Offline, inventory.Unknown));
    }

    [Theory]
    [InlineData("100", "Resource not accessible by integration", "access-unavailable")]
    [InlineData("0", null, "read-failed")]
    [InlineData("100", "You have exceeded a secondary rate limit.", "read-failed")]
    public async Task DeniedAndRateLimitedInventoriesKeepCountsUnknown(string remaining, string? message, string expectedState) {
        using var github = new GitHubDashboardService("fixture", new Replies(request => {
            Assert.Equal("/repos/example/project/actions/runners", request.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", remaining);
            if (message is not null)
                response.Content = new StringContent(JsonSerializer.Serialize(new { message }), Encoding.UTF8, "application/json");
            return response;
        }));

        var inventory = await github.FetchRunnerInventoryAsync("example/project", ["self-hosted"], organization: false, CancellationToken.None);

        Assert.Equal(expectedState, inventory.State);
        Assert.Null(inventory.OnlineBusy);
        Assert.Null(inventory.OnlineIdle);
        Assert.Null(inventory.Offline);
    }

    [Fact]
    public async Task RunDiscoveryKeepsFiltersAndPaginationAcrossReruns() {
        using var github = new GitHubDashboardService("fixture", new Replies(request => {
            Assert.Equal("/repos/example/project/actions/runs", request.RequestUri!.AbsolutePath);
            Assert.Contains("branch=dev%2Fci%26x", request.RequestUri.Query);
            Assert.Contains("status=completed", request.RequestUri.Query);
            Assert.Contains("page=2", request.RequestUri.Query);
            return new(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    total_count = 54, workflow_runs = Enumerable.Range(26, 25).Select(id => new {
                        id, name = "checks", run_attempt = 2, head_sha = "abc", status = "completed", conclusion = "success"
                    })
                }))
            };
        }));
        var page = await github.FetchRunsAsync("example/project", 2, "dev/ci&x", null, "completed", null, default);
        Assert.Equal(3, page.Next);
        Assert.Equal(2, page.Items[0].Attempt);
        Assert.Null(page.Items[0].Started);
    }

    [Fact]
    public async Task JobsBelongToAnExactRunAndAttemptWithNullableStepTimes() {
        using var github = new GitHubDashboardService("fixture", new Replies(request => {
            Assert.Contains("/runs/9/attempts/", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    total_count = 1, jobs = new[] { new {
                        id = 42, run_id = 9, run_attempt = 2, name = "tests", status = "completed", conclusion = "failure",
                        steps = new[] { new { number = 1, name = "build", started_at = "2024-01-01T10:00:00Z", status = "in_progress" } }
                    } }
                }))
            };
        }));
        var page = await github.FetchRunJobsAsync("example/project", 9, 2, 1, default);
        var job = Assert.Single(page.Items);
        Assert.Equal(42, job.Id);
        var step = Assert.Single(job.Steps!);
        Assert.NotNull(step.Started);
        Assert.Null(step.Completed);
        Assert.Null(page.Next);
        await Assert.ThrowsAsync<InvalidOperationException>(() => github.FetchRunJobsAsync("example/project", 9, 3, 1, default));
    }

    [Theory]
    [InlineData(2, 1, "next", 3, false)]
    [InlineData(2, 25, "prev", null, false)]
    [InlineData(10000, 1, "next", null, true)]
    public async Task LinkHeaderWinsOverPageSize(int page, int count, string relation, int? next, bool truncated) {
        using var github = new GitHubDashboardService("fixture", new Replies(_ => {
            var response = new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    total_count = 100, workflow_runs = Enumerable.Range(1, count).Select(id => new {
                        id, name = new string('a', 254) + "\U0001f600123", run_attempt = 1, status = "completed"
                    })
                }))
            };
            response.Headers.Add("Link", "<https://example.test/>; rel=\"" + relation + "\"");
            return response;
        }));
        var result = await github.FetchRunsAsync("example/project", page, null, null, null, null, default);
        Assert.Equal(next, result.Next);
        Assert.Equal(truncated, result.Truncated);
        Assert.Equal(new string('a', 254) + "\u2026", result.Items[0].Name);
    }

    [Theory]
    [InlineData("completed", 1000, "prev", null, true)]
    [InlineData("completed", 1500, null, null, true)]
    [InlineData("completed", 1500, "next", 41, true)]
    [InlineData(null, 1500, "next", 41, false)]
    [InlineData("completed", 999, "prev", null, false)]
    public async Task FilteredSearchCapIsDistinctFromPagination(string? status, int total, string? relation, int? next, bool truncated) {
        using var github = new GitHubDashboardService("fixture", new Replies(_ => {
            var response = new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    total_count = total, workflow_runs = Enumerable.Range(976, Math.Min(25, total - 975)).Select(id => new {
                        id, name = "ci", run_attempt = 1, status = "completed"
                    })
                }))
            };
            if (relation is not null) response.Headers.Add("Link", "<https://example.test/>; rel=\"" + relation + "\"");
            return response;
        }));
        var page = await github.FetchRunsAsync("example/project", 40, null, null, status, null, default);
        Assert.Equal(next, page.Next);
        Assert.Equal(truncated, page.Truncated);
    }

    [Fact]
    public async Task ExactAttemptIsVerifiedEvenForACompletedRun() {
        using var github = new GitHubDashboardService("fixture", new Replies(request => {
            Assert.Contains("/runs/9/attempts/", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new {
                    id = 9, run_attempt = 3, workflow_id = 50, status = "completed", conclusion = "success"
                }))
            };
        }));
        Assert.Equal(50L, (await github.FetchRunAsync("example/project", 9, 3, default)).WorkflowId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => github.FetchRunAsync("example/project", 9, 2, default));
    }

    private static object Runner(long id, string status, bool? busy, params string[] labels) =>
        new { id, status, busy, labels = labels.Select(name => new { name }) };

    private static HttpResponseMessage Page(int total, IEnumerable<object> runners) =>
        new(HttpStatusCode.OK) {
            Content = new StringContent(JsonSerializer.Serialize(new { total_count = total, runners }), Encoding.UTF8, "application/json")
        };

    private sealed class Replies(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }
}
