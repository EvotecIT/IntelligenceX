using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;
using IntelligenceX.Desktop.Chat;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public sealed class ChatDeskTests : IDisposable {
    private const string Approval = "Ready.\n\n[Action]\nix:action:v1\nid: sync\ntitle: Replicate now?\nrequest: Pull changes on DC04.\nMUTATINGreply: /act sync";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ix-chats-" + Guid.NewGuid().ToString("N"));
    private readonly FakeService _service = new();
    private readonly ChatDesk _desk;

    public ChatDeskTests() => _desk = Desk();
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private ChatDesk Desk() {
        var desk = new ChatDesk(_service, new ChatStore(_folder), run => run(), _ => { });
        desk.Apply(UseCase.All);
        return desk;
    }

    [Fact]
    public async Task Text_and_tools_show_while_the_answer_comes_in() {
        var seen = new List<string>();
        _service.Turn = async (request, update, _) => {
            await update(Status(request, ChatStatusCodes.ToolRunning));
            seen.Add(_desk.Current!.Turns[0].StepLine);
            await update(Status(request, ChatStatusCodes.ToolCompleted));
            await update(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Text = "All " })!);
            seen.Add(_desk.Current.Turns[0].Answer);
            return Answer(request, "All good");
        };
        await _desk.ConnectAsync();
        await _desk.AskAsync("Is replication healthy?");
        var turn = Assert.Single(_desk.Current!.Turns);
        Assert.Equal(["Replication summary", "All "], seen);
        Assert.Equal(("All good", AnswerState.Done), (turn.Answer, turn.State));
        Assert.True(Assert.Single(turn.Steps).IsDone);
        Assert.Equal("t", _desk.Current.ThreadId);
    }

    [Theory]
    [InlineData("mutating: true\n", true)]
    [InlineData("mutating: false\n", false)]
    [InlineData("", false)]
    public async Task Tools_that_change_things_are_on_only_for_an_approved_change(string field, bool allowed) {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, request.Text == "/act sync" ? "Done" : Approval.Replace("MUTATING", field)));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Fix it");
        Assert.True(_desk.Current!.Waits);
        await _desk.RunAsync(_desk.Current.Turns[0].Actions[0]);
        await _desk.AskAsync("And now?");
        Assert.Equal(["ad_reset"], Held(0));
        Assert.Equal(allowed ? [] : ["ad_reset"], Held(1));
        Assert.Equal(["ad_reset"], Held(2));
        Assert.Equal("Replicate now?", _desk.Current.Turns[1].Question);
        Assert.False(_desk.Current.Turns[0].HasActions);

        List<string> Held(int turn) => [.. _service.Asked[turn].Options!.DisabledTools ?? []];
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_service_does_not_list_its_tools() {
        await _desk.ConnectAsync();
        _service.ToolDefinitions = null;
        await _desk.AskAsync("Hello");
        Assert.Empty(_service.Asked);
        Assert.Equal(AnswerState.Failed, _desk.Current!.Turns[0].State);
    }

    [Fact]
    public async Task A_use_that_is_off_takes_its_packs_along_but_not_shared_or_added_ones() {
        await _desk.ConnectAsync();
        _desk.Apply(UseCase.All.Where(use => use.Id != "active-directory").ToArray());
        await _desk.AskAsync("Hello");
        var off = _service.Asked[0].Options!.DisabledPackIds!;
        Assert.Contains("active_directory", off);
        Assert.DoesNotContain("eventlog", off);
        Assert.DoesNotContain("my_plugin", off);
        Assert.Equal("2 tool packs ready", _desk.Line);
    }

    [Fact]
    public async Task Stop_keeps_what_was_written_and_tells_the_service() {
        _service.Turn = async (request, update, stop) => {
            await update(ChatTurnUpdate.FromMessage(new ChatDeltaMessage { Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Text = "Half" })!);
            _desk.Stop.Execute(null);
            await Task.Delay(Timeout.Infinite, stop);
            return Answer(request, "never");
        };
        await _desk.ConnectAsync();
        await _desk.AskAsync("Long question");
        Assert.Equal(("Half", AnswerState.Stopped), (_desk.Current!.Turns[0].Answer, _desk.Current.Turns[0].State));
        Assert.Equal(_service.Asked[0].RequestId, _service.Canceled);
        Assert.False(_desk.IsRunning);
    }

    [Fact]
    public async Task A_conversation_the_service_forgot_is_started_again_once() {
        await _desk.ConnectAsync();
        await _desk.AskAsync("First");
        _service.Turn = (request, _, _) => request.ThreadId is null ? Task.FromResult(Answer(request, "Back", "t2")) : throw new InvalidOperationException("Transport thread not found.");
        await _desk.AskAsync("Second");
        Assert.Equal("Back", _desk.Current!.Turns[1].Answer);
        Assert.Equal("t2", _desk.Current.ThreadId);
    }

    [Fact]
    public async Task Signing_in_opens_the_question_box() {
        _service.SignedIn = false;
        await _desk.ConnectAsync();
        Assert.True(_desk.NeedsSignIn);
        await _desk.AskAsync("Too early");
        Assert.Empty(_service.Asked);
        _desk.SignIn.Execute(null);
        Assert.True(_desk.IsReady);
    }

    [Fact]
    public async Task A_service_that_does_not_start_says_so_and_can_be_tried_again() {
        _service.Broken = new IOException("The service file is missing.");
        await _desk.ConnectAsync();
        Assert.True(_desk.HasFailed);
        Assert.Equal("The service file is missing.", _desk.Problem);
        _service.Broken = null;
        await _desk.ConnectAsync();
        Assert.True(_desk.IsReady);
    }

    [Fact]
    public async Task Chats_come_back_after_a_restart_and_deleted_ones_do_not() {
        _service.Turn = (request, _, _) => Task.FromResult(Answer(request, Approval.Replace("MUTATING", "mutating: true\n")));
        await _desk.ConnectAsync();
        await _desk.AskAsync("Keep this");
        _desk.Open(null);
        await _desk.AskAsync("Drop this");
        var dropped = _desk.Current!.Id;
        _desk.Delete.Execute(null);
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(Path.Combine(_folder, dropped + ".json")), 5000));
        var next = Desk();
        await next.LoadAsync();
        var chat = Assert.Single(next.Chats);
        Assert.Equal(("Keep this", "Ready.", "t"), (chat.Title, chat.Turns[0].Answer, chat.ThreadId));
        Assert.True(chat.Waits);
        Assert.True(chat.Turns[0].Actions[0].Changes);
    }

    private static ChatTurnUpdate Status(ChatRequest request, string status) => ChatTurnUpdate.FromMessage(new ChatStatusMessage {
        Kind = ChatServiceMessageKind.Event, RequestId = request.RequestId, ThreadId = "t", Status = status, ToolName = "ad_replication_summary", ToolCallId = "1", DurationMs = 100 })!;

    private static ChatTurnRunResult Answer(ChatRequest request, string text, string thread = "t") =>
        new(new() { Kind = ChatServiceMessageKind.Response, RequestId = request.RequestId, ThreadId = thread, Text = text }, null);

    private sealed class FakeService : IChatServiceRuntime {
        public bool SignedIn = true;
        public Exception? Broken;
        public string? Canceled;
        public List<ChatRequest> Asked { get; } = [];
        public Func<ChatRequest, Func<ChatTurnUpdate, ValueTask>, CancellationToken, Task<ChatTurnRunResult>> Turn = (request, _, _) => Task.FromResult(Answer(request, "Answer"));

        public SessionPolicyDto? SessionPolicy { get; } = new() {
            ReadOnly = true, DangerousToolsEnabled = false, MaxToolRounds = 1, ParallelTools = true, AllowMutatingParallelToolCalls = false,
            Packs = [.. new[] { "active_directory", "eventlog", "my_plugin" }.Select(id => new ToolPackInfoDto { Id = id, Name = id, Tier = CapabilityTier.ReadOnly, Enabled = true, IsDangerous = false })]
        };
        public IReadOnlyList<ToolDefinitionDto>? ToolDefinitions { get; set; } = [
            new() { Name = "ad_replication_summary", Description = "", DisplayName = "Replication summary" }, new() { Name = "ad_reset", Description = "", IsWriteCapable = true }];

        public Task EnsureRequestMetadataAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ChatLoginResult> EnsureLoginAsync(Func<string, Task> status, CancellationToken cancellationToken) => Broken is { } error ? Task.FromException<ChatLoginResult>(error) : Task.FromResult(new ChatLoginResult(SignedIn, null));
        public Task<ChatLoginResult> StartLoginAsync(ChatLoginCallbacks callbacks, CancellationToken cancellationToken) => Task.FromResult(new ChatLoginResult(SignedIn = true, null));
        public Task CancelTurnAsync(string requestId, CancellationToken cancellationToken) { Canceled = requestId; return Task.CompletedTask; }
        public Task<ChatTurnRunResult> RunTurnAsync(ChatRequest request, Func<ChatTurnUpdate, CancellationToken, ValueTask>? onUpdate, CancellationToken cancellationToken) {
            Asked.Add(request);
            return Turn(request, update => onUpdate!(update, cancellationToken), cancellationToken);
        }
    }
}
