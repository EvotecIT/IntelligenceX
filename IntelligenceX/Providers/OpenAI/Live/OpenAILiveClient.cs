using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Json;
using IntelligenceX.OpenAI.Auth;
using IntelligenceX.OpenAI.Native;

namespace IntelligenceX.OpenAI.Live;

/// <summary>
/// Configures GPT-Live session requests.
/// </summary>
public sealed class OpenAILiveOptions {
    /// <summary>Endpoint that exchanges a WebRTC offer for a Live session.</summary>
    public string SessionsUrl { get; set; } = "https://api.openai.com/v1/live/sessions";

    /// <summary>
    /// Optional OpenAI API key. When omitted, the client uses the configured ChatGPT OAuth bundle.
    /// </summary>
    public string? ApiKey { get; set; }

    internal void Validate() {
        if (!Uri.TryCreate(SessionsUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException("SessionsUrl must be an absolute HTTPS URL.", nameof(SessionsUrl));
        }
        var key = ApiKey?.Trim();
        ApiKey = string.IsNullOrWhiteSpace(key) ? null : key;
    }
}

/// <summary>
/// The SDP answer and session ID returned for a GPT-Live WebRTC session.
/// </summary>
public sealed class OpenAILiveWebRtcAnswer {
    internal OpenAILiveWebRtcAnswer(string? sessionId, string sdp) {
        SessionId = sessionId;
        Sdp = sdp;
    }

    /// <summary>Opaque Live session ID, such as <c>live_...</c>.</summary>
    public string? SessionId { get; }

    /// <summary>SDP answer to apply as the peer connection's remote description.</summary>
    public string Sdp { get; }
}

/// <summary>
/// Starts GPT-Live WebRTC sessions. Live has no short-lived client credential: the WebRTC offer
/// and session settings are sent with the caller's API key or ChatGPT OAuth token, and the
/// response carries the SDP answer. Run this where the credential is held, either the user's own
/// device or a trusted server that forwards the browser's offer.
/// </summary>
public sealed class OpenAILiveClient : IDisposable {
    private readonly OpenAILiveOptions _options;
    private readonly string _sessionsUrl;
    private readonly OpenAINativeOptions _chatGptOptions;
    private readonly OpenAINativeAuthManager _authManager;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    /// <summary>
    /// Initializes a GPT-Live client.
    /// </summary>
    /// <param name="options">Endpoint and API-key options.</param>
    /// <param name="chatGptOptions">ChatGPT OAuth bundle options used when no API key is supplied.</param>
    public OpenAILiveClient(OpenAILiveOptions? options = null, OpenAINativeOptions? chatGptOptions = null)
        : this(options, chatGptOptions, new HttpClient(), ownsHttpClient: true) {
    }

    internal OpenAILiveClient(
        OpenAILiveOptions? options,
        OpenAINativeOptions? chatGptOptions,
        HttpClient httpClient,
        bool ownsHttpClient) {
        _options = options ?? new OpenAILiveOptions();
        _chatGptOptions = chatGptOptions ?? new OpenAINativeOptions {
            PreferCurrentCodexSession = true
        };
        _options.Validate();
        _sessionsUrl = _options.SessionsUrl;
        _chatGptOptions.Validate();
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
        _authManager = new OpenAINativeAuthManager(_chatGptOptions);
    }

    /// <summary>
    /// Exchanges a WebRTC SDP offer for a GPT-Live session answer. For video, the offer must
    /// contain a send-only <c>m=video</c> section and <see cref="OpenAILiveSessionOptions.SendsVideo"/>
    /// must be set.
    /// </summary>
    public async Task<OpenAILiveWebRtcAnswer> CreateWebRtcSessionAsync(
        string sdpOffer,
        OpenAILiveSessionOptions? sessionOptions = null,
        CancellationToken cancellationToken = default) {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(sdpOffer)) {
            throw new ArgumentException("A WebRTC SDP offer is required.", nameof(sdpOffer));
        }
        var session = sessionOptions ?? new OpenAILiveSessionOptions();
        session.Validate();
        if (session.SendsVideo && !HasVideoSection(sdpOffer)) {
            throw new ArgumentException("The SDP offer has no video section.", nameof(sdpOffer));
        }

        var payload = BuildSessionPayload(session, sdpOffer);
        // Capture the sign-in generation before reading credentials, so a logout or account
        // change while this request is in flight cannot be refreshed and replayed.
        var authenticationOperation = _authManager.CaptureOperation();
        var authorization = await ResolveAuthorizationAsync(cancellationToken).ConfigureAwait(false);
        var response = await SendAsync(payload, authorization, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized && authorization.Bundle is not null) {
            var refreshed = await _authManager.RefreshAsync(authorization.Bundle, authenticationOperation, cancellationToken).ConfigureAwait(false);
            authorization = new LiveAuthorization(refreshed.AccessToken, refreshed.AccountId, refreshed);
            response = await SendAsync(payload, authorization, cancellationToken).ConfigureAwait(false);
        }
        if (!response.IsSuccess) {
            throw new InvalidOperationException(
                $"OpenAI Live session request failed with HTTP {(int)response.StatusCode}: {response.Content}");
        }
        return ParseAnswer(response.Content);
    }

    /// <inheritdoc />
    public void Dispose() {
        if (_disposed) {
            return;
        }
        _disposed = true;
        if (_ownsHttpClient) {
            _httpClient.Dispose();
        }
    }

