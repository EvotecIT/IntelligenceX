using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.Auth;
using IntelligenceX.OpenAI.Live;
using IntelligenceX.OpenAI.Native;

namespace IntelligenceX.Tests;

internal static partial class Program {
    private const string LiveVideoOffer =
        "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=sendonly\r\n";

    private static void TestLiveSessionCarriesModelVideoOfferAndOAuth() {
        var handler = new RecordingLiveHandler(
            HttpStatusCode.Created,
            """{"session":{"id":"live_123"},"transport":{"type":"webrtc","sdp":"answer-sdp"}}""");
        using var httpClient = new HttpClient(handler);
        using var client = new OpenAILiveClient(
            new OpenAILiveOptions(),
            LiveChatGptOptions(),
            httpClient,
            ownsHttpClient: false);

        var answer = client.CreateWebRtcSessionAsync(LiveVideoOffer, new OpenAILiveSessionOptions {
            Instructions = "Describe what you see.",
            SpeechEagerness = OpenAILiveSpeechEagerness.Low,
            Delegation = new OpenAILiveDelegation {
                Type = OpenAILiveDelegationType.Responses,
                ResponsesModel = "gpt-6-luna"
            },
            SendsVideo = true
        }).GetAwaiter().GetResult();

        AssertEqual("live_123", answer.SessionId, "Live session id");
        AssertEqual("answer-sdp", answer.Sdp, "Live SDP answer");
        AssertEqual("https://api.openai.com/v1/live/sessions", handler.Url, "Live sessions endpoint");
        AssertEqual("oauth-access-token", handler.AuthorizationParameter, "Live OAuth access token");
        AssertEqual("account-123", handler.AccountId, "Live OAuth account header");

        using var body = JsonDocument.Parse(handler.Body ?? "{}");
        var session = body.RootElement.GetProperty("session");
        AssertEqual("gpt-live-1.2", session.GetProperty("model").GetString(), "Live default model");
        AssertEqual("Describe what you see.", session.GetProperty("instructions").GetString(), "Live instructions");
        AssertEqual("marin", session.GetProperty("audio").GetProperty("output").GetProperty("voice").GetString(), "Live voice");
        AssertEqual("low", session.GetProperty("speech_eagerness").GetString(), "Live speech eagerness");
        var delegation = session.GetProperty("delegation");
        AssertEqual("responses", delegation.GetProperty("type").GetString(), "Live delegation type");
        AssertEqual("gpt-6-luna", delegation.GetProperty("responses").GetProperty("model").GetString(), "Live delegation model");
        var transport = body.RootElement.GetProperty("transport");
        AssertEqual("webrtc", transport.GetProperty("type").GetString(), "Live transport type");
        AssertEqual(LiveVideoOffer, transport.GetProperty("sdp").GetString(), "Live SDP offer");
    }

    private static void TestLiveVideoNeedsVideoModelAndVideoOffer() {
        var handler = new RecordingLiveHandler(HttpStatusCode.Created, "{}");
        using var httpClient = new HttpClient(handler);
        using var client = new OpenAILiveClient(
            new OpenAILiveOptions { ApiKey = "sk-test" },
            LiveChatGptOptions(),
            httpClient,
            ownsHttpClient: false);

        AssertThrows<ArgumentException>(
            () => client.CreateWebRtcSessionAsync(LiveVideoOffer, new OpenAILiveSessionOptions {
                Model = "gpt-live-1.1",
                SendsVideo = true
            }).GetAwaiter().GetResult(),
            "Live video on an audio-only model");
        AssertThrows<ArgumentException>(
            () => client.CreateWebRtcSessionAsync("v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n", new OpenAILiveSessionOptions {
                SendsVideo = true
            }).GetAwaiter().GetResult(),
            "Live video without a video section");
        AssertEqual<string?>(null, handler.Url, "Invalid Live video requests are not sent");
        AssertEqual(true, OpenAIModelCatalog.SupportsLiveVideoInput("gpt-live-1.2"), "gpt-live-1.2 accepts video");
        AssertEqual(false, OpenAIModelCatalog.SupportsLiveVideoInput(OpenAIModelCatalog.DefaultRealtimeModel), "Realtime model is not a Live video model");
    }

