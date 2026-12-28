using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;

namespace IntelligenceX.Desktop.Chat;

/// <summary>Asking: one question at a time goes out, the next ones wait in their chats, and an earlier one can be asked again.</summary>
internal sealed partial class ChatDesk {
    /// <summary>More than the service passes on, so it decides what fits the model.</summary>
    private const int EarlierTurns = 50;
    /// <summary>Questions that can wait in one chat.</summary>
    private const int MostWaiting = 8;
    private long _order;
    private string _notice = "";

    /// <summary>One line above the question box about something that didn't go as asked.</summary>
    public string Notice => _notice;
    public bool HasNotice => _notice.Length > 0;

    private void Say(string notice) { _notice = notice; Notify(); }

    /// <summary>Sends what the person agreed to. Only the tools the action names are on, and only for this one answer.</summary>
    public Task RunAsync(ChatAction action) => IsRunning || !IsReady || !action.CanRun ? Task.CompletedTask : SendAsync(Current ?? new(), action.Title, action.Reply, action.Changes ? action.Tools : null, approval: true);

    public void Dismiss(ChatTurn turn) {
        turn.ClearActions();
        if (Current is not { } chat) return;
        chat.Changed();
        _ = SaveAsync(chat);
        _ = SendNextAsync();
    }

    /// <summary>Asks in the open chat. While an answer comes in, the question waits its turn.</summary>
    public Task AskAsync(string question, bool fromDraft = false) {
        question = question.Trim();
        if (question.Length == 0 || !IsReady || IsRunning && Current is { Waiting.Count: >= MostWaiting }) return Task.CompletedTask;
        if (fromDraft) Draft = "";
        _notice = "";
        var chat = Current ?? new Conversation();
        Current = chat;
        if (!IsRunning) return SendAsync(chat, question);
        chat.Wait(new(question, ++_order));
        if (!Chats.Contains(chat)) Chats.Insert(0, chat);
        Refresh();
        return SaveAsync(chat);
    }

    /// <summary>Sends the question that has waited longest. A chat that waits for a decision keeps its questions.</summary>
    private Task SendNextAsync() {
        if (IsRunning || !IsReady || Chats.Where(chat => chat is { HasWaiting: true, IsHeld: false, Waits: false }).MinBy(chat => chat.Waiting[0].Order) is not { } next) return Task.CompletedTask;
        var question = next.Waiting[0];
        next.Waiting.RemoveAt(0);
        return SendAsync(next, question.Text);
    }

    /// <summary>What waits was written for the provider and account in use, so the person decides whether another one gets it.</summary>
    private void HoldWaiting() { foreach (var chat in Chats) if (chat.HasWaiting) { chat.IsHeld = true; chat.Refresh(); } }

    private void ReleaseWaiting() {
        if (Current is not { IsHeld: true } chat) return;
        chat.IsHeld = false;
        chat.Refresh();
        _ = SendNextAsync();
    }

    /// <summary>Takes a waiting question back. <paramref name="edit"/> puts it into the question box.</summary>
    public void TakeBack(WaitingQuestion question, bool edit) {
        if (Current is not { } chat || !chat.Waiting.Remove(question)) return;
        if (!chat.HasWaiting) chat.IsHeld = false;
        if (edit) Draft = Draft.Trim().Length == 0 ? question.Text : Draft.TrimEnd() + "\n\n" + question.Text;
        if (chat is { Turns.Count: 0, HasWaiting: false }) { _ = DeleteAsync(chat); return; }
        chat.Changed();
        Refresh();
        _ = SaveAsync(chat);
    }

    /// <summary>
    /// Asks a question again, changed or not. It and everything after it make room for the new answer, and come back when there is none.
    /// </summary>
    public async Task ResendAsync(ChatTurn turn, string question) {
        question = question.Trim();
        if (question.Length == 0 || !CanResend || turn.IsApproval || Current is not { } chat || !chat.Turns.Contains(turn)) return;
        _notice = "";
        var (thread, cut) = (chat.ThreadId, chat.CutFrom(turn));
        // The service remembers the old answer in its thread, so this starts another one with the turns that are left.
        chat.ThreadId = null;
        await SendAsync(chat, question, cut: cut, thread: thread);
    }

