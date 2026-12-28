using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;

namespace IntelligenceX.Desktop.Chat;

/// <summary>A made-up chat service for <c>--sample</c> and the pictures. It talks to nothing.</summary>
internal sealed class SampleChat(bool signedIn = true, string? code = null, bool expires = false) : IChatServiceRuntime {
    private const string Text = """
        ## One link is broken. The rest is fine.

        `DC04` hasn't pulled changes from `DC01` for **6 hours**. Its event log shows RPC errors that start at the same time.

        | Controller | Site | Last pull | Result |
        | --- | --- | --- | --- |
        | DC01 | Headquarters | 2 min ago | OK |
        | DC02 | Headquarters | 3 min ago | OK |
        | DC04 | Branch | 6 h ago | 1722, RPC unavailable |

        What to check:

        1. The firewall between the two sites lets RPC through: TCP 135 and the dynamic range.
        2. `DC04` resolves `DC01.contoso.com`.

        [Action]
        ix:action:v1
        id: sync-dc04
        title: Force replication on DC04?
        request: DC04 pulls every pending change from DC01 for contoso.com. Nothing is deleted.
        mutating: true
        tools: ad_replication_sync
        reply: /act sync-dc04
        """;

    public SessionPolicyDto? SessionPolicy { get; } = new() {
        ReadOnly = true, DangerousToolsEnabled = false, MaxToolRounds = 24, ParallelTools = true, AllowMutatingParallelToolCalls = false,
        RuntimeIdentity = new() { Transport = "sample", Model = "sample model" },
        Packs = [Pack("active_directory", "ADPlayground"), Pack("testimox", "TestimoX"), Pack("eventlog", "Event Log"), Pack("system", "ComputerX"), Pack("dnsclientx", "DnsClientX"), Pack("domaindetective", "DomainDetective")]
    };
    public IReadOnlyList<ToolDefinitionDto>? ToolDefinitions { get; } = [
        new() { Name = "ad_replication_summary", Description = "", DisplayName = "Replication summary" }, new() { Name = "eventlog_live_query", Description = "", DisplayName = "Event log query" },
        new() { Name = "ad_replication_sync", Description = "", DisplayName = "Replicate now", IsWriteCapable = true }];

    private static ToolPackInfoDto Pack(string id, string name) => new() { Id = id, Name = name, Tier = CapabilityTier.ReadOnly, Enabled = true, IsDangerous = false };

    public Task EnsureRequestMetadataAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<ChatLoginResult> EnsureLoginAsync(Func<string, Task> status, CancellationToken cancellationToken) => Task.FromResult(new ChatLoginResult(signedIn, signedIn ? "one" : null));
    public async Task<ChatLoginResult> StartLoginAsync(ChatLoginCallbacks callbacks, CancellationToken cancellationToken) {
        if (code is null) return new(true, null);
        await callbacks.ShowCode!(code, new("https://github.com/login/device"));
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new(true, null);
    }
    public Task<IReadOnlyList<ModelInfoDto>> ListModelsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ModelInfoDto>>([
        new() { Id = "sample", Model = "sample model", DisplayName = "Sample model", IsDefault = true, DefaultReasoningEffort = "medium", SupportedReasoningEfforts = [new() { ReasoningEffort = "low" }, new() { ReasoningEffort = "medium" }, new() { ReasoningEffort = "high" }] }, new() { Id = "small", Model = "small sample", DisplayName = "Small sample", Capabilities = ["vision"] }]);
    public Task SaveKeyAsync(string? key, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RestartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CancelTurnAsync(string requestId, CancellationToken cancellationToken) { _turn?.Cancel(); return Task.CompletedTask; }
    private CancellationTokenSource? _turn;

    public async Task<ChatTurnRunResult> RunTurnAsync(ChatRequest request, Func<ChatTurnUpdate, CancellationToken, ValueTask>? onUpdate, CancellationToken cancellationToken) {
        if (expires && request.EarlierTurns is not null) { signedIn = false; throw new ChatServiceRequestException("The sign-in has expired.", "not_authenticated"); }
        using var turn = _turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = turn.Token;
        ToolCallDto[] calls = [new() { CallId = "1", Name = "ad_replication_summary", ArgumentsJson = "{}" }, new() { CallId = "2", Name = "eventlog_live_query", ArgumentsJson = "{}" }];
        async Task Say(ChatServiceMessage message, int wait) { if (onUpdate is null) return; await onUpdate(ChatTurnUpdate.FromMessage(message)!, cancellationToken); await Task.Delay(wait, cancellationToken); }
        foreach (var call in calls) {
            ChatStatusMessage Status(string status) => new() { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "sample", Status = status, ToolName = call.Name, ToolCallId = call.CallId, DurationMs = 1200 };
            await Say(Status(ChatStatusCodes.ToolRunning), 900);
            await Say(Status(ChatStatusCodes.ToolCompleted), 200);
        }
        foreach (var part in Text.Chunk(24)) await Say(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "sample", Text = new(part) }, 30);
        _turn = null;
        return new(Result(request.RequestId, calls), null);
    }

    private static ChatResultMessage Result(string id, ToolCallDto[] calls) => new() {
        Kind = ChatServiceMessageKind.Response, RequestId = id, ThreadId = "sample", Text = Text,
        Tools = new() { Calls = calls, Outputs = calls.Select(call => new ToolOutputDto { CallId = call.CallId, Output = "{}", Ok = true }).ToArray() }
    };
}
