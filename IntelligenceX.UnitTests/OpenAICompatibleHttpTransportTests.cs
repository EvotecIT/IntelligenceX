using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.Chat;
using IntelligenceX.OpenAI.CompatibleHttp;
using IntelligenceX.OpenAI.ToolCalling;
using Xunit;

namespace IntelligenceX.UnitTests;

public sealed class OpenAICompatibleHttpTransportTests {
    [Fact]
    public async Task ListModelsAsync_BasicAuthMode_SendsBasicAuthorizationHeader() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [{ "id": "local-model", "object": "model" }],
                  "object": "list"
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:11434",
            AllowInsecureHttp = true,
            AuthMode = OpenAICompatibleHttpAuthMode.Basic,
            BasicUsername = "alice@example.test",
            BasicPassword = "secret",
            Streaming = false
        }, http);

        _ = await transport.ListModelsAsync(CancellationToken.None);

        var auth = Assert.Single(handler.AuthorizationHeaders);
        var expectedToken = Convert.ToBase64String(Encoding.UTF8.GetBytes("alice@example.test:secret"));
        Assert.Equal("Basic " + expectedToken, auth);
    }

    [Theory]
    [InlineData("""{"error":{"code":400,"message":"too long","type":"exceed_context_size_error","n_ctx":8192}}""")]
    [InlineData("""{"error":{"message":"too long","code":"context_length_exceeded"}}""")]
    [InlineData("""{"error":"Error in iterating prediction stream: request (89410 tokens) exceeds the available context size (8192 tokens), try increasing it"}""")]
    public async Task RequestLongerThanTheModelsContext_SaysSo(string answer) {
        using var http = new HttpClient(new StubHandler().RespondJson(HttpStatusCode.BadRequest, answer));
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234", AllowInsecureHttp = true, Streaming = false
        }, http);
        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartTurnAsync(
            thread.Id, ChatInput.FromText("hello"), new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None));

        Assert.Contains("larger context", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectionThatNeverFinishes_StillReportsItsStatus() {
        using var http = new HttpClient(new StalledRejection());
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234", AllowInsecureHttp = true, Streaming = false
        }, http);
        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);

        var turn = transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);

        Assert.Same(turn, await Task.WhenAny(turn, Task.Delay(TimeSpan.FromSeconds(30))));
        await Assert.ThrowsAsync<HttpRequestException>(() => turn);
    }

    private sealed class StalledRejection : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(new Stalled()) });

        private sealed class Stalled : System.IO.MemoryStream {
            public override bool CanSeek => false;
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => new TaskCompletionSource<int>().Task;
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(new TaskCompletionSource<int>().Task);
        }
    }

    [Fact]
    public async Task ListModelsAsync_NoneAuthMode_DoesNotSendAuthorizationHeader() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [{ "id": "local-model", "object": "model" }],
                  "object": "list"
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:11434",
            AllowInsecureHttp = true,
            AuthMode = OpenAICompatibleHttpAuthMode.None,
            ApiKey = "should-not-be-used",
            Streaming = false
        }, http);

        _ = await transport.ListModelsAsync(CancellationToken.None);

        var auth = Assert.Single(handler.AuthorizationHeaders);
        Assert.Null(auth);
    }

    [Fact]
    public async Task ListModelsAsync_LmStudioCatalogOverlay_OnlyEnrichesPrimaryModels() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    { "id": "google/gemma-3-4b", "object": "model", "owned_by": "organization_owner" }
                  ],
                  "object": "list"
                }
                """)
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    {
                      "id": "google/gemma-3-4b",
                      "object": "model",
                      "state": "loaded",
                      "arch": "gemma3",
                      "quantization": "Q4_K_M",
                      "max_context_length": 131072,
                      "loaded_context_length": 4096,
                      "capabilities": ["tool_use"]
                    },
                    {
                      "id": "openai/gpt-oss-20b",
                      "object": "model",
                      "state": "not-loaded",
                      "arch": "gpt-oss",
                      "quantization": "MXFP4"
                    }
                  ],
                  "object": "list"
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234/v1",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var result = await transport.ListModelsAsync(CancellationToken.None);
        Assert.Single(result.Models);

        var gemma = Assert.Single(result.Models, m => string.Equals(m.Model, "google/gemma-3-4b", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("loaded", gemma.RuntimeState);
        Assert.Equal("gemma3", gemma.Architecture);
        Assert.Equal("Q4_K_M", gemma.Quantization);
        Assert.Equal(131072, gemma.MaxContextLength);
        Assert.Equal(4096, gemma.LoadedContextLength);
        Assert.Contains("tool_use", gemma.Capabilities, StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain(result.Models, m => string.Equals(m.Model, "openai/gpt-oss-20b", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains(handler.RequestUris, uri => string.Equals(uri.AbsolutePath, "/v1/models", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.RequestUris, uri => string.Equals(uri.AbsolutePath, "/api/v0/models", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ListModelsAsync_LmStudioCatalog_StaysUnderTheConfiguredPath() {
        const string models = """{ "data": [ { "id": "local", "object": "model" } ], "object": "list" }""";
        var handler = new StubHandler().RespondJson(HttpStatusCode.OK, models).RespondJson(HttpStatusCode.OK, models);
        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "https://lmstudio.example.com/tenant-a/v1",
            Streaming = false
        }, http);

        await transport.ListModelsAsync(CancellationToken.None);

        Assert.Equal(["/tenant-a/v1/models", "/tenant-a/api/v0/models"], handler.RequestUris.Select(static uri => uri.AbsolutePath));
    }

    [Fact]
    public async Task ListModelsAsync_NonLmStudioBaseUrl_DoesNotProbeLmStudioCatalog() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    { "id": "llama3.1", "object": "model", "owned_by": "ollama" }
                  ],
                  "object": "list"
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:11434",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var result = await transport.ListModelsAsync(CancellationToken.None);
        var only = Assert.Single(result.Models);
        Assert.Equal("llama3.1", only.Model);
        Assert.Single(handler.RequestUris);
        Assert.Equal("/v1/models", handler.RequestUris[0].AbsolutePath);
    }

    [Fact]
    public async Task ListModelsAsync_LmStudioCatalogOverlay_PropagatesCancellation() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    { "id": "google/gemma-3-4b", "object": "model" }
                  ],
                  "object": "list"
                }
                """)
            .RespondCanceled();

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234/v1",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.ListModelsAsync(CancellationToken.None));
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains(handler.RequestUris, uri => string.Equals(uri.AbsolutePath, "/v1/models", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.RequestUris, uri => string.Equals(uri.AbsolutePath, "/api/v0/models", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ListModelsAsync_LmStudioCatalogOverlay_PropagatesCancellationDuringContentRead() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    { "id": "google/gemma-3-4b", "object": "model" }
                  ],
                  "object": "list"
                }
                """)
            .RespondCanceledContent();

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234/v1",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.ListModelsAsync(CancellationToken.None));
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains(handler.RequestUris, uri => string.Equals(uri.AbsolutePath, "/v1/models", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.RequestUris, uri => string.Equals(uri.AbsolutePath, "/api/v0/models", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ListModelsAsync_LmStudioCatalogOverlay_PropagatesPreCanceledToken() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    { "id": "google/gemma-3-4b", "object": "model" }
                  ],
                  "object": "list"
                }
                """)
            .RespondJson(HttpStatusCode.OK, """
                {
                  "data": [
                    { "id": "google/gemma-3-4b", "object": "model", "state": "loaded" }
                  ],
                  "object": "list"
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234/v1",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.ListModelsAsync(cts.Token));
    }

    [Fact]
    public async Task ToolCalls_Are_Emitted_In_ToolCallParser_Shape() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_1",
                  "choices": [
                    {
                      "index": 0,
                      "message": {
                        "role": "assistant",
                        "content": null,
                        "tool_calls": [
                          {
                            "id": "call_1",
                            "type": "function",
                            "function": {
                              "name": "get_weather",
                              "arguments": "{\"city\":\"Paris\"}"
                            }
                          }
                        ]
                      }
                    }
                  ],
                  "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:11434",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);
        var turn = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions {
            Model = "local-model"
        }, null, null, null, CancellationToken.None);

        var calls = ToolCallParser.Extract(turn);
        Assert.Single(calls);
        Assert.Equal("call_1", calls[0].CallId);
        Assert.Equal("get_weather", calls[0].Name);
        Assert.NotNull(calls[0].Arguments);
        Assert.Equal("Paris", calls[0].Arguments!.GetString("city"));
    }

    [Fact]
    public async Task ToolOutputs_Are_Sent_As_RoleTool_With_ToolCallId() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_1",
                  "choices": [
                    {
                      "index": 0,
                      "message": {
                        "role": "assistant",
                        "content": null,
                        "tool_calls": [
                          { "id": "call_1", "type": "function", "function": { "name": "do_it", "arguments": "{}" } }
                        ]
                      }
                    }
                  ]
                }
                """)
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_2",
                  "choices": [
                    { "index": 0, "message": { "role": "assistant", "content": "ok" } }
                  ]
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://localhost:11434",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);
        var first = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);
        var call = Assert.Single(ToolCallParser.Extract(first));

        var input = new ChatInput()
            .AddToolOutput(call.CallId, "{\"ok\":true}")
            .AddText("continue");

        _ = await transport.StartTurnAsync(thread.Id, input, new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);

        Assert.True(handler.RequestBodies.Count >= 2);
        var secondBody = handler.RequestBodies[1];
        using var doc = JsonDocument.Parse(secondBody);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.True(messages.GetArrayLength() >= 2);
        var lastIndex = messages.GetArrayLength() - 1;
        var toolMsg = messages[lastIndex - 1];
        var userMsg = messages[lastIndex];
        Assert.Equal("tool", toolMsg.GetProperty("role").GetString());
        Assert.Equal(call.CallId, toolMsg.GetProperty("tool_call_id").GetString());
        Assert.Equal("{\"ok\":true}", toolMsg.GetProperty("content").GetString());
        Assert.Equal("user", userMsg.GetProperty("role").GetString());
        Assert.Equal("continue", userMsg.GetProperty("content").GetString());
    }

    [Fact]
    public async Task SyntheticToolCalls_Are_Sent_Before_ToolOutputs() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_1",
                  "choices": [
                    { "index": 0, "message": { "role": "assistant", "content": "ready" } }
                  ]
                }
                """)
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_2",
                  "choices": [
                    { "index": 0, "message": { "role": "assistant", "content": "ok" } }
                  ]
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://localhost:11434",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);
        _ = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);

        var input = new ChatInput()
            .AddToolCall("host_next_action_1", "ad_scope_discovery", "{\"discovery_fallback\":\"current_forest\"}")
            .AddToolOutput("host_next_action_1", "{\"ok\":true}")
            .AddText("continue");

        _ = await transport.StartTurnAsync(thread.Id, input, new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);

        Assert.True(handler.RequestBodies.Count >= 2);
        var secondBody = handler.RequestBodies[1];
        using var doc = JsonDocument.Parse(secondBody);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.True(messages.GetArrayLength() >= 3);
        var lastIndex = messages.GetArrayLength() - 1;
        var assistantToolCallMsg = messages[lastIndex - 2];
        var toolMsg = messages[lastIndex - 1];
        var userMsg = messages[lastIndex];

        Assert.Equal("assistant", assistantToolCallMsg.GetProperty("role").GetString());
        var toolCalls = assistantToolCallMsg.GetProperty("tool_calls");
        Assert.Equal(1, toolCalls.GetArrayLength());
        var syntheticCall = toolCalls[0];
        Assert.Equal("host_next_action_1", syntheticCall.GetProperty("id").GetString());
        Assert.Equal("ad_scope_discovery", syntheticCall.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"discovery_fallback\":\"current_forest\"}", syntheticCall.GetProperty("function").GetProperty("arguments").GetString());

        Assert.Equal("tool", toolMsg.GetProperty("role").GetString());
        Assert.Equal("host_next_action_1", toolMsg.GetProperty("tool_call_id").GetString());
        Assert.Equal("{\"ok\":true}", toolMsg.GetProperty("content").GetString());

        Assert.Equal("user", userMsg.GetProperty("role").GetString());
        Assert.Equal("continue", userMsg.GetProperty("content").GetString());
    }

    [Fact]
    public async Task ReplayMessages_Deduplicate_DuplicateToolCallIds_ToSinglePair() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_1",
                  "choices": [
                    {
                      "index": 0,
                      "message": {
                        "role": "assistant",
                        "content": null,
                        "tool_calls": [
                          { "id": "call_dup", "type": "function", "function": { "name": "do_it", "arguments": "{}" } }
                        ]
                      }
                    }
                  ]
                }
                """)
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_2",
                  "choices": [
                    { "index": 0, "message": { "role": "assistant", "content": "ok" } }
                  ]
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://localhost:11434",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);
        var first = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);
        var firstCall = Assert.Single(ToolCallParser.Extract(first));

        var replayInput = new ChatInput()
            .AddToolCall(firstCall.CallId, firstCall.Name, "{}")
            .AddToolOutput(firstCall.CallId, """{"ok":true}""")
            .AddText("continue");

        _ = await transport.StartTurnAsync(thread.Id, replayInput, new ChatOptions { Model = "local-model" }, null, null, null, CancellationToken.None);

        Assert.True(handler.RequestBodies.Count >= 2);
        using var doc = JsonDocument.Parse(handler.RequestBodies[1]);
        var messages = doc.RootElement.GetProperty("messages");

        var callCount = 0;
        var outputCount = 0;
        for (var i = 0; i < messages.GetArrayLength(); i++) {
            var msg = messages[i];
            var role = msg.GetProperty("role").GetString() ?? string.Empty;
            if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase)
                && msg.TryGetProperty("tool_calls", out var toolCalls)) {
                for (var j = 0; j < toolCalls.GetArrayLength(); j++) {
                    var toolCall = toolCalls[j];
                    var id = toolCall.GetProperty("id").GetString() ?? string.Empty;
                    if (string.Equals(id, firstCall.CallId, StringComparison.OrdinalIgnoreCase)) {
                        callCount++;
                    }
                }
            } else if (string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase)
                       && msg.TryGetProperty("tool_call_id", out var toolCallId)) {
                var id = toolCallId.GetString() ?? string.Empty;
                if (string.Equals(id, firstCall.CallId, StringComparison.OrdinalIgnoreCase)) {
                    outputCount++;
                }
            }
        }

        Assert.Equal(1, callCount);
        Assert.Equal(1, outputCount);
    }

    [Fact]
    public async Task ChatCompletions_ContentArray_Is_Projected_To_TextOutput() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_1",
                  "choices": [
                    {
                      "index": 0,
                      "message": {
                        "role": "assistant",
                        "content": [
                          { "type": "output_text", "text": "Hello from LM Studio." }
                        ]
                      }
                    }
                  ],
                  "usage": { "prompt_tokens": 2, "completion_tokens": 4, "total_tokens": 6 }
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234/v1",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var thread = await transport.StartThreadAsync("openai/gpt-oss-20b", null, null, null, CancellationToken.None);
        var turn = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions {
            Model = "openai/gpt-oss-20b"
        }, null, null, null, CancellationToken.None);

        var text = EasyChatResult.FromTurn(turn).Text;
        Assert.Equal("Hello from LM Studio.", text);
    }

    [Fact]
    public async Task Streaming_ContentArray_Deltas_Are_Projected_To_TextOutput() {
        var handler = new StubHandler()
            .RespondSse("""
                data: {"choices":[{"delta":{"content":[{"type":"output_text","text":"Hello "}]}}]}

                data: {"choices":[{"delta":{"content":[{"type":"output_text","text":"world"}]}}]}

                data: [DONE]

                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:1234/v1",
            AllowInsecureHttp = true,
            Streaming = true
        }, http);

        var thread = await transport.StartThreadAsync("openai/gpt-oss-20b", null, null, null, CancellationToken.None);
        var turn = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions {
            Model = "openai/gpt-oss-20b"
        }, null, null, null, CancellationToken.None);

        var text = EasyChatResult.FromTurn(turn).Text;
        Assert.Equal("Hello world", text);
    }

    [Fact]
    public async Task Instructions_Are_Sent_As_System_Message_And_Stream_Flag_Respects_Options() {
        var handler = new StubHandler()
            .RespondJson(HttpStatusCode.OK, """
                {
                  "id": "chatcmpl_1",
                  "choices": [
                    { "index": 0, "message": { "role": "assistant", "content": "hi" } }
                  ]
                }
                """);

        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new OpenAICompatibleHttpOptions {
            BaseUrl = "http://127.0.0.1:11434",
            AllowInsecureHttp = true,
            Streaming = false
        }, http);

        var thread = await transport.StartThreadAsync("local-model", null, null, null, CancellationToken.None);
        _ = await transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"), new ChatOptions {
            Model = "local-model",
            Instructions = "You are a test system."
        }, null, null, null, CancellationToken.None);

        var body = Assert.Single(handler.RequestBodies);
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
        var messages = doc.RootElement.GetProperty("messages");
        Assert.True(messages.GetArrayLength() >= 2);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("You are a test system.", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("hello", messages[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(false, "stop", "completed")]
    [InlineData(false, "length", "incomplete")]
    [InlineData(true, "stop", "completed")]
    [InlineData(true, "length", "incomplete")]
    [InlineData(false, null, "completed")]
    [InlineData(true, null, "completed")]
    [InlineData(false, "omitted", "completed")]
    [InlineData(true, "omitted", "completed")]
    [InlineData(false, "content_filter", "incomplete")]
    [InlineData(true, "unknown", "incomplete")]
    public async Task InlineImagesSchemaAndCompletionReasonReachTheWire(bool streaming, string? reason, string expectedStatus) {
        var handler = new StubHandler();
        if (reason == "omitted") {
            if (streaming) handler.RespondSse("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"{}\"}}]}\n\ndata: [DONE]\n\n");
            else handler.RespondJson(HttpStatusCode.OK, "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"{}\"}}]}");
        }
        else if (streaming) handler.RespondSse("data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta = new { content = "{}" }, finish_reason = (string?)null } } })
            + "\n\ndata: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta = (object?)null, finish_reason = reason } } }) + "\n\ndata: [DONE]\n\n");
        else handler.RespondJson(HttpStatusCode.OK, JsonSerializer.Serialize(new {
            choices = new[] { new { index = 0, message = new { role = "assistant", content = "{}" }, finish_reason = reason } }
        }));
        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new() {
            BaseUrl = "http://127.0.0.1:11434", AllowInsecureHttp = true, Streaming = streaming
        }, http);
        var input = ChatInput.FromText("Read this page");
        input.AddImageBytes(new byte[] { 1, 2, 3 }, "image/png", 3);
        var thread = await transport.StartThreadAsync("vision", null, null, null, CancellationToken.None);
        var turn = await transport.StartTurnAsync(thread.Id, input, new ChatOptions {
            Model = "vision", ResponseFormat = new ChatResponseFormat("document", "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"), MaxResponseBytes = 4096
        }, null, null, null, CancellationToken.None);
        Assert.Equal(expectedStatus, turn.Status);
        using var json = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        var content = json.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("Read this page", content[0].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64,AQID", content[1].GetProperty("image_url").GetProperty("url").GetString());
        var format = json.RootElement.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("json_schema").GetProperty("strict").GetBoolean());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ResponseBudgetRejectsOversizedJsonSseAndErrors(bool streaming, bool error) {
        var handler = new StubHandler();
        if (streaming) handler.RespondSse("data: " + new string('x', 5000) + "\n\n");
        else handler.RespondJson(error ? HttpStatusCode.BadRequest : HttpStatusCode.OK, new string('x', 5000));
        using var http = new HttpClient(handler);
        using var transport = new OpenAICompatibleHttpTransport(new() {
            BaseUrl = "http://127.0.0.1:11434", AllowInsecureHttp = true, Streaming = streaming
        }, http);
        var thread = await transport.StartThreadAsync("model", null, null, null, CancellationToken.None);
        Task Run() => transport.StartTurnAsync(thread.Id, ChatInput.FromText("hello"),
            new ChatOptions { Model = "model", MaxResponseBytes = 1024 }, null, null, null, CancellationToken.None);
        if (error) Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<HttpRequestException>(Run)).StatusCode);
        else await Assert.ThrowsAsync<InvalidDataException>(Run);
    }

    private sealed class StubHandler : HttpMessageHandler {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        public List<Uri> RequestUris { get; } = new();
        public List<string> RequestBodies { get; } = new();
        public List<string?> AuthorizationHeaders { get; } = new();

        public StubHandler RespondJson(HttpStatusCode status, string json) {
            _responses.Enqueue((req, ct) => Task.FromResult(new HttpResponseMessage(status) {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            }));
            return this;
        }

        public StubHandler RespondSse(string payload) {
            _responses.Enqueue((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(payload, Encoding.UTF8, "text/event-stream")
            }));
            return this;
        }

        public StubHandler RespondCanceled() {
            _responses.Enqueue((req, ct) => Task.FromException<HttpResponseMessage>(new OperationCanceledException(ct)));
            return this;
        }

        public StubHandler RespondCanceledContent() {
            _responses.Enqueue((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new CanceledReadContent()
            }));
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            cancellationToken.ThrowIfCancellationRequested();

            RequestUris.Add(request.RequestUri ?? new Uri("about:blank"));
            AuthorizationHeaders.Add(request.Headers.Authorization is null
                ? null
                : request.Headers.Authorization.Scheme + " " + request.Headers.Authorization.Parameter);
            if (request.Content is not null) {
                RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            if (_responses.Count == 0) {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) {
                    Content = new StringContent("{\"error\":\"no response queued\"}", Encoding.UTF8, "application/json")
                };
            }

            return await _responses.Dequeue()(request, cancellationToken);
        }
    }

    private sealed class CanceledReadContent : HttpContent {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) {
            return Task.FromException(new OperationCanceledException());
        }

        protected override bool TryComputeLength(out long length) {
            length = 0;
            return false;
        }
    }
}
