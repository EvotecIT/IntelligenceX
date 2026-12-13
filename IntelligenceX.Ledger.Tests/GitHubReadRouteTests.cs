using System.Net;
using System.Text;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Telemetry.GitHub;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

/// <summary>The fallback from the GitHub App to the user's token for repositories the App can't see.</summary>
public sealed class GitHubReadRouteTests {
    private const string Refused = """{"errors":[{"type":"NOT_FOUND","path":["repository"],"message":"Could not resolve to a Repository"}]}""";
    private const string NoContents = """{"errors":[{"type":"FORBIDDEN","path":["repository","pullRequest","commits","nodes",0],"message":"Resource not accessible by integration"}]}""";
    private const string NoPullRequest = """{"errors":[{"type":"NOT_FOUND","path":["repository","pullRequest"],"message":"Could not resolve to a PullRequest"}]}""";

    [Theory]
    [InlineData(Refused)]
    [InlineData(NoContents)]
    public async Task ARepositoryTheAppCannotReadIsReadAsTheUserUntilTheAppIsDueAgain(string refusal) {
        var now = DateTimeOffset.UnixEpoch;
        var route = new GitHubReadRoute(() => now);
        int app = 0, user = 0;
        var asApp = false;
        Task<string> Read() => route.ReadAsync("example/private", () => { app++; asApp = true; return Client(refusal); },
            () => { user++; asApp = false; return Client("{}"); }, async github => {
                if (asApp) await github.FetchPullRequestReadinessAsync("example/private", 7);
                return "read";
            });

        Assert.Equal("read", await Read());
        Assert.Equal((1, 1), (app, user));
        Assert.Equal("read", await Read());
        Assert.Equal((1, 2), (app, user));
        now += GitHubReadRoute.RetryApp;
        Assert.Equal("read", await Read());
        Assert.Equal((2, 3), (app, user));
    }

    [Fact]
    public async Task TheAppIsTriedAgainWhenTheUserLosesAccess() {
        var route = new GitHubReadRoute(() => DateTimeOffset.UnixEpoch);
        string app = Refused, user = "{}", body = "";
        Task<string> Read() => route.ReadAsync("example/private", () => Client(body = app), () => Client(body = user), async github => {
            if (body == Refused) await github.FetchPullRequestReadinessAsync("example/private", 7);
            return body;
        });
        await Read();
        (app, user) = ("{ }", Refused);
        Assert.Equal("{ }", await Read());
    }

    [Theory]
    [InlineData(NoPullRequest, true)]
    [InlineData(Refused, false)]
    public async Task OnlyAnUnreadableRepositoryWithAUserTokenFallsBack(string answer, bool userToken) {
        var user = 0;
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => new GitHubReadRoute().ReadAsync("example/private",
            () => Client(answer), userToken ? () => { user++; return Client("{}"); } : null,
            github => github.FetchPullRequestReadinessAsync("example/private", 7)));
        Assert.Equal(0, user);
        Assert.Equal(answer == Refused, error is GitHubRepositoryAccessException);
    }

    private static GitHubDashboardService Client(string body) =>
        new("token", new Fixed(body));

    private sealed class Fixed(string body) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