    private static void TestLiveSessionUsesApiKeyAndReportsErrors() {
        var handler = new RecordingLiveHandler(
            HttpStatusCode.Forbidden,
            """{"error":{"message":"Live is not enabled for this project"}}""");
        using var httpClient = new HttpClient(handler);
        using var client = new OpenAILiveClient(
            new OpenAILiveOptions { ApiKey = " sk-test " },
            LiveChatGptOptions(),
            httpClient,
            ownsHttpClient: false);

        string message = string.Empty;
        try {
            client.CreateWebRtcSessionAsync("v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n", new OpenAILiveSessionOptions {
                Model = "gpt-live-1.1",
                Voice = null,
                Delegation = new OpenAILiveDelegation()
            }).GetAwaiter().GetResult();
            throw new InvalidOperationException("Expected the rejected Live session to throw.");
        } catch (InvalidOperationException ex) when (ex.Message.Contains("HTTP")) {
            message = ex.Message;
        }

        AssertContainsText(message, "HTTP 403", "Live error status");
        AssertContainsText(message, "Live is not enabled", "Live error detail");
        AssertEqual("sk-test", handler.AuthorizationParameter, "Live API key");
        AssertEqual<string?>(null, handler.AccountId, "Live API key sends no account header");
        using var body = JsonDocument.Parse(handler.Body ?? "{}");
        var session = body.RootElement.GetProperty("session");
        AssertEqual(false, session.TryGetProperty("audio", out _), "Live voice omitted");
        AssertEqual("client", session.GetProperty("delegation").GetProperty("type").GetString(), "Live client delegation");
    }

    private static void TestLiveClientKeepsTheValidatedEndpoint() {
        var handler = new RecordingLiveHandler(
            HttpStatusCode.Created,
            """{"transport":{"type":"webrtc","sdp":"answer-sdp"}}""");
        var options = new OpenAILiveOptions { ApiKey = "sk-test" };
        using var httpClient = new HttpClient(handler);
        using var client = new OpenAILiveClient(options, LiveChatGptOptions(), httpClient, ownsHttpClient: false);

        options.SessionsUrl = "http://example.test/v1/live/sessions";
        client.CreateWebRtcSessionAsync("v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n").GetAwaiter().GetResult();

        AssertEqual("https://api.openai.com/v1/live/sessions", handler.Url, "Live endpoint fixed at construction");
    }

    private static void TestLiveSessionSendsBuiltInAndCustomVoices() {
        var builtIn = OpenAILiveClient.BuildSessionPayload(new OpenAILiveSessionOptions {
            Voice = OpenAILiveVoices.Sandeul
        }, "v=0");
        using (var body = JsonDocument.Parse(builtIn)) {
            AssertEqual("sandeul", body.RootElement.GetProperty("session").GetProperty("audio")
                .GetProperty("output").GetProperty("voice").GetString(), "Live built-in voice");
        }

        var custom = OpenAILiveClient.BuildSessionPayload(new OpenAILiveSessionOptions {
            Voice = OpenAILiveVoices.Marin,
            CustomVoiceId = "voice_123"
        }, "v=0");
        using (var body = JsonDocument.Parse(custom)) {
            AssertEqual("voice_123", body.RootElement.GetProperty("session").GetProperty("audio")
                .GetProperty("output").GetProperty("voice").GetProperty("id").GetString(), "Live custom voice");
        }

        AssertEqual(10, OpenAILiveVoices.AddedInGptLive12.Count, "Voices added with GPT-Live-1.2");
        foreach (var voice in OpenAILiveVoices.AddedInGptLive12) {
            AssertEqual(true, ((ICollection<string>)OpenAILiveVoices.All).Contains(voice), "Added voice is built in: " + voice);
        }
    }

    private static OpenAINativeOptions LiveChatGptOptions() {
        return new OpenAINativeOptions {
            AuthStore = new TestRealtimeAuthStore(new AuthBundle(
                OpenAICodexDefaults.Provider,
                "oauth-access-token",
                "oauth-refresh-token",
                DateTimeOffset.UtcNow.AddHours(1)) {
                AccountId = "account-123"
            }),
            PersistCodexAuthJson = false,
            LoadCodexAuthJson = false
        };
    }

    private sealed class RecordingLiveHandler : HttpMessageHandler {
        private readonly HttpStatusCode _status;
        private readonly string _responseJson;

        internal RecordingLiveHandler(HttpStatusCode status, string responseJson) {
            _status = status;
            _responseJson = responseJson;
        }

        internal string? Url { get; private set; }
        internal string? AuthorizationParameter { get; private set; }
        internal string? AccountId { get; private set; }
        internal string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) {
            Url = request.RequestUri?.AbsoluteUri;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            AccountId = request.Headers.TryGetValues("ChatGPT-Account-ID", out var values)
                ? string.Join(",", values)
                : null;
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            return new HttpResponseMessage(_status) {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json")
            };
        }
    }
}
