using System.Collections.ObjectModel;
using System.ComponentModel;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Client;

namespace IntelligenceX.Desktop.Chat;

internal enum AnswerState { Working, Done, Stopped, Failed }
internal enum StepState { Working, Done, Failed }

/// <summary>One tool the assistant used for an answer.</summary>
internal sealed record ChatStep(string Id, string Name, StepState State, double Seconds, string? Note) {
    public bool IsWorking => State == StepState.Working;
    public bool IsDone => State == StepState.Done;
    public bool IsFailed => State == StepState.Failed;
    public string Time => Seconds >= 0.05 ? ChatWords.Seconds(Seconds) : "";
}

/// <summary>Something the assistant asks to do next. <paramref name="Changes"/> means it said it would change something.</summary>
internal sealed record ChatAction(string Title, string Request, string Reply, bool Changes);

/// <summary>A question and everything that came back. This is also how it is stored.</summary>
internal sealed record SavedTurn(string Question, string Answer, AnswerState State, string? Error, ChatStep[] Steps, ChatAction[] Actions, double Seconds, string? Source = null);

internal sealed record SavedChat(string Id, string Title, string? ThreadId, DateTimeOffset AtUtc, SavedTurn[] Turns);

internal abstract class Bindable : INotifyPropertyChanged {
    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>An empty name means every property.</summary>
    protected void Notify(string name = "") => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>A question and its answer as it comes in.</summary>
internal sealed class ChatTurn(string question, string? source = null) : Bindable {
    // Far more than a model writes at once. A stopped answer is kept from here, so its beginning has to stay.
    private const int LongestAnswer = 1024 * 1024;
    private readonly ChatTurnTextAccumulator _text = new(LongestAnswer);
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private double _seconds;
    private bool _startsOver;

    public string Question => question;
    /// <summary>Who was asked. Null in chats stored before this was kept.</summary>
    public string? Source => source;
    public string Answer { get; private set; } = "";
    public AnswerState State { get; private set; } = AnswerState.Working;
    public string? Error { get; private set; }
    public ObservableCollection<ChatStep> Steps { get; } = [];
    public ObservableCollection<ChatAction> Actions { get; } = [];

    public bool HasAnswer => Answer.Length > 0;
    public bool HasError => Error is not null;
    public bool HasSteps => Steps.Count > 0;
    public bool HasActions => Actions.Count > 0;
    public bool IsWorking => State == AnswerState.Working;
    public bool IsStopped => State == AnswerState.Stopped;
    public string StepLine => ChatWords.StepLine(Steps, IsWorking, HasAnswer, _seconds);
    public bool HasStepLine => StepLine.Length > 0;

    /// <summary>Takes one update from the service. One that arrives after the answer is complete changes nothing.</summary>
    public void Apply(ChatTurnUpdate update, Func<string, string> nameOf) {
        if (!IsWorking) return;
        switch (update) {
            case ChatTurnStatusUpdate { Status: { ToolCallId: { Length: > 0 } id, ToolName: { Length: > 0 } tool } status }: Step(id, nameOf(tool), status); break;
            // The model is asked again, so what it writes next replaces this draft.
            case ChatTurnStatusUpdate { Status.Status: ChatStatusCodes.Thinking or ChatStatusCodes.PhasePlan or ChatStatusCodes.PhaseExecute or ChatStatusCodes.PhaseReview }: _startsOver = true; return;
            case ChatTurnDeltaUpdate delta: StartOver(); Answer = Visible(_text.Append(delta.Delta.Text)); break;
            case ChatTurnProvisionalUpdate draft: StartOver(); Answer = Visible(_text.Append(draft.Provisional.Text, fromProvisionalEvent: true)); break;
            case ChatTurnInterimUpdate { Interim.Text: { Length: > 0 } text } when text.StartsWith(_text.Snapshot(), StringComparison.Ordinal): Answer = Visible(text); break;
            default: return;
        }
        Notify();
    }

    private void StartOver() {
        if (_startsOver) _text.Reset();
        _startsOver = false;
    }

    private void Step(string id, string name, ChatStatusMessage status) {
        StepState? state = status.Status switch {
            ChatStatusCodes.ToolCall or ChatStatusCodes.ToolRunning or ChatStatusCodes.ToolHeartbeat => StepState.Working,
            ChatStatusCodes.ToolCompleted or ChatStatusCodes.ToolRecovered => StepState.Done,
            ChatStatusCodes.ToolCanceled => StepState.Failed,
            _ => null
        };
        if (state is not { } next) return;
        var index = IndexOf(id);
        var step = new ChatStep(id, name, next, (status.DurationMs ?? 0) / 1000d, null);
        if (index < 0) Steps.Add(step);
        else if (Steps[index].IsWorking || next != StepState.Working) Steps[index] = step;
    }

    private int IndexOf(string id) {
        for (var index = 0; index < Steps.Count; index++) if (Steps[index].Id == id) return index;
        return -1;
    }

