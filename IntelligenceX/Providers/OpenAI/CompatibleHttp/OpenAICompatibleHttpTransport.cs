using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Json;
using IntelligenceX.OpenAI.AppServer;
using IntelligenceX.OpenAI.AppServer.Models;
using IntelligenceX.OpenAI.Chat;
using IntelligenceX.OpenAI.ToolCalling;
using IntelligenceX.OpenAI.Transport;
using IntelligenceX.Telemetry;
using IntelligenceX.Tools;
using IntelligenceX.Utils;

namespace IntelligenceX.OpenAI.CompatibleHttp;

internal partial class OpenAICompatibleHttpTransport : IOpenAITransport, ILocalThreadLifetime {
    private const int MaximumModelCatalogResponseBytes = 4_194_304;
    private readonly OpenAICompatibleHttpOptions _options;
    private readonly HttpClient _http;
    private readonly Uri _apiBase;
    private readonly Uri _modelsUrl;
    private readonly Uri? _lmStudioModelsUrl;
    private readonly Uri _chatCompletionsUrl;

    private readonly object _threadsLock = new();
    private readonly Dictionary<string, CompatibleThreadState> _threads = new(StringComparer.Ordinal);

    internal OpenAICompatibleHttpTransport(OpenAICompatibleHttpOptions options)
        : this(options, httpClient: null) { }

    internal OpenAICompatibleHttpTransport(OpenAICompatibleHttpOptions options, HttpClient? httpClient, Uri? apiBase = null) {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();

        _apiBase = apiBase ?? NormalizeBaseUrl(_options.BaseUrl!);
        _modelsUrl = new Uri(_apiBase, "models");
        _lmStudioModelsUrl = BuildLmStudioModelsUrl(_apiBase);
        _chatCompletionsUrl = new Uri(_apiBase, "chat/completions");

        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = _options.AllowAutoRedirect, UseProxy = _options.UseProxy });
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public virtual OpenAITransportKind Kind => OpenAITransportKind.CompatibleHttp;
    public void ForgetThread(string threadId) { lock (_threadsLock) _threads.Remove(threadId); }
    public AppServerClient? RawAppServerClient => null;

    public event EventHandler<string>? DeltaReceived;
    public event EventHandler<LoginEventArgs>? LoginStarted;
    public event EventHandler<LoginEventArgs>? LoginCompleted;
#pragma warning disable CS0067
    public event EventHandler<string>? ProtocolLineReceived;
    public event EventHandler<string>? StandardErrorReceived;
