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
