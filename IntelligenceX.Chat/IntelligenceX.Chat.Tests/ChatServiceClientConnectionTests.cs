using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Abstractions.Serialization;
using IntelligenceX.Chat.Client;
using Xunit;

namespace IntelligenceX.Chat.Tests;

/// <summary>Checks that requests always end, whatever the service or the caller does to the connection.</summary>
public sealed class ChatServiceClientConnectionTests {
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DisposeEndsSentAndQueuedRequestsWhenTheServiceIsNotReading() {
        var (server, client) = await ConnectAsync();
        await using var pipe = server;

        // Nothing reads the pipe: the first request waits for the service, the second one for the first.
        var sent = client.RequestAsync<ToolListMessage>(ListTools("sent"), CancellationToken.None);
        var queued = client.RequestAsync<ToolListMessage>(ListTools("queued"), CancellationToken.None);

        await client.DisposeAsync().AsTask().WaitAsync(Limit);

        await AssertDisconnectedAsync(queued);
        await AssertDisconnectedAsync(sent);
        await AssertDisconnectedAsync(client.RequestAsync<ToolListMessage>(ListTools("late"), CancellationToken.None));
    }

    [Fact]
    public async Task RequestCanceledWhilePartlySentDoesNotSwallowTheNextOne() {
        var (server, client) = await ConnectAsync();
        await using var pipe = server;
        await using var connection = client;
        using var cancellation = new CancellationTokenSource();

        var canceled = client.RequestAsync<ChatResultMessage>(
            new ChatRequest { RequestId = "canceled", Text = new string('x', 100_000) }, cancellation.Token);
        var start = new byte[100];
        var received = await pipe.ReadAsync(start).AsTask().WaitAsync(Limit);
        Assert.True(received > 0);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Limit));

        var next = client.RequestAsync<ToolListMessage>(ListTools("next"), CancellationToken.None);
        var service = ReplyToToolListAsync(pipe, Encoding.UTF8.GetString(start, 0, received));
        Assert.Equal("next", (await next.WaitAsync(Limit)).RequestId);
        await service.WaitAsync(Limit);
    }

    [Fact]
    public async Task FailingMessageHandlerDoesNotLoseTheReply() {
        var (server, client) = await ConnectAsync();
        await using var pipe = server;
        await using var connection = client;
        client.MessageReceived += _ => throw new InvalidOperationException("Handler failure");

        var request = client.RequestAsync<ToolListMessage>(ListTools("request"), CancellationToken.None);
        var service = ReplyToToolListAsync(pipe);
        Assert.Equal("request", (await request.WaitAsync(Limit)).RequestId);
        await service.WaitAsync(Limit);
        Assert.False(client.IsDisconnected);
    }

    private static async Task<(NamedPipeServerStream Server, ChatServiceClient Client)> ConnectAsync() {
        var name = "ix-client-connection-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new ChatServiceClient();
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(name, CancellationToken.None)).WaitAsync(Limit);
        return (server, client);
    }

    /// <summary>Reads lines like the service, skipping blank and invalid ones, and answers the first tool list request.</summary>
    private static async Task ReplyToToolListAsync(Stream pipe, string alreadyReceived = "") {
        using var reader = new StreamReader(pipe, leaveOpen: true);
        while (await reader.ReadLineAsync() is { } line) {
            var text = alreadyReceived + line;
            alreadyReceived = "";
            if (string.IsNullOrWhiteSpace(text)) {
                continue;
            }
            ChatServiceRequest? request;
            try {
                request = JsonSerializer.Deserialize(text, ChatServiceJsonContext.Default.ChatServiceRequest);
            } catch (JsonException) {
                continue;
            }
            if (request is ListToolsRequest) {
                ChatServiceMessage reply = new ToolListMessage { Kind = ChatServiceMessageKind.Response, RequestId = request.RequestId, Tools = [] };
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(reply, ChatServiceJsonContext.Default.ChatServiceMessage) + "\n"));
                return;
            }
        }
    }

    private static ListToolsRequest ListTools(string id) => new() { RequestId = id };

    private static async Task AssertDisconnectedAsync(Task request) {
        var error = await Record.ExceptionAsync(() => request.WaitAsync(Limit));
        Assert.True(error is IOException, "Expected the request to end as disconnected, got: " + (error?.GetType().Name ?? "success"));
    }
}