    public void Finish(ChatResultMessage result, Func<string, string> nameOf) {
        ActionModelProtocol.TryStripAndExtractPendingActions(result.Text, out var actions, out var text);
        // Some models leave the final message empty after they have already written the answer.
        if (text.Length > 0 || actions.Count > 0) Answer = text;
        foreach (var action in actions) Actions.Add(new(action.Title.Length > 0 ? action.Title : action.Request, action.Request, action.Reply, action.Mutating == true));
        foreach (var call in result.Tools?.Calls ?? []) {
            var output = result.Tools!.Outputs.FirstOrDefault(item => item.CallId == call.CallId);
            var index = IndexOf(call.CallId);
            var seconds = index < 0 ? 0 : Steps[index].Seconds;
            var step = new ChatStep(call.CallId, nameOf(call.Name), output?.Ok == false ? StepState.Failed : StepState.Done, seconds, output?.Error);
            if (index < 0) Steps.Add(step); else Steps[index] = step;
        }
        End(AnswerState.Done, Answer.Length == 0 && Actions.Count == 0 ? "The model sent back an empty answer. Ask again, or word it differently." : null);
    }

    public void End(AnswerState state, string? error = null) {
        State = error is null ? state : AnswerState.Failed;
        Error = error;
        _seconds = (DateTimeOffset.UtcNow - _started).TotalSeconds;
        for (var index = 0; index < Steps.Count; index++) if (Steps[index].IsWorking) Steps[index] = Steps[index] with { State = StepState.Failed };
        Notify();
    }

    /// <summary>The service lost its side of the conversation, so the same question is asked once more.</summary>
    public void Restart() { _text.Reset(); Answer = ""; Steps.Clear(); Notify(); }

    public void ClearActions() { Actions.Clear(); Notify(); }

    /// <summary>What the person picked was never sent, so it is offered here again.</summary>
    public void OfferAgain(IEnumerable<ChatAction> actions) { foreach (var action in actions) Actions.Add(action); Notify(); }

    // Machine-readable action blocks are cut off as they stream in; they become cards when the answer is complete.
    private static string Visible(string text) => ActionModelProtocol.BeforeActions(text);

    public SavedTurn Save() => new(Question, Answer, State, Error, [.. Steps], [.. Actions], _seconds, Source);

    public static ChatTurn From(SavedTurn saved) {
        var turn = new ChatTurn(saved.Question, saved.Source) {
            Answer = saved.Answer ?? "", Error = saved.Error, _seconds = saved.Seconds,
            // The app closed while this one was being answered.
            State = saved.State == AnswerState.Working ? AnswerState.Stopped : saved.State
        };
        foreach (var step in saved.Steps ?? []) turn.Steps.Add(step);
        foreach (var action in saved.Actions ?? []) turn.Actions.Add(action);
        return turn;
    }
}

/// <summary>One chat: its questions and answers, and the service's id for it.</summary>
internal sealed class Conversation : Bindable {
    public string Id { get; private init; } = Guid.NewGuid().ToString("N");
    public string Title { get; private set; } = "New chat";
    public string? ThreadId { get; set; }
    public DateTimeOffset AtUtc { get; private set; } = DateTimeOffset.UtcNow;
    /// <summary>The latest messages are only on screen: they could not be written down.</summary>
    public bool IsUnsaved { get; private set; }

    public void Saved(bool done) { if (IsUnsaved == !done) return; IsUnsaved = !done; Notify(); }

    public ObservableCollection<ChatTurn> Turns { get; } = [];
    public bool IsWorking => Turns.LastOrDefault()?.IsWorking == true;
    /// <summary>The last answer ends with something for the person to decide.</summary>
    public bool Waits => Turns.LastOrDefault() is { IsWorking: false, HasActions: true };

    public ChatTurn Ask(string question, string? source = null) {
        if (Turns.Count == 0) Title = ChatWords.Title(question);
        else foreach (var earlier in Turns) if (earlier.HasActions) earlier.ClearActions();
        var turn = new ChatTurn(question, source);
        Turns.Add(turn);
        Changed();
        return turn;
    }

    public void Changed() { AtUtc = DateTimeOffset.UtcNow; Notify(); }

    public SavedChat Save() => new(Id, Title, ThreadId, AtUtc, Turns.Select(turn => turn.Save()).ToArray());

    public static Conversation From(SavedChat saved) {
        var chat = new Conversation { Id = saved.Id, Title = saved.Title, ThreadId = saved.ThreadId, AtUtc = saved.AtUtc };
        foreach (var turn in saved.Turns ?? []) chat.Turns.Add(ChatTurn.From(turn));
        return chat;
    }
}

internal static class ChatWords {
    public static string Title(string question) {
        var line = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 60 ? line[..59].TrimEnd() + "…" : line;
    }

    public static string Seconds(double seconds) => seconds < 60 ? seconds.ToString(seconds < 10 ? "0.0" : "0") + " s" : (int)(seconds / 60) + " min " + (int)(seconds % 60) + " s";

    /// <summary>One line about the work: what runs now, or what was used and how long it all took.</summary>
    public static string StepLine(IReadOnlyList<ChatStep> steps, bool working, bool answering, double seconds) {
        if (working) return steps.LastOrDefault(step => step.IsWorking) is { } now ? now.Name : answering ? "" : steps.Count > 0 ? "Reading the results" : "Thinking";
        if (steps.Count == 0) return "";
        var failed = steps.Count(step => step.IsFailed);
        return "Used " + (steps.Count == 1 ? steps[0].Name : steps.Count + " tools") + (failed > 0 && steps.Count > 1 ? ", " + failed + " failed" : failed > 0 ? ", it failed" : "") + " · " + Seconds(seconds);
    }
}