#pragma warning restore CS0067
    public event EventHandler<RpcCallStartedEventArgs>? RpcCallStarted;
    public event EventHandler<RpcCallCompletedEventArgs>? RpcCallCompleted;

    public Task InitializeAsync(ClientInfo clientInfo, CancellationToken cancellationToken) {
        // No explicit initialization required for OpenAI-compatible HTTP endpoints.
        return Task.CompletedTask;
    }

    public async Task<HealthCheckResult> HealthCheckAsync(string? method, TimeSpan? timeout, CancellationToken cancellationToken) {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        CancellationTokenSource? cts = null;
        var token = cancellationToken;
        if (timeout.HasValue) {
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout.Value);
            token = cts.Token;
        }

        try {
            // Prefer a cheap call that most OpenAI-compatible servers implement.
            _ = await ListModelsAsync(token).ConfigureAwait(false);
            return new HealthCheckResult(true, Kind == OpenAITransportKind.CopilotNative ? "copilot-native/models" : "compatible-http/models", null, sw.Elapsed);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw new OperationCanceledException(cancellationToken);
        } catch (Exception ex) {
            return new HealthCheckResult(false, Kind == OpenAITransportKind.CopilotNative ? "copilot-native/models" : "compatible-http/models", ex, sw.Elapsed);
        } finally {
            cts?.Dispose();
        }
    }

    public virtual Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken) {
        // Many OpenAI-compatible endpoints don't expose an account endpoint. Treat "reachable" as "authenticated".
        var obj = new JsonObject()
            .Add("id", "local")
            .Add("planType", "local");
        return Task.FromResult(AccountInfo.FromJson(obj));
    }

    public virtual Task LogoutAsync(CancellationToken cancellationToken) {
        // No session state to clear for compatible HTTP endpoints.
        return Task.CompletedTask;
    }

    public virtual async Task<ModelListResult> ListModelsAsync(CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Get, _modelsUrl);
        await PrepareRequestAsync(request, cancellationToken).ConfigureAwait(false);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        ObserverDispatcher.Raise(RpcCallStarted, this, new RpcCallStartedEventArgs("models.list", JsonValue.From(new JsonObject().Add("url", _modelsUrl.ToString()))));
        try {
            using var response = await TaskCancellation.WaitAsync(_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken), cancellationToken, abandoned => abandoned.Dispose()).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var payload = await ResponseBudgetStream.ReadTextAsync(response.Content, MaximumModelCatalogResponseBytes, cancellationToken).ConfigureAwait(false);

            var value = JsonLite.Parse(payload);
            var obj = value?.AsObject() ?? new JsonObject();
            var primary = ModelListResult.FromJson(obj);
            var result = await TryMergeLmStudioCatalogAsync(primary, cancellationToken).ConfigureAwait(false);
            ObserverDispatcher.Raise(RpcCallCompleted, this, new RpcCallCompletedEventArgs("models.list", sw.Elapsed, true));
            return result;
        } catch (Exception ex) {
            ObserverDispatcher.Raise(RpcCallCompleted, this, new RpcCallCompletedEventArgs("models.list", sw.Elapsed, false, ex));
            throw;
        }
    }

    private async Task<ModelListResult> TryMergeLmStudioCatalogAsync(ModelListResult primary, CancellationToken cancellationToken) {
        if (_lmStudioModelsUrl is null) {
            return primary;
        }

        var lmStudioCatalog = await TryFetchLmStudioCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (lmStudioCatalog is null || lmStudioCatalog.Models.Count == 0) {
            return primary;
        }

        var merged = MergeLmStudioCatalogModels(primary.Models, lmStudioCatalog.Models);
        return new ModelListResult(merged, primary.NextCursor, primary.Raw, primary.Additional);
    }

    private async Task<ModelListResult?> TryFetchLmStudioCatalogAsync(CancellationToken cancellationToken) {
        if (_lmStudioModelsUrl is null) {
            return null;
        }

        try {
            using var request = new HttpRequestMessage(HttpMethod.Get, _lmStudioModelsUrl);
            await PrepareRequestAsync(request, cancellationToken).ConfigureAwait(false);
            using var response = await TaskCancellation.WaitAsync(_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken),
                cancellationToken, abandoned => abandoned.Dispose()).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                return null;
            }

            var payload = await ResponseBudgetStream.ReadTextAsync(response.Content, MaximumModelCatalogResponseBytes, cancellationToken).ConfigureAwait(false);
            var value = JsonLite.Parse(payload);
            var obj = value?.AsObject();
            return obj is null ? null : ModelListResult.FromJson(obj);
        } catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested) {
            return null;
        }
    }

    private static IReadOnlyList<ModelInfo> MergeLmStudioCatalogModels(IReadOnlyList<ModelInfo> primary, IReadOnlyList<ModelInfo> catalog) {
        if (primary.Count == 0) {
            return primary;
        }

        if (catalog.Count == 0) {
            return primary;
        }

        var catalogLookup = new Dictionary<string, ModelInfo>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < catalog.Count; i++) {
            var model = catalog[i];
            RegisterModelAliases(catalogLookup, model);
        }

        var merged = new List<ModelInfo>(primary.Count);
        for (var i = 0; i < primary.Count; i++) {
            var model = primary[i];
            var match = FindCatalogMatch(catalogLookup, model);
            merged.Add(match is null ? model : MergeModelInfo(model, match));
        }

        return merged;
    }

    private static ModelInfo? FindCatalogMatch(IReadOnlyDictionary<string, ModelInfo> lookup, ModelInfo model) {
        if (lookup.Count == 0 || model is null) {
            return null;
        }

        var id = NormalizeModelKey(model.Id);
        if (id.Length > 0 && lookup.TryGetValue(id, out var byId)) {
            return byId;
        }

        var name = NormalizeModelKey(model.Model);
        if (name.Length > 0 && lookup.TryGetValue(name, out var byModel)) {
            return byModel;
        }

        return null;
    }

    private static ModelInfo MergeModelInfo(ModelInfo primary, ModelInfo catalog) {
        var mergedCapabilities = MergeCapabilities(primary.Capabilities, catalog.Capabilities);
        return new ModelInfo(
            id: string.IsNullOrWhiteSpace(primary.Id) ? catalog.Id : primary.Id,
            model: string.IsNullOrWhiteSpace(primary.Model) ? catalog.Model : primary.Model,
            displayName: string.IsNullOrWhiteSpace(primary.DisplayName) ? catalog.DisplayName : primary.DisplayName,
            description: string.IsNullOrWhiteSpace(primary.Description) ? catalog.Description : primary.Description,
            supportedReasoningEfforts: primary.SupportedReasoningEfforts.Count == 0 ? catalog.SupportedReasoningEfforts : primary.SupportedReasoningEfforts,
            defaultReasoningEffort: string.IsNullOrWhiteSpace(primary.DefaultReasoningEffort)
                ? catalog.DefaultReasoningEffort
                : primary.DefaultReasoningEffort,
            isDefault: primary.IsDefault || catalog.IsDefault,
            raw: primary.Raw,
            additional: primary.Additional,
            ownedBy: string.IsNullOrWhiteSpace(primary.OwnedBy) ? catalog.OwnedBy : primary.OwnedBy,
            publisher: string.IsNullOrWhiteSpace(primary.Publisher) ? catalog.Publisher : primary.Publisher,
            architecture: string.IsNullOrWhiteSpace(primary.Architecture) ? catalog.Architecture : primary.Architecture,
            quantization: string.IsNullOrWhiteSpace(primary.Quantization) ? catalog.Quantization : primary.Quantization,
            compatibilityType: string.IsNullOrWhiteSpace(primary.CompatibilityType) ? catalog.CompatibilityType : primary.CompatibilityType,
            runtimeState: string.IsNullOrWhiteSpace(primary.RuntimeState) ? catalog.RuntimeState : primary.RuntimeState,
            modelType: string.IsNullOrWhiteSpace(primary.ModelType) ? catalog.ModelType : primary.ModelType,
            maxContextLength: primary.MaxContextLength ?? catalog.MaxContextLength,
            loadedContextLength: primary.LoadedContextLength ?? catalog.LoadedContextLength,
            capabilities: mergedCapabilities);
    }

    private static IReadOnlyList<string> MergeCapabilities(IReadOnlyList<string> primary, IReadOnlyList<string> catalog) {
        if (primary.Count == 0 && catalog.Count == 0) {
            return Array.Empty<string>();
        }

        if (catalog.Count == 0) {
            return primary;
        }

        if (primary.Count == 0) {
            return catalog;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<string>(primary.Count + catalog.Count);
        for (var i = 0; i < primary.Count; i++) {
            var item = primary[i];
            if (string.IsNullOrWhiteSpace(item) || !seen.Add(item.Trim())) {
                continue;
            }
            merged.Add(item.Trim());
        }

        for (var i = 0; i < catalog.Count; i++) {
            var item = catalog[i];
            if (string.IsNullOrWhiteSpace(item) || !seen.Add(item.Trim())) {
                continue;
            }
            merged.Add(item.Trim());
        }

        return merged;
    }

    private static void RegisterModelAliases(IDictionary<string, ModelInfo> lookup, ModelInfo model) {
        if (lookup is null || model is null) {
            return;
        }

        var id = NormalizeModelKey(model.Id);
        if (id.Length > 0 && !lookup.ContainsKey(id)) {
            lookup[id] = model;
        }

        var name = NormalizeModelKey(model.Model);
        if (name.Length > 0 && !lookup.ContainsKey(name)) {
            lookup[name] = model;
        }
    }

    private static string NormalizeModelKey(string? value) {
        if (value is null) {
            return string.Empty;
        }

        var normalized = value.Trim();
        return normalized.Length == 0 ? string.Empty : normalized;
    }

    public Task<ChatGptLoginStart> LoginChatGptAsync(Action<string>? onUrl, Func<string, Task<string>>? onPrompt, bool useLocalListener,
        TimeSpan timeout, CancellationToken cancellationToken) {
        throw new NotSupportedException("ChatGPT OAuth login is not supported with CompatibleHttp transport. Configure BaseUrl (and optionally ApiKey).");
    }

    public Task LoginApiKeyAsync(string apiKey, CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(apiKey)) {
            throw new ArgumentException("API key cannot be empty.", nameof(apiKey));
        }
        // Keep the API key in-memory for this instance. This is primarily for callers reusing the same client.
        _options.AuthMode = OpenAICompatibleHttpAuthMode.Bearer;
        _options.ApiKey = apiKey.Trim();
        _options.BasicUsername = null;
        _options.BasicPassword = null;
        ObserverDispatcher.Raise(LoginStarted, this, new LoginEventArgs("apikey"));
        ObserverDispatcher.Raise(LoginCompleted, this, new LoginEventArgs("apikey"));
        return Task.CompletedTask;
    }

    public Task<ThreadInfo> StartThreadAsync(string model, string? currentDirectory, string? approvalPolicy, string? sandbox,
        CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(model)) {
            throw new ArgumentException("Model cannot be empty.", nameof(model));
        }

        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        lock (_threadsLock) {
            _threads[id] = new CompatibleThreadState(model.Trim());
        }

        var raw = new JsonObject()
            .Add("id", id)
            .Add("modelProvider", "compatible-http")
            .Add("createdAt", now.ToUnixTimeSeconds())
            .Add("updatedAt", now.ToUnixTimeSeconds());
        return Task.FromResult(ThreadInfo.FromJson(raw));
    }

    public Task<ThreadInfo> ResumeThreadAsync(string threadId, CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(threadId)) {
            throw new ArgumentException("Thread id cannot be empty.", nameof(threadId));
        }

        CompatibleThreadState? state;
        lock (_threadsLock) {
            _threads.TryGetValue(threadId.Trim(), out state);
        }

        if (state is null) {
            throw new InvalidOperationException($"Thread '{threadId}' not found in CompatibleHttp transport.");
        }

        var now = DateTimeOffset.UtcNow;
        var raw = new JsonObject()
            .Add("id", threadId.Trim())
            .Add("modelProvider", "compatible-http")
            .Add("updatedAt", now.ToUnixTimeSeconds());
        return Task.FromResult(ThreadInfo.FromJson(raw));
    }

    public virtual async Task<TurnInfo> StartTurnAsync(string threadId, ChatInput input, ChatOptions? options, string? currentDirectory,
        string? approvalPolicy, SandboxPolicy? sandboxPolicy, CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(threadId)) {
            throw new ArgumentException("Thread id cannot be empty.", nameof(threadId));
        }
        if (input is null) {
            throw new ArgumentNullException(nameof(input));
        }

        options ??= new ChatOptions();
        var model = string.IsNullOrWhiteSpace(options.Model) ? null : options.Model!.Trim();

        CompatibleThreadState state;
        lock (_threadsLock) {
            if (!_threads.TryGetValue(threadId.Trim(), out state!)) {
                // Be resilient: callers might resume a thread id from a prior run; treat it as a new thread.
                state = new CompatibleThreadState(model ?? string.Empty);
                _threads[threadId.Trim()] = state;
            }
        }

        await state.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            return await RunThreadTurnAsync(state, input, options, model, cancellationToken).ConfigureAwait(false);
        } finally { state.TurnGate.Release(); }
    }

    private async Task<TurnInfo> RunThreadTurnAsync(CompatibleThreadState state, ChatInput input, ChatOptions options,
        string? model, CancellationToken cancellationToken) {
        if (!string.IsNullOrWhiteSpace(model)) state.Model = model!;

        if (string.IsNullOrWhiteSpace(state.Model)) {
            throw new InvalidOperationException("No model configured for CompatibleHttp transport. Set ChatOptions.Model or set a default model when creating the thread.");
        }

        if (!string.IsNullOrWhiteSpace(options.Instructions)) {
            lock (_threadsLock) {
                state.SetInstructions(options.Instructions!);
            }
        }

        var newMessages = BuildMessagesFromInput(input);
        if (newMessages.Count == 0) {
            throw new InvalidOperationException("Chat input produced no messages.");
        }

        List<JsonObject> requestMessages;
        lock (_threadsLock) {
            requestMessages = new List<JsonObject>(state.Messages.Count + newMessages.Count);
            requestMessages.AddRange(state.Messages);
            requestMessages.AddRange(newMessages);
        }

        var normalizedRequestMessages = NormalizeToolReplayMessages(requestMessages);
        bool responses = await UseResponsesAsync(state.Model, cancellationToken).ConfigureAwait(false);
        var body = responses
            ? BuildResponsesRequest(state.Model, normalizedRequestMessages, options, _options.Streaming)
            : BuildChatCompletionsRequest(state.Model, normalizedRequestMessages, options, streaming: _options.Streaming);
        string operation = responses ? "responses.create" : "chat.completions.create";
        var rpcParams = JsonValue.From(body);
        ObserverDispatcher.Raise(RpcCallStarted, this, new RpcCallStartedEventArgs(operation, rpcParams));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try {
            var response = responses
                ? await SendResponsesAsync(body, options.MaxResponseBytes, cancellationToken).ConfigureAwait(false)
                : await SendChatCompletionsAsync(body, options.MaxResponseBytes, cancellationToken).ConfigureAwait(false);
            ObserverDispatcher.Raise(RpcCallCompleted, this, new RpcCallCompletedEventArgs(operation, sw.Elapsed, true));

            // Update history with the messages we sent + the assistant message we received.
            lock (_threadsLock) {
                state.Messages.Clear();
                state.Messages.AddRange(normalizedRequestMessages);
                state.Messages.Add(response.AssistantMessageForHistory);
            }

            return response.Turn;
        } catch (Exception ex) {
            ObserverDispatcher.Raise(RpcCallCompleted, this, new RpcCallCompletedEventArgs(operation, sw.Elapsed, false, ex));
            throw;
        }
    }

    private const long MaximumErrorResponseBytes = 64 * 1024;
    private static readonly TimeSpan ErrorResponseTimeout = TimeSpan.FromSeconds(5);

    private static async Task<bool> IsContextOverflowAsync(HttpContent content, CancellationToken cancellationToken) {
        // The reason is a bonus: a server that never finishes sending it must not hold up the status.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ErrorResponseTimeout);
        try {
            var text = await TaskCancellation.WaitAsync(ResponseBudgetStream.ReadTextAsync(content, MaximumErrorResponseBytes, limit.Token), limit.Token).ConfigureAwait(false);
            return IsContextOverflow(JsonLite.Parse(text)?.AsObject());
        } catch (Exception) when (!cancellationToken.IsCancellationRequested) {
            return false;
        }
    }

    /// <summary>Recognizes the codes servers use for a request that is longer than the model's context.</summary>
    private static bool IsContextOverflow(JsonObject? answer) {
        var error = answer?.GetObject("error") ?? answer;
        if (error is null) return false;
        // Some servers put the original error, as JSON, inside the message.
        var message = error.GetString("message") ?? error.GetString("error") ?? string.Empty;
        return IsCode(error.GetString("code")) || IsCode(error.GetString("type"))
            || message.IndexOf("exceed_context_size_error", StringComparison.Ordinal) >= 0
            || message.IndexOf("exceeds the available context size", StringComparison.OrdinalIgnoreCase) >= 0;

        static bool IsCode(string? code) => code is "exceed_context_size_error" or "context_length_exceeded";
    }

    // Not marked as something to retry without tools: a model that loses its tools makes up their results.
    private static InvalidOperationException ContextOverflow() =>
        new("This chat is longer than the model can read at once. Start a new chat, or load the model with a larger context.");

    private async Task<ChatCompletionResponse> SendChatCompletionsAsync(JsonObject body, long? maxResponseBytes, CancellationToken cancellationToken) {
        if (maxResponseBytes.HasValue && maxResponseBytes.Value < 1) throw new ArgumentOutOfRangeException(nameof(maxResponseBytes));
        var json = JsonLite.Serialize(JsonValue.From(body));
        using var request = new HttpRequestMessage(HttpMethod.Post, _chatCompletionsUrl);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        await PrepareRequestAsync(request, cancellationToken).ConfigureAwait(false);

        using var response = await TaskCancellation.WaitAsync(_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken), cancellationToken, abandoned => abandoned.Dispose()).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest && await IsContextOverflowAsync(response.Content, cancellationToken).ConfigureAwait(false)) {
            throw ContextOverflow();
        }
        response.EnsureSuccessStatusCode();

        var contentType = response.Content.Headers.ContentType?.MediaType;
        var wantsStreaming = _options.Streaming && body.GetBoolean("stream");
        if (wantsStreaming && string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) {
            return await ReadChatCompletionsStreamAsync(response, maxResponseBytes, cancellationToken).ConfigureAwait(false);
        }

        // Fallback: provider ignored stream and returned a normal JSON payload.
        var payload = await ResponseBudgetStream.ReadTextAsync(response.Content, maxResponseBytes, cancellationToken).ConfigureAwait(false);
        var value = JsonLite.Parse(payload);
        var obj = value?.AsObject();
        if (obj is null) {
            throw new InvalidOperationException("Invalid chat response (expected JSON object).");
        }
        return BuildTurnFromChatCompletions(obj);
    }

    private Task<ChatCompletionResponse> ReadChatCompletionsStreamAsync(HttpResponseMessage response, long? maxResponseBytes, CancellationToken cancellationToken) =>
        TaskCancellation.WaitAsync(ReadChatCompletionsStreamCoreAsync(response, maxResponseBytes, cancellationToken), cancellationToken);

    private async Task<ChatCompletionResponse> ReadChatCompletionsStreamCoreAsync(HttpResponseMessage response, long? maxResponseBytes, CancellationToken cancellationToken) {
        using var stream = new ResponseBudgetStream(await ReadAsStreamAsync(response.Content, cancellationToken).ConfigureAwait(false), maxResponseBytes);
        using var cancelRegistration = cancellationToken.Register(() => {
            try {
                stream.Dispose();
            } catch {
                // Ignore.
            }
        });
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: false);

        var content = new StringBuilder();
        var toolCalls = new Dictionary<int, ToolCallBuilder>();
        JsonObject? finalUsage = null;
        string? finishReason = null;
        bool receivedDone = false;

        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            string? line;
            try {
                line = await reader.ReadLineAsync().ConfigureAwait(false);
            } catch (Exception) when (cancellationToken.IsCancellationRequested) {
                throw new OperationCanceledException(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (line is null) {
                break;
            }
            if (line.Length == 0) {
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            var data = line.Substring("data:".Length).Trim();
            if (data.Length == 0) {
                continue;
            }
            if (string.Equals(data, "[DONE]", StringComparison.OrdinalIgnoreCase)) {
                receivedDone = true;
                break;
            }

            JsonValue? parsed;
            try {
                parsed = JsonLite.Parse(data);
            } catch {
                throw new InvalidDataException("The chat stream contained invalid JSON.");
            }
            var obj = parsed?.AsObject();
            if (obj is null) {
                throw new InvalidDataException("The chat stream contained a non-object data frame.");
            }
            if (obj.GetObject("error") is not null || obj.GetString("error") is not null || obj.GetString("type") == "error")
                throw IsContextOverflow(obj) ? ContextOverflow() : new InvalidOperationException("The provider failed the chat request.");

            // Best-effort usage parsing: some servers include usage on the final chunk.
            finalUsage ??= obj.GetObject("usage");

            var choices = obj.GetArray("choices");
            var first = choices?.Count > 0 ? choices[0].AsObject() : null;
            finishReason = first?.GetString("finish_reason") ?? finishReason;
            var delta = first?.GetObject("delta");
            if (delta is null) {
                continue;
            }

            var deltaContent = ExtractDeltaContentText(delta);
            if (StreamingTextDelta.HasContent(deltaContent)) {
                content.Append(deltaContent);
                ObserverDispatcher.Raise(DeltaReceived, this, deltaContent!);
            }

            var deltaToolCalls = delta.GetArray("tool_calls") ?? ExtractDeltaToolCallsFromContent(delta);
            if (deltaToolCalls is not null && deltaToolCalls.Count > 0) {
                for (var i = 0; i < deltaToolCalls.Count; i++) {
                    var toolObj = deltaToolCalls[i].AsObject();
                    if (toolObj is null) {
                        continue;
                    }

                    var index = (int?)(toolObj.GetInt64("index") ?? i);
                    if (!index.HasValue || index.Value < 0) {
                        continue;
                    }

                    if (!toolCalls.TryGetValue(index.Value, out var builder)) {
                        builder = new ToolCallBuilder();
                        toolCalls[index.Value] = builder;
                    }

                    var id = toolObj.GetString("id");
                    if (!string.IsNullOrWhiteSpace(id)) {
                        builder.Id = id!.Trim();
                    }

                    var function = toolObj.GetObject("function");
                    var name = function?.GetString("name");
                    if (!string.IsNullOrWhiteSpace(name)) {
                        builder.Name = name!.Trim();
                    }

                    var args = function?.GetString("arguments");
                    if (!string.IsNullOrEmpty(args)) {
                        builder.Arguments.Append(args);
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(finishReason) && !receivedDone)
            throw new InvalidDataException("The chat stream ended without a finish reason or terminal marker.");
        var assistantMessage = BuildAssistantMessageForHistory(content.ToString(), toolCalls);
        var turn = BuildTurnFromAssistantMessage(assistantMessage, usageObj: finalUsage, finishReason);
        return new ChatCompletionResponse(turn, assistantMessage);
    }

    private JsonObject BuildChatCompletionsRequest(string model, IReadOnlyList<JsonObject> messages, ChatOptions options, bool streaming) {
        var messageArray = new JsonArray();
        for (var i = 0; i < messages.Count; i++) {
            var wireMessage = new JsonObject();
            foreach (var entry in messages[i]) if (entry.Key != ResponseReplayKey) wireMessage.Add(entry.Key, entry.Value ?? JsonValue.Null);
            messageArray.Add(wireMessage);
        }

        var body = new JsonObject()
            .Add("model", model)
            .Add("messages", messageArray);

        body.Add("stream", streaming);

        if (options.ResponseFormat is not null) {
            body.Add("response_format", new JsonObject().Add("type", "json_schema")
                .Add("json_schema", options.ResponseFormat.ToJsonSchema()));
        }

        if (options.Temperature.HasValue) {
            body.Add("temperature", options.Temperature.Value);
        }

        if (options.Tools is { Count: > 0 }) {
            var tools = new JsonArray();
            foreach (var def in options.Tools) {
                if (def is null) {
                    continue;
                }
                var fn = new JsonObject()
                    .Add("name", def.Name)
                    .Add("description", def.GetDescriptionWithTags() ?? string.Empty);
                if (def.Parameters is not null) {
                    fn.Add("parameters", def.Parameters);
                }
                tools.Add(new JsonObject()
                    .Add("type", "function")
                    .Add("function", fn));
            }
            if (tools.Count > 0) {
                body.Add("tools", tools);
            }

            if (options.ToolChoice is not null) {
                body.Add("tool_choice", BuildToolChoice(options.ToolChoice));
            }
        }

        if (options.ParallelToolCalls.HasValue) {
            // OpenAI-compatible servers may ignore this; it's still useful for those that support it.
            body.Add("parallel_tool_calls", options.ParallelToolCalls.Value);
        }

        if (options.ReasoningEffort.HasValue) {
            body.Add("reasoning_effort", options.ReasoningEffort.Value.ToString().ToLowerInvariant());
        }

        if (options.ReasoningSummary.HasValue) {
            body.Add("reasoning_summary", options.ReasoningSummary.Value.ToString().ToLowerInvariant());
        }

        return body;
    }

    private static JsonValue BuildToolChoice(ToolChoice toolChoice) {
        if (toolChoice is null) {
            return JsonValue.Null;
        }

        var type = (toolChoice.Type ?? string.Empty).Trim();
        if (type.Equals("auto", StringComparison.OrdinalIgnoreCase)) {
            return JsonValue.From("auto");
        }
        if (type.Equals("none", StringComparison.OrdinalIgnoreCase)) {
            return JsonValue.From("none");
        }
        if (type.Equals("custom", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(toolChoice.Name)) {
            return JsonValue.From(new JsonObject()
                .Add("type", "function")
                .Add("function", new JsonObject().Add("name", toolChoice.Name!.Trim())));
        }

        return JsonValue.From("auto");
    }

    protected virtual Task PrepareRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        AddAuthHeader(request);
        return Task.CompletedTask;
    }

    protected virtual Task<bool> UseResponsesAsync(string model, CancellationToken cancellationToken) => Task.FromResult(false);

    private void AddAuthHeader(HttpRequestMessage request) {
        if (request is null) {
            return;
        }
        switch (_options.AuthMode) {
            case OpenAICompatibleHttpAuthMode.None:
                return;
            case OpenAICompatibleHttpAuthMode.Basic: {
                    var username = (_options.BasicUsername ?? string.Empty).Trim();
                    var password = (_options.BasicPassword ?? string.Empty).Trim();
                    if (username.Length == 0 && password.Length == 0) {
                        return;
                    }

                    var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
                    return;
                }
            case OpenAICompatibleHttpAuthMode.Bearer:
            default: {
                    if (string.IsNullOrWhiteSpace(_options.ApiKey)) {
                        return;
                    }
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey!.Trim());
                    return;
                }
        }
    }

}
