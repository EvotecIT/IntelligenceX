using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client.Launch;

namespace IntelligenceX.Chat.Client;

/// <summary>
/// Starts or finds the local chat service, keeps one connection to it, signs in and runs turns. Every desktop shell uses this one.
/// </summary>
internal sealed class ChatServiceRuntime : IChatServiceRuntime, IAsyncDisposable {
    private const string DefaultPipeName = "intelligencex.chat";
    private const int LoginTimeoutSeconds = 600;
    private const int ConnectRetryCount = 8;
    private static readonly TimeSpan InitialConnectProbeTimeout = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ServiceStartupProbeDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LoginCancellationTimeout = TimeSpan.FromSeconds(5);

    private readonly Action<string> _log;
    private readonly string _pipeName;
    private readonly Func<ChatServiceLaunchProfileOptions?>? _profileOptionsProvider;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _metadataLock = new(1, 1);
    private readonly object _connectionStateLock = new();
    private readonly ChatServiceProcessHost _processHost = new();
    private ChatServiceClient? _client;
    private ChatServiceTurnRunner? _turnRunner;
    private bool _detachOwnedServiceOnDispose;
    private int _settingsOwnsPipe;

    private RuntimeMetadata? _metadata;

    /// <summary>Signals that previously displayed service metadata is no longer confirmed.</summary>
    internal event Action? MetadataInvalidated;

    public SessionPolicyDto? SessionPolicy => Volatile.Read(ref _metadata)?.Policy;

    public IReadOnlyList<ToolDefinitionDto>? ToolDefinitions => Volatile.Read(ref _metadata)?.Tools;

    internal string PipeName => _pipeName;

    /// <summary>Leaves a service this shell started running when the shell closes.</summary>
    public bool Detached { get; init; }

    /// <summary>Where the service is; found next to the app when not given.</summary>
    public string? ServiceDirectory { get; init; }

    /// <summary>A folder of its own for what the service remembers, so two shells can run side by side.</summary>
    public string? StateFolder { get; init; }

    public ChatServiceRuntime(
        string? pipeName = null,
        Func<ChatServiceLaunchProfileOptions?>? profileOptionsProvider = null,
        Action<string>? log = null) {
        _log = log ?? (static _ => { });
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName.Trim();
        _profileOptionsProvider = profileOptionsProvider;
        _processHost.OutputReceived += line => _log("[chat-service] " + line);
        _processHost.ErrorReceived += line => _log("[chat-service:err] " + line);
        _processHost.Exited += () => _log("Chat service exited.");
    }

