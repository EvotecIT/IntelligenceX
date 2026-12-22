using System.Net;
using System.Net.Sockets;
using System.Text;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.Auth;
using Xunit;

namespace IntelligenceX.UnitTests;

public sealed class OAuthRefreshRefusalTests {
    [Theory]
    [InlineData(400, true)]
    [InlineData(401, true)]
    [InlineData(503, false)]
    public async Task ARefusedRefreshTokenAsksForANewSignInButAnOutageDoesNot(int status, bool signInAgain) {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var config = OAuthConfig.FromEnvironment();
        config.TokenUrl = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/token";
        var answer = AnswerOnceAsync(listener, status);

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => new OAuthLoginService().RefreshAsync(config,
            new AuthBundle("openai-codex", "fixture-access", "fixture-refresh", DateTimeOffset.UtcNow)));

        await answer;
        Assert.Equal(signInAgain, error is OpenAIAuthenticationRequiredException);
        Assert.Contains("(" + status + ")", error.Message);
    }

    private static async Task AnswerOnceAsync(TcpListener listener, int status) {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var buffer = new byte[4096];
        var request = "";
        while (!request.Contains("fixture-refresh")) {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            request += Encoding.ASCII.GetString(buffer, 0, read);
        }
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " X\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"));
    }
}
