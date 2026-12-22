using System.Net;
using IntelligenceX.Chat.Client;
using Xunit;

namespace IntelligenceX.Chat.Tests;

public sealed class LocalModelServersTests {
    [Theory]
    [InlineData(HttpStatusCode.OK, (int)ModelServerState.Available, true)]
    [InlineData(HttpStatusCode.NoContent, (int)ModelServerState.Available, true)]
    [InlineData(HttpStatusCode.Unauthorized, (int)ModelServerState.NeedsKey, true)]
    [InlineData(HttpStatusCode.Forbidden, (int)ModelServerState.NeedsKey, true)]
    [InlineData(HttpStatusCode.BadRequest, (int)ModelServerState.Unavailable, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, (int)ModelServerState.Unavailable, false)]
    public void An_answer_tells_whether_a_server_is_there(HttpStatusCode status, int state, bool answers) {
        Assert.Equal((ModelServerState)state, LocalModelServers.Classify(status));
        Assert.Equal(answers, LocalModelServers.Answers((ModelServerState)state));
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434", "http://127.0.0.1:11434/v1/models")]
    [InlineData("http://127.0.0.1:1234/v1", "http://127.0.0.1:1234/v1/models")]
    [InlineData("https://models.example.com/api/v1/?key=x", "https://models.example.com/api/v1/models")]
    public void The_model_list_is_found_with_and_without_the_version_in_the_address(string address, string expected) =>
        Assert.Equal(expected, LocalModelServers.ModelsUrl(address));
}