    public async Task<ChatTurnRunResult> RunTurnAsync(
        ChatRequest request,
        Func<ChatTurnUpdate, CancellationToken, ValueTask>? onUpdate,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        var runner = await EnsureTurnRunnerAsync(_ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
        return await runner.RunAsync(request, onUpdate, cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelTurnAsync(string requestId, CancellationToken cancellationToken) {
        if (string.IsNullOrWhiteSpace(requestId)) {
            return;
        }

        var runner = _turnRunner;
        if (runner is not null) {
            await runner.CancelAsync(requestId.Trim(), cancellationToken).ConfigureAwait(false);
        }
    }

    internal Task RefreshSessionPolicyAsync(CancellationToken cancellationToken) =>
        RefreshSessionPolicyCoreAsync(synchronizeSelectedProfile: false, cancellationToken);

    internal Task SynchronizeSelectedProfileAndRefreshSessionPolicyAsync(CancellationToken cancellationToken) =>
        RefreshSessionPolicyCoreAsync(synchronizeSelectedProfile: true, cancellationToken);

    /// <summary>
    /// Ensures the first native request can apply catalog-derived write-tool defaults before its options are built.
    /// </summary>
    public Task EnsureRequestMetadataAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref _metadata)?.Tools is not null
            ? Task.CompletedTask
            : RefreshSessionPolicyCoreAsync(synchronizeSelectedProfile: false, cancellationToken);

    private async Task RefreshSessionPolicyCoreAsync(
        bool synchronizeSelectedProfile,
        CancellationToken cancellationToken) {
        await _metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var connection = await EnsureConnectedAsync(_ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
            var client = connection.Client;
            if (synchronizeSelectedProfile && !connection.SelectedProfileSynchronized) {
                await SynchronizeSelectedProfileAsync(connection.Client, _ => Task.CompletedTask, cancellationToken)
                    .ConfigureAwait(false);
            }
            var toolList = await client.RequestAsync<ToolListMessage>(
                    new ListToolsRequest { RequestId = "desktop-tools-refresh-" + Guid.NewGuid().ToString("N") },
                    cancellationToken)
                .ConfigureAwait(false);
            var hello = await client.RequestAsync<HelloMessage>(
                    new HelloRequest { RequestId = "desktop-hello-refresh-" + Guid.NewGuid().ToString("N") },
                    cancellationToken)
                .ConfigureAwait(false);
            lock (_connectionStateLock) {
                if (!ReferenceEquals(_client, client) || client.IsDisconnected)
                    throw new IOException("The chat service disconnected during metadata refresh.");
                Volatile.Write(ref _metadata, new RuntimeMetadata(hello.Policy, toolList.Tools ?? Array.Empty<ToolDefinitionDto>()));
            }
        } finally {
            _metadataLock.Release();
        }
    }

    public Task<ChatLoginResult> EnsureLoginAsync(
        Func<string, Task> status,
        CancellationToken cancellationToken) =>
        RunAuthenticationAsync(() => EnsureLoginCoreAsync(status, cancellationToken), cancellationToken);

    private async Task<ChatLoginResult> EnsureLoginCoreAsync(
        Func<string, Task> status,
        CancellationToken cancellationToken) {
        status ??= _ => Task.CompletedTask;
        var client = (await EnsureConnectedAsync(status, cancellationToken).ConfigureAwait(false)).Client;
        await status("Checking sign-in status...").ConfigureAwait(false);
        var login = await client.RequestAsync<LoginStatusMessage>(
                new EnsureLoginRequest {
                    RequestId = "desktop-login-check-" + Guid.NewGuid().ToString("N")
                },
                cancellationToken)
            .ConfigureAwait(false);

        var text = login.IsAuthenticated
            ? string.IsNullOrWhiteSpace(login.AccountId)
                ? "Signed in."
                : "Signed in as " + login.AccountId!.Trim() + "."
            : "Sign-in required.";
        await status(text).ConfigureAwait(false);
        return new ChatLoginResult(login.IsAuthenticated, login.AccountId);
    }

    public Task<ChatLoginResult> StartLoginAsync(
        ChatLoginCallbacks callbacks,
        CancellationToken cancellationToken) =>
        RunAuthenticationAsync(() => StartLoginCoreAsync(callbacks, cancellationToken), cancellationToken);

    private async Task<ChatLoginResult> RunAuthenticationAsync(
        Func<Task<ChatLoginResult>> authenticate, CancellationToken cancellationToken) {
        await _metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            Volatile.Write(ref _metadata, null);
            return await authenticate().ConfigureAwait(false);
        } finally {
            // Connection initialization can populate metadata during authentication.
            // Invalidate it before the new account is published, even on failure.
            // The shared lock also prevents a pre-login refresh from republishing old evidence.
            Volatile.Write(ref _metadata, null);
            _metadataLock.Release();
        }
    }

    private async Task<ChatLoginResult> StartLoginCoreAsync(
        ChatLoginCallbacks callbacks,
        CancellationToken cancellationToken) {
        callbacks ??= new ChatLoginCallbacks();
        var client = (await EnsureConnectedAsync(callbacks.Status, cancellationToken).ConfigureAwait(false)).Client;
        var requestId = "desktop-login-" + Guid.NewGuid().ToString("N");
        var messages = Channel.CreateUnbounded<ChatServiceMessage>(new UnboundedChannelOptions {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        void OnMessage(ChatServiceMessage message) {
            if (string.Equals(message.RequestId, requestId, StringComparison.Ordinal)) {
                _ = messages.Writer.TryWrite(message);
            }
        }

        string? loginId = null;
        client.MessageReceived += OnMessage;
        try {
            await callbacks.Status("Starting sign-in...").ConfigureAwait(false);
            var started = await client.RequestAsync<ChatGptLoginStartedMessage>(
                    new StartChatGptLoginRequest {
                        RequestId = requestId,
                        TimeoutSeconds = LoginTimeoutSeconds
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            loginId = started.LoginId;

            await foreach (var message in messages.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) {
                switch (message) {
                    case ChatGptLoginUrlMessage url when IsCurrentLogin(url.LoginId, loginId):
                        if (Uri.TryCreate(url.Url, UriKind.Absolute, out var uri)) {
                            var code = url.UserCode?.Trim();
                            await callbacks.Status(string.IsNullOrEmpty(code)
                                    ? "Complete sign-in in your browser..."
                                    : "Enter the code " + code + " in your browser...")
                                .ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(code) && callbacks.ShowCode is { } showCode) {
                                await showCode(code, uri).ConfigureAwait(false);
                            } else {
                                await callbacks.OpenUrl(uri).ConfigureAwait(false);
                            }
                        }
                        break;
                    case ChatGptLoginPromptMessage prompt when IsCurrentLogin(prompt.LoginId, loginId):
                        await callbacks.Status("Waiting for sign-in input...").ConfigureAwait(false);
                        var input = await callbacks.PromptForInput(
                                new ChatLoginPrompt(prompt.LoginId, prompt.PromptId, prompt.Prompt))
                            .ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(input)) {
                            await CancelLoginAsync(client, prompt.LoginId).ConfigureAwait(false);
                            await callbacks.Status("Sign-in canceled.").ConfigureAwait(false);
                            return new ChatLoginResult(false, null, IsCanceled: true);
                        }

                        _ = await client.RequestAsync<AckMessage>(
                                new ChatGptLoginPromptResponseRequest {
                                    RequestId = "desktop-login-prompt-" + Guid.NewGuid().ToString("N"),
                                    LoginId = prompt.LoginId,
                                    PromptId = prompt.PromptId,
                                    Input = input.Trim()
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                        break;
                    case ChatGptLoginCompletedMessage completed when IsCurrentLogin(completed.LoginId, loginId):
                        if (completed.Ok) {
                            await callbacks.Status("Signed in.").ConfigureAwait(false);
                            return new ChatLoginResult(true, null);
                        }

                        var canceled = string.Equals(completed.Error?.Trim(), "Canceled.", StringComparison.OrdinalIgnoreCase);
                        await callbacks.Status(canceled
                                ? "Sign-in canceled."
                                : string.IsNullOrWhiteSpace(completed.Error)
                                    ? "Sign-in failed."
                                    : "Sign-in failed: " + completed.Error)
                            .ConfigureAwait(false);
                        return new ChatLoginResult(false, null, canceled ? null : completed.Error, canceled);
                    case ErrorMessage error:
                        await callbacks.Status("Sign-in failed: " + error.Error).ConfigureAwait(false);
                        return new ChatLoginResult(false, null, error.Error);
                }
            }

            return new ChatLoginResult(false, null, "The sign-in flow ended without a result.");
        } catch (OperationCanceledException) {
            if (!string.IsNullOrWhiteSpace(loginId)) {
                await CancelLoginAsync(client, loginId).ConfigureAwait(false);
            }
            throw;
        } finally {
            client.MessageReceived -= OnMessage;
            messages.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync() {
        var client = Interlocked.Exchange(ref _client, null);
        _turnRunner = null;
        if (client is not null) {
            client.Disconnected -= OnClientDisconnected;
            await client.DisposeAsync().ConfigureAwait(false);
        }

        if (_detachOwnedServiceOnDispose) {
            _processHost.Stop(terminateProcess: false);
        }
        _processHost.Dispose();
        _connectLock.Dispose();
        _metadataLock.Dispose();
    }

    public async Task<IReadOnlyList<ModelInfoDto>> ListModelsAsync(CancellationToken cancellationToken) {
        var client = (await EnsureConnectedAsync(_ => Task.CompletedTask, cancellationToken).ConfigureAwait(false)).Client;
        return (await client.ListModelsAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false)).Models;
    }

    public async Task SaveKeyAsync(string? key, CancellationToken cancellationToken) {
        if (_profileOptionsProvider?.Invoke() is not { SaveProfileName.Length: > 0, OpenAIBaseUrl.Length: > 0 } options)
            throw new InvalidOperationException("A key needs a server and a profile of its own.");
        var client = (await EnsureConnectedAsync(_ => Task.CompletedTask, cancellationToken).ConfigureAwait(false)).Client;
        // The address goes along, so the key can't end up with a server that was picked before.
        var saved = await client.ApplyRuntimeSettingsAsync(
                openAITransport: options.OpenAITransport,
                openAIBaseUrl: options.OpenAIBaseUrl,
                openAIApiKey: key,
                clearOpenAIApiKey: key is null,
                openAIAuthMode: "bearer",
                profileName: options.SaveProfileName,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureAccepted(saved, "save the key");
    }

    public Task RestartAsync(CancellationToken cancellationToken) => ReleaseClientAsync(() => {
        _processHost.Stop(terminateProcess: true);
    }, cancellationToken);

    /// <summary>Hands the single-client service pipe to the shared settings window without stopping the service.</summary>
    internal Task ReleaseClientForSettingsAsync(CancellationToken cancellationToken) => ReleaseClientAsync(() => {
        Volatile.Write(ref _settingsOwnsPipe, 1);
        MetadataInvalidated?.Invoke();
    }, cancellationToken);

    /// <summary>Lets go of the connection while nothing else can open one, and runs <paramref name="then"/> before that ends.</summary>
    private async Task ReleaseClientAsync(Action then, CancellationToken cancellationToken) {
        await _metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                ChatServiceClient? client;
                lock (_connectionStateLock) {
                    client = _client;
                    _client = null;
                    _turnRunner = null;
                    Volatile.Write(ref _metadata, null);
                }
                then();
                if (client is not null) {
                    client.Disconnected -= OnClientDisconnected;
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            } finally { _connectLock.Release(); }
        } finally { _metadataLock.Release(); }
    }

    internal void ResumeAfterSettings() => Volatile.Write(ref _settingsOwnsPipe, 0);

    private async Task<ChatServiceTurnRunner> EnsureTurnRunnerAsync(
        Func<string, Task> status,
        CancellationToken cancellationToken) {
        _ = await EnsureConnectedAsync(status, cancellationToken).ConfigureAwait(false);
        return _turnRunner ?? throw new InvalidOperationException("The chat turn runtime was not initialized.");
    }

    private async Task<ServiceConnection> EnsureConnectedAsync(
        Func<string, Task> status,
        CancellationToken cancellationToken) {
        if (Volatile.Read(ref _settingsOwnsPipe) != 0)
            throw new InvalidOperationException("Runtime settings are using the chat service connection.");
        var existing = _client;
        if (existing is not null) {
            return new ServiceConnection(existing, SelectedProfileSynchronized: false);
        }

        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            if (Volatile.Read(ref _settingsOwnsPipe) != 0)
                throw new InvalidOperationException("Runtime settings are using the chat service connection.");
            if (_client is not null) {
                return new ServiceConnection(_client, SelectedProfileSynchronized: false);
            }

            var client = new ChatServiceClient();
            var serviceLaunchedWithProfileOptions = false;
            try {
                await status("Connecting to local chat service...").ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(InitialConnectProbeTimeout);
                await client.ConnectAsync(_pipeName, timeout.Token).ConfigureAwait(false);
            } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                await client.DisposeAsync().ConfigureAwait(false);
                serviceLaunchedWithProfileOptions = await StartServiceAsync(status, cancellationToken).ConfigureAwait(false);
                client = new ChatServiceClient();
                await RetryConnectAsync(client, status, cancellationToken).ConfigureAwait(false);
            }

            client.Disconnected += OnClientDisconnected;
            try {
                if (ShouldSynchronizeSelectedProfile(serviceLaunchedWithProfileOptions)) {
                    await SynchronizeSelectedProfileAsync(client, status, cancellationToken).ConfigureAwait(false);
                } else {
                    await status("Selected chat profile applied when the local service started.").ConfigureAwait(false);
                }
                var hello = await client.RequestAsync<HelloMessage>(
                        new HelloRequest { RequestId = "desktop-hello-" + Guid.NewGuid().ToString("N") },
                        cancellationToken)
                    .ConfigureAwait(false);
                lock (_connectionStateLock) {
                    if (client.IsDisconnected)
                        throw new IOException("The chat service disconnected during initialization.");
                    _client = client;
                    _turnRunner = new ChatServiceTurnRunner(client);
                    Volatile.Write(ref _metadata, new RuntimeMetadata(hello.Policy, Tools: null));
                }
            } catch {
                client.Disconnected -= OnClientDisconnected;
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            await status("Runtime connected.").ConfigureAwait(false);
            return new ServiceConnection(client, SelectedProfileSynchronized: true);
        } catch {
            _client = null;
            _turnRunner = null;
            throw;
        } finally {
            _connectLock.Release();
        }
    }

    private async Task<bool> StartServiceAsync(Func<string, Task> status, CancellationToken cancellationToken) {
        await status("Starting local chat service...").ConfigureAwait(false);
        var startOptions = CreateServiceProcessStartOptions();
        var result = await _processHost.EnsureRunningAsync(startOptions, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsRunning) {
            _detachOwnedServiceOnDispose = ResolveDetachedServiceOwnership(
                _detachOwnedServiceOnDispose,
                result.Launched,
                startOptions.DetachedServiceMode);
            return result.Launched && startOptions.ProfileOptions is not null;
        }

        var message = result.Failure switch {
            ChatServiceProcessStartFailure.SourceNotFound => "Local chat service payload was not found.",
            ChatServiceProcessStartFailure.PayloadNotFound => "Local chat service executable was not found.",
            ChatServiceProcessStartFailure.StagingFailed => "Local chat service staging failed.",
            ChatServiceProcessStartFailure.ExitedDuringStartup => "Local chat service exited during startup.",
            _ => "Local chat service failed to start."
        };
        await status(message).ConfigureAwait(false);
        throw new InvalidOperationException(message, result.Exception);
    }

    internal static bool ShouldSynchronizeSelectedProfile(bool serviceLaunchedWithProfileOptions) =>
        !serviceLaunchedWithProfileOptions;

    internal static bool ResolveDetachedServiceOwnership(
        bool currentlyOwned,
        bool launched,
        bool detachedServiceMode) =>
        currentlyOwned || launched && detachedServiceMode;

    private async Task SynchronizeSelectedProfileAsync(
        ChatServiceClient client,
        Func<string, Task> status,
        CancellationToken cancellationToken) {
        var options = _profileOptionsProvider?.Invoke();
        if (options is null) {
            return;
        }

        await status("Applying selected chat profile...").ConfigureAwait(false);
        var desiredProfile = ChatServiceLaunchProfileOptions.NormalizeProfileName(options.LoadProfileName);
        var profiles = await client.ListProfilesAsync(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(profiles.ActiveProfile, desiredProfile, StringComparison.OrdinalIgnoreCase)) {
            if (profiles.Profiles?.Any(profile => string.Equals(profile, desiredProfile, StringComparison.OrdinalIgnoreCase)) == true) {
                var selected = await client.SetProfileAsync(
                        desiredProfile,
                        newThread: false,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                EnsureAccepted(selected, "select the configured profile");
            } else if (options.BootstrapMissingProfile) {
                var bootstrapped = await client.SetProfileAsync(
                        desiredProfile,
                        newThread: false,
                        bootstrapMissingProfile: true,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                EnsureAccepted(bootstrapped, "create the selected profile");
            } else if (!options.ApplyRuntimeOverrides) {
                throw new InvalidOperationException(
                    $"The selected chat profile '{desiredProfile}' is not available in the connected service. Select an existing profile or save this profile before sending.");
            }
        }

        if (!options.ApplyRuntimeOverrides) {
            await status("Selected existing service profile without app runtime overrides.").ConfigureAwait(false);
            return;
        }

        BuildPackToggleLists(options.PackToggles, out var enabledPackIds, out var disabledPackIds);
        var applied = await client.ApplyRuntimeSettingsAsync(
                model: options.Model,
                openAITransport: options.OpenAITransport,
                openAIBaseUrl: options.OpenAIBaseUrl ?? string.Empty,
                openAIApiKey: options.OpenAIApiKey,
                openAIAuthMode: options.OpenAIAuthMode,
                openAIBasicUsername: options.OpenAIBasicUsername,
                openAIBasicPassword: options.OpenAIBasicPassword,
                openAIAccountId: options.OpenAIAccountId ?? string.Empty,
                clearOpenAIApiKey: options.ClearOpenAIApiKey,
                clearOpenAIBasicAuth: options.ClearOpenAIBasicAuth,
                openAIStreaming: options.OpenAIStreaming,
                openAIAllowInsecureHttp: options.OpenAIAllowInsecureHttp,
                reasoningEffort: options.ReasoningEffort ?? string.Empty,
                reasoningSummary: options.ReasoningSummary ?? string.Empty,
                textVerbosity: options.TextVerbosity ?? string.Empty,
                temperature: options.Temperature,
                imageGenerationEnabled: options.ImageGenerationEnabled,
                imageGenerationQuality: options.ClearImageGenerationQuality ? string.Empty : options.ImageGenerationQuality,
                imageGenerationSize: options.ClearImageGenerationSize ? string.Empty : options.ImageGenerationSize,
                imageGenerationOutputFormat: options.ClearImageGenerationOutputFormat ? string.Empty : options.ImageGenerationOutputFormat,
                imageGenerationOutputCompression: options.ImageGenerationOutputCompression,
                clearImageGenerationOutputCompression: options.ClearImageGenerationOutputCompression,
                imageGenerationBackground: options.ClearImageGenerationBackground ? string.Empty : options.ImageGenerationBackground,
                imageGenerationOutputDirectory: options.ClearImageGenerationOutputDirectory ? string.Empty : options.ImageGenerationOutputDirectory,
                enablePackIds: enabledPackIds,
                disablePackIds: disabledPackIds,
                profileName: ChatServiceLaunchProfileOptions.NormalizeProfileName(options.SaveProfileName ?? desiredProfile),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        EnsureAccepted(applied, "apply the configured runtime settings");
    }

    private static void BuildPackToggleLists(
        IReadOnlyList<ChatServicePackToggle>? toggles,
        out string[]? enabledPackIds,
        out string[]? disabledPackIds) {
        enabledPackIds = toggles?
            .Where(static toggle => toggle.Enabled && !string.IsNullOrWhiteSpace(toggle.PackId))
            .Select(static toggle => toggle.PackId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        disabledPackIds = toggles?
            .Where(static toggle => !toggle.Enabled && !string.IsNullOrWhiteSpace(toggle.PackId))
            .Select(static toggle => toggle.PackId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (enabledPackIds is { Length: 0 }) enabledPackIds = null;
        if (disabledPackIds is { Length: 0 }) disabledPackIds = null;
    }

    private static void EnsureAccepted(AckMessage response, string action) {
        if (response.Ok) {
            return;
        }

        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(response.Message)
                ? "The chat service could not " + action + "."
                : response.Message);
    }

    internal ChatServiceProcessStartOptions CreateServiceProcessStartOptions() =>
        new() {
            PipeName = _pipeName,
            DetachedServiceMode = Detached,
            ParentProcessId = Environment.ProcessId,
            ProfileOptions = _profileOptionsProvider?.Invoke(),
            AppBaseDirectory = AppContext.BaseDirectory,
            ServiceSourceDirectory = ServiceDirectory,
            StateFolder = StateFolder,
            StartupExitProbeDelay = ServiceStartupProbeDelay
        };

    private async Task RetryConnectAsync(
        ChatServiceClient client,
        Func<string, Task> status,
        CancellationToken cancellationToken) {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= ConnectRetryCount; attempt++) {
            cancellationToken.ThrowIfCancellationRequested();
            try {
                await status($"Connecting to local chat service ({attempt}/{ConnectRetryCount})...").ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ConnectAttemptTimeout);
                await client.ConnectAsync(_pipeName, timeout.Token).ConfigureAwait(false);
                return;
            } catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                lastError = ex;
                if (attempt < ConnectRetryCount) {
                    await Task.Delay(ConnectRetryDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await client.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException("Unable to connect to the local chat service.", lastError);
    }

    private void OnClientDisconnected(ChatServiceClient client) {
        lock (_connectionStateLock) {
            if (!ReferenceEquals(_client, client))
                return;
            _client = null;
            _turnRunner = null;
            Volatile.Write(ref _metadata, null);
        }
        MetadataInvalidated?.Invoke();
        _ = DisposeDisconnectedClientAsync(client);
    }

    private async Task DisposeDisconnectedClientAsync(ChatServiceClient client) {
        try {
            await client.DisposeAsync().ConfigureAwait(false);
        } catch (Exception ex) {
            _log("Chat client cleanup failed: " + ex.Message);
        }
    }

    private async Task CancelLoginAsync(ChatServiceClient client, string loginId) {
        try {
            using var timeout = new CancellationTokenSource(LoginCancellationTimeout);
            _ = await client.RequestAsync<AckMessage>(
                    new CancelChatGptLoginRequest {
                        RequestId = "desktop-login-cancel-" + Guid.NewGuid().ToString("N"),
                        LoginId = loginId
                    },
                    timeout.Token)
                .ConfigureAwait(false);
        } catch (Exception ex) {
            _log("Sign-in cancellation was not acknowledged: " + ex.Message);
        }
    }

    private static bool IsCurrentLogin(string candidate, string? loginId) =>
        !string.IsNullOrWhiteSpace(loginId)
        && string.Equals(candidate, loginId, StringComparison.Ordinal);

    private readonly record struct ServiceConnection(
        ChatServiceClient Client,
        bool SelectedProfileSynchronized);

    private sealed record RuntimeMetadata(SessionPolicyDto? Policy, ToolDefinitionDto[]? Tools);
}