    internal static string BuildSessionPayload(OpenAILiveSessionOptions session, string sdpOffer) {
        var sessionPayload = new JsonObject().Add("model", session.Model);
        if (!string.IsNullOrWhiteSpace(session.Instructions)) {
            sessionPayload.Add("instructions", session.Instructions);
        }
        if (!string.IsNullOrWhiteSpace(session.CustomVoiceId)) {
            sessionPayload.Add("audio", new JsonObject()
                .Add("output", new JsonObject()
                    .Add("voice", new JsonObject().Add("id", session.CustomVoiceId!.Trim()))));
        } else if (!string.IsNullOrWhiteSpace(session.Voice)) {
            sessionPayload.Add("audio", new JsonObject()
                .Add("output", new JsonObject().Add("voice", session.Voice!.Trim())));
        }
        if (session.SpeechEagerness is { } eagerness) {
            sessionPayload.Add("speech_eagerness", eagerness.ToString().ToLowerInvariant());
        }
        if (session.Store is { } store) {
            sessionPayload.Add("store", store);
        }
        if (session.Delegation is { } delegation) {
            var delegationPayload = new JsonObject();
            if (delegation.Type == OpenAILiveDelegationType.Responses) {
                var responses = new JsonObject().Add("model", delegation.ResponsesModel);
                if (!string.IsNullOrWhiteSpace(delegation.ResponsesInstructions)) {
                    responses.Add("instructions", delegation.ResponsesInstructions);
                }
                delegationPayload.Add("type", "responses").Add("responses", responses);
            } else {
                delegationPayload.Add("type", "client");
            }
            sessionPayload.Add("delegation", delegationPayload);
        }

        var payload = new JsonObject()
            .Add("session", sessionPayload)
            .Add("transport", new JsonObject()
                .Add("type", "webrtc")
                .Add("sdp", sdpOffer));
        return JsonLite.Serialize(JsonValue.From(payload));
    }

    internal static OpenAILiveWebRtcAnswer ParseAnswer(string responseJson) {
        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("transport", out var transport) ||
            transport.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !transport.TryGetProperty("sdp", out var sdp) ||
            sdp.ValueKind != System.Text.Json.JsonValueKind.String ||
            string.IsNullOrWhiteSpace(sdp.GetString())) {
            throw new FormatException("OpenAI Live session response did not contain an SDP answer.");
        }
        string? sessionId = null;
        if (root.TryGetProperty("session", out var session) &&
            session.ValueKind == System.Text.Json.JsonValueKind.Object &&
            session.TryGetProperty("id", out var id) &&
            id.ValueKind == System.Text.Json.JsonValueKind.String) {
            sessionId = id.GetString();
        }
        return new OpenAILiveWebRtcAnswer(sessionId, sdp.GetString()!);
    }

    internal static bool HasVideoSection(string sdpOffer) {
        foreach (var line in sdpOffer.Split('\n')) {
            if (line.TrimStart().StartsWith("m=video", StringComparison.Ordinal)) {
                return true;
            }
        }
        return false;
    }

    private async Task<LiveAuthorization> ResolveAuthorizationAsync(CancellationToken cancellationToken) {
        if (!string.IsNullOrWhiteSpace(_options.ApiKey)) {
            return new LiveAuthorization(_options.ApiKey!, null, null);
        }
        var bundle = await _authManager.TryGetValidBundleAsync(cancellationToken).ConfigureAwait(false);
        if (bundle is null || string.IsNullOrWhiteSpace(bundle.AccessToken)) {
            throw new InvalidOperationException(
                "ChatGPT OAuth is required for GPT-Live when no OpenAI API key is configured. Sign in with ChatGPT first.");
        }
        return new LiveAuthorization(bundle.AccessToken, bundle.AccountId, bundle);
    }

    private async Task<LiveResponse> SendAsync(
        string payload,
        LiveAuthorization authorization,
        CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Post, _sessionsUrl) {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authorization.Token);
        if (!string.IsNullOrWhiteSpace(authorization.AccountId)) {
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", authorization.AccountId);
        }
        if (!string.IsNullOrWhiteSpace(_chatGptOptions.UserAgent)) {
            request.Headers.TryAddWithoutValidation("User-Agent", _chatGptOptions.UserAgent);
        }
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
#if NETSTANDARD2_0 || NET472
        cancellationToken.ThrowIfCancellationRequested();
        var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#else
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
#endif
        return new LiveResponse(response.IsSuccessStatusCode, response.StatusCode, content);
    }

    private void ThrowIfDisposed() {
        if (_disposed) {
            throw new ObjectDisposedException(nameof(OpenAILiveClient));
        }
    }

    private sealed class LiveAuthorization {
        internal LiveAuthorization(string token, string? accountId, AuthBundle? bundle) {
            Token = token;
            AccountId = accountId;
            Bundle = bundle;
        }

        internal string Token { get; }
        internal string? AccountId { get; }
        internal AuthBundle? Bundle { get; }
    }

    private sealed class LiveResponse {
        internal LiveResponse(bool isSuccess, HttpStatusCode statusCode, string content) {
            IsSuccess = isSuccess;
            StatusCode = statusCode;
            Content = content;
        }

        internal bool IsSuccess { get; }
        internal HttpStatusCode StatusCode { get; }
        internal string Content { get; }
    }
}