    private async Task SendAsync(Conversation chat, string question, string? send = null, ChangeTool[]? agreed = null, bool approval = false, ChatTurn[]? cut = null, string? thread = null) {
        // What another provider was told stays there.
        var earlier = chat.Turns.Where(said => Choice!.MaySee(said.Source)).TakeLast(EarlierTurns).Select(turn => new ChatEarlierTurn(turn.Question, turn.Answer)).ToArray();
        // The service's thread holds everything that was said in it, so another provider or account starts one of its own.
        if (chat.Turns.LastOrDefault() is { } before && before.Source != Choice!.Source) chat.ThreadId = null;
        ChatAction[] offered = [.. chat.Turns.LastOrDefault()?.Actions ?? []];
        var sent = false;
        var turn = chat.Ask(question, Choice!.Source, approval);
        Chats.Remove(chat);
        Chats.Insert(0, chat);
        _running = chat;
        if (IsStart && approval) Current = chat;
        using var stop = _stop = new CancellationTokenSource();
        Refresh();
        // The file keeps the old answer until there is a new one.
        var saving = cut is null ? SaveAsync(chat) : Task.CompletedTask;
        var id = "desktop-" + Guid.NewGuid().ToString("N");
        try {
            await _runtime.EnsureRequestMetadataAsync(stop.Token);
            // Without the list there is no way to tell which tools can change something, so nothing is sent.
            var tools = _runtime.ToolDefinitions ?? throw new InvalidOperationException("The chat service didn't say which tools it has.");
            var hidden = Hidden();
            var changing = tools.Where(tool => tool.IsWriteCapable).Select(tool => tool.Name).ToArray();
            var held = !TakesTools(Selected()) ? ToolNames() : changing.Where(tool => agreed?.Any(one => string.Equals(one.Name, tool, StringComparison.OrdinalIgnoreCase)) != true).ToArray();
            var names = tools.GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First().DisplayName ?? group.Key, StringComparer.OrdinalIgnoreCase);
            string Name(string tool) => names.GetValueOrDefault(tool, tool);
            var request = new ChatRequest {
                RequestId = id, ThreadId = chat.ThreadId, NewThread = true, Text = send ?? question,
                // The service forgets a chat when it restarts. It passes these on only then.
                EarlierTurns = earlier.Length > 0 ? earlier : null,
                Options = new() { Model = Choice?.Model, ReasoningEffort = EffortToSend(), DisabledPackIds = hidden.Length > 0 ? hidden : null, DisabledTools = held.Length > 0 ? held : null }
            };
            ValueTask Update(ChatTurnUpdate update, CancellationToken _) { _ui(() => turn.Apply(update, Name)); return ValueTask.CompletedTask; }
            ChatTurnRunResult result;
            sent = true;
            try { result = await _runtime.RunTurnAsync(request, Update, stop.Token); }
            catch (Exception error) when (!stop.IsCancellationRequested && chat.ThreadId is not null && ChatThreadRecoveryHeuristics.IsMissingTransportThreadError(error)) {
                chat.ThreadId = null;
                turn.Restart();
                result = await _runtime.RunTurnAsync(request with { ThreadId = null }, Update, stop.Token);
            }
            if (!string.IsNullOrWhiteSpace(result.Response.ThreadId)) chat.ThreadId = result.Response.ThreadId;
            turn.Finish(result.Response, Name, changing);
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
            // The service works on one answer at a time, so the next question has to wait until this one has ended there.
            if (sent) await CancelAsync(id);
            turn.End(AnswerState.Stopped);
        } catch (ChatServiceRequestException error) when (error.Code == "not_authenticated") {
            turn.End(AnswerState.Failed, "You need to sign in first.");
            _link = ChatLink.SignIn;
        } catch (Exception error) when (error is not OutOfMemoryException) {
            DeskLog.Write("Answer failed: " + error);
            turn.End(AnswerState.Failed, await ExplainAsync(error, error.Message));
        }
        if (!sent) turn.OfferAgain(offered);
        if (turn.State is not AnswerState.Done) {
            chat.IsHeld = chat.HasWaiting;
            if (cut is not null && !turn.HasAnswer) {
                chat.CutFrom(turn);
                foreach (var old in cut) chat.Turns.Add(old);
                chat.ThreadId = thread;
                _notice = turn.State is AnswerState.Stopped ? "Stopped before there was a new answer, so the earlier one is back." : "There is no new answer, so the earlier one is back. " + turn.Error;
            }
        }
        chat.Changed();
        // In the queue before the chat can be deleted, so a deleted chat is not written again.
        var last = SaveAsync(chat);
        (_running, _stop) = (null, null);
        Refresh();
        await Task.WhenAll(saving, last, SendNextAsync());
    }

    private async Task SaveAsync(Conversation chat) { var saved = await _store.SaveAsync(chat.Save()); _ui(() => chat.Saved(saved)); }

    private async Task CancelAsync(string id) {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _runtime.CancelTurnAsync(id, limit.Token).WaitAsync(limit.Token); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("The service didn't confirm the stop: " + error.Message); }
    }
}
