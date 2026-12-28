using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;

namespace IntelligenceX.Chat.Client;

internal sealed record ChatLoginPrompt(string LoginId, string PromptId, string PromptText);

internal sealed record ChatLoginResult(
    bool IsAuthenticated,
    string? AccountId,
    string? Error = null,
    bool IsCanceled = false);

internal sealed class ChatLoginCallbacks {
    public Func<string, Task> Status { get; init; } = _ => Task.CompletedTask;

    public Func<Uri, Task> OpenUrl { get; init; } = _ => Task.CompletedTask;

    /// <summary>Shows a short code to type on the sign-in page. Without it the page opens and the code goes to <see cref="Status"/>.</summary>
    public Func<string, Uri, Task>? ShowCode { get; init; }

    public Func<ChatLoginPrompt, Task<string?>> PromptForInput { get; init; } = _ => Task.FromResult<string?>(null);
}

/// <summary>
/// What a desktop shell needs from the chat service: signing in and running turns.
/// </summary>
internal interface IChatRuntime {
    Task<ChatTurnRunResult> RunTurnAsync(
        ChatRequest request,
        Func<ChatTurnUpdate, CancellationToken, ValueTask>? onUpdate,
        CancellationToken cancellationToken);

    Task CancelTurnAsync(
        string requestId,
        CancellationToken cancellationToken);

    Task<ChatLoginResult> EnsureLoginAsync(
        Func<string, Task> status,
        CancellationToken cancellationToken);

    Task<ChatLoginResult> StartLoginAsync(
        ChatLoginCallbacks callbacks,
        CancellationToken cancellationToken);
}

/// <summary>
/// A runtime that also says what the service offers: its tool packs, its tools and its model.
/// </summary>
internal interface IChatServiceRuntime : IChatRuntime {
    SessionPolicyDto? SessionPolicy { get; }

    IReadOnlyList<ToolDefinitionDto>? ToolDefinitions { get; }

    Task EnsureRequestMetadataAsync(CancellationToken cancellationToken);

    /// <summary>Asks the provider which models there are.</summary>
    Task<IReadOnlyList<ModelInfoDto>> ListModelsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Hands the service a key for the server it uses, or removes it when null. The service keeps it encrypted in the profile
    /// that the launch options name, so the key is never on a command line or in a settings file.
    /// </summary>
    Task SaveKeyAsync(string? key, CancellationToken cancellationToken);

    /// <summary>Stops the service this shell started, so the next request starts it with the current options.</summary>
    Task RestartAsync(CancellationToken cancellationToken);
}
