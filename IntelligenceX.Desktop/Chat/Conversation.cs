using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json.Serialization;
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

/// <summary>A tool that can change something, and what a person calls it.</summary>
internal sealed record ChangeTool(string Name, string Label);

/// <summary>
/// Something the assistant asks to do next. <paramref name="Changes"/> means it said it would change something, and
/// <paramref name="Tools"/> are the only tools that agreeing turns on for that.
/// </summary>
internal sealed record ChatAction(string Title, string Request, string Reply, bool Changes, ChangeTool[]? Tools = null) {
    /// <summary>Those of <see cref="Tools"/> that are there now. All of them until that was checked.</summary>
    [JsonIgnore] public ChangeTool[]? Usable { get => field ?? Tools; private init; }
    /// <summary>A change that doesn't say which tool makes it, or whose tools are gone, can't be agreed to.</summary>
    [JsonIgnore] public bool CanRun => !IsForeign && (!Changes || Usable is { Length: > 0 });
    /// <summary>Who suggested it, as in <see cref="ChatChoice.Source"/>. It stays with the action when that moves to another turn.</summary>
    public string? Source { get; init; }
    /// <summary>Another provider or account suggested it, and agreeing is an answer to that one only.</summary>
    [JsonIgnore] public bool IsForeign { get; private init; }

    /// <summary>The same action for the tools there are now, where null means they aren't known. It can't run when <paramref name="from"/>, who suggested it, isn't <paramref name="now"/>.</summary>
    public ChatAction With(string[]? tools, string? from, string now) {
        if (from == now == IsForeign) return (this with { IsForeign = from != now }).With(tools, from, now);
        if (tools is null || Tools is not { Length: > 0 }) return this;
        var usable = Tools.Where(tool => tools.Contains(tool.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
        return usable.SequenceEqual(Usable!) ? this : this with { Usable = usable };
    }

    private static string Names(ChangeTool[] tools) => string.Join(", ", tools.Select(tool => tool.Label == tool.Name ? tool.Name : tool.Label + " (" + tool.Name + ")"));
    [JsonIgnore] public string Effect => IsForeign ? "This was suggested to another provider or account, so it can't run here. Ask the question again to get it from the one in use."
        : !Changes ? "" : CanRun
        ? "This changes something. For this answer only, it can use " + Names(Usable!) + "."
        : Tools is { Length: > 0 } ? "This would change something with " + Names(Tools) + ", which isn't available now, so it can't run."
        : "This would change something, but it doesn't say which tool it needs, so it can't run. Ask again and have it name the tool.";
    [JsonIgnore] public bool HasEffect => Effect.Length > 0;
}

/// <summary>A question and everything that came back. This is also how it is stored.</summary>
internal sealed record SavedTurn(string Question, string Answer, AnswerState State, string? Error, ChatStep[] Steps, ChatAction[] Actions, double Seconds, string? Source = null, bool Approval = false);

internal sealed record SavedChat(string Id, string Title, string? ThreadId, DateTimeOffset AtUtc, SavedTurn[] Turns, bool Pinned = false, bool Named = false, string[]? Waiting = null);

/// <summary>A question written while an answer was coming in. <paramref name="Order"/> is its place among all chats.</summary>
internal sealed class WaitingQuestion(string text, long order) {
    public string Text => text;
    public long Order => order;
}

internal abstract class Bindable : INotifyPropertyChanged {
    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>An empty name means every property.</summary>
    protected void Notify(string name = "") => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>A question and its answer as it comes in.</summary>
internal sealed class ChatTurn(string question, string? source = null, bool approval = false) : Bindable {
    // Far more than a model writes at once. A stopped answer is kept from here, so its beginning has to stay.
    private const int LongestAnswer = 1024 * 1024;
    private readonly ChatTurnTextAccumulator _text = new(LongestAnswer);
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private double _seconds;
    private bool _startsOver, _isLast, _isStopping;

    public string Question => question;
    /// <summary>Who was asked. Null in chats stored before this was kept.</summary>
    public string? Source => source;
    /// <summary>The person agreed to an action here. It ran once, so it is never sent again on its own.</summary>
    public bool IsApproval => approval;
    public bool CanEdit => !approval;
    /// <summary>The newest question of its chat.</summary>
    public bool IsLast { get => _isLast; set { if (_isLast == value) return; _isLast = value; Notify(nameof(IsLast)); Notify(nameof(CanRetry)); } }
    public bool CanRetry => _isLast && !IsWorking && !approval;
    /// <summary>Stop was pressed and the service hasn't confirmed it yet.</summary>
    public bool IsStopping { get => _isStopping; set { _isStopping = value; Notify(); } }
    /// <summary>The question is open for changes, and <see cref="Rewrite"/> is what it says so far.</summary>
    public bool IsEditing { get; private set; }
    public string Rewrite { get; set; } = "";
    public void Edit(bool on) { if (IsEditing == on) return; (IsEditing, Rewrite) = (on, question); Notify(); }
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
    public string StepLine => IsStopping && IsWorking ? "Stopping" : ChatWords.StepLine(Steps, IsWorking, HasAnswer, _seconds);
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

    /// <summary><paramref name="changeTools"/> are the tools that can change something. Other names an action gives turn nothing on.</summary>
    public void Finish(ChatResultMessage result, Func<string, string> nameOf, IReadOnlyCollection<string> changeTools) {
        ActionModelProtocol.TryStripAndExtractPendingActions(result.Text, out var actions, out var text);
        // Some models leave the final message empty after they have already written the answer.
        if (text.Length > 0 || actions.Count > 0) Answer = text;
        foreach (var action in actions) Actions.Add(new(action.Title.Length > 0 ? action.Title : action.Request, action.Request, action.Reply, action.Mutating == true,
            changeTools.Where(tool => action.Tools.Contains(tool, StringComparer.OrdinalIgnoreCase)).Select(tool => new ChangeTool(tool, nameOf(tool))).ToArray()) { Source = Source });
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

    public void CheckActions(string[] tools, string choice) {
        for (var index = 0; index < Actions.Count; index++) if (Actions[index].With(tools, Actions[index].Source ?? Source, choice) is var now && !ReferenceEquals(now, Actions[index])) Actions[index] = now;
    }

    public void ClearActions() { Actions.Clear(); Notify(); }

    /// <summary>What the person picked was never sent, so it is offered here again.</summary>
    public void OfferAgain(IEnumerable<ChatAction> actions) { foreach (var action in actions) Actions.Add(action); Notify(); }

    // Machine-readable action blocks are cut off as they stream in; they become cards when the answer is complete.
    private static string Visible(string text) => ActionModelProtocol.BeforeActions(text);

    public SavedTurn Save() => new(Question, Answer, State, Error, [.. Steps], [.. Actions], _seconds, Source, approval);

    public static ChatTurn From(SavedTurn saved) {
        var turn = new ChatTurn(saved.Question, saved.Source, saved.Approval) {
            Answer = saved.Answer ?? "", Error = saved.Error, _seconds = saved.Seconds,
            // The app closed while this one was being answered.
            State = saved.State == AnswerState.Working ? AnswerState.Stopped : saved.State
        };
        foreach (var step in saved.Steps ?? []) turn.Steps.Add(step);
        foreach (var action in saved.Actions ?? []) turn.Actions.Add(action.Source is null ? action with { Source = saved.Source } : action);
        return turn;
    }
}

/// <summary>One chat: its questions and answers, and the service's id for it.</summary>
internal sealed class Conversation : Bindable {
    /// <summary>Turns that are on screen when a chat opens, and how many more come in when someone scrolls up.</summary>
    public const int Step = 12;
    private bool _named;
    private string _hit = "";
    private (SavedTurn[] Turns, string? ThreadId)? _stored;

    public Conversation() {
        Turns.CollectionChanged += (_, change) => {
            if (change.Action == NotifyCollectionChangedAction.Add && change.NewStartingIndex == Turns.Count - 1) Shown.Add(Turns[^1]);
            else if (change.Action == NotifyCollectionChangedAction.Remove && Shown.Count > 0 && ReferenceEquals(change.OldItems![0], Shown[^1])) Shown.RemoveAt(Shown.Count - 1);
            for (var index = Math.Max(0, Turns.Count - 2); index < Turns.Count; index++) Turns[index].IsLast = index == Turns.Count - 1;
        };
    }

    public string Id { get; private init; } = Guid.NewGuid().ToString("N");
    public string Title { get; private set; } = "New chat";
    public string? ThreadId { get; set; }
    public DateTimeOffset AtUtc { get; private set; } = DateTimeOffset.UtcNow;
    public bool IsPinned { get; private set; }
    /// <summary>The latest messages are only on screen: they could not be written down.</summary>
    public bool IsUnsaved { get; private set; }

    public void Saved(bool done) { if (IsUnsaved == !done) return; IsUnsaved = !done; Notify(); }

    public ObservableCollection<ChatTurn> Turns { get; } = [];
    /// <summary>The newest part of <see cref="Turns"/>. Only these have controls, so a long chat opens as fast as a short one.</summary>
    public ObservableCollection<ChatTurn> Shown { get; } = [];
    public int EarlierCount => Turns.Count - Shown.Count;
    public bool HasEarlier => EarlierCount > 0;

    /// <summary>Goes back to the newest turns.</summary>
    public void ShowLatest() {
        while (Shown.Count > Step) Shown.RemoveAt(0);
        ShowEarlier(Step - Shown.Count);
    }

    /// <summary>Brings in the turns before the first one on screen.</summary>
    public void ShowEarlier(int count = Step) {
        for (; count > 0 && HasEarlier; count--) Shown.Insert(0, Turns[EarlierCount - 1]);
        Notify(nameof(EarlierCount));
        Notify(nameof(HasEarlier));
    }

    /// <summary>Questions that go out one after another once the current answer is complete.</summary>
    public ObservableCollection<WaitingQuestion> Waiting { get; } = [];
    public bool HasWaiting => Waiting.Count > 0;
    /// <summary>An answer was stopped or failed, or the app was closed, so the person decides whether the rest still goes out.</summary>
    public bool IsHeld { get; set; }
    public bool CanSendWaiting => IsHeld && !IsWorking;
    public string WaitingLine => Waits ? "Goes out after you decide" : IsHeld ? "Not sent yet" : "Next";

    public bool IsWorking => Turns.LastOrDefault()?.IsWorking == true;
    /// <summary>The last answer ends with something for the person to decide.</summary>
    public bool Waits => Turns.LastOrDefault() is { IsWorking: false, HasActions: true };

    /// <summary>The words around what was searched for, when it isn't in the title.</summary>
    public string Hit => _hit;
    public bool HasHit => _hit.Length > 0;

    /// <summary>Whether every word is somewhere in this chat.</summary>
    public bool Matches(string[] words) {
        var hit = "";
        var found = words.All(word => {
            if (Title.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var turn in Turns) foreach (var text in new[] { turn.Question, turn.Answer }) {
                if (text.IndexOf(word, StringComparison.OrdinalIgnoreCase) is not (>= 0 and var at)) continue;
                if (hit.Length == 0) hit = ChatWords.Around(text, at, word.Length);
                return true;
            }
            return false;
        });
        if (!found) hit = "";
        if (_hit != hit) { _hit = hit; Notify(nameof(Hit)); Notify(nameof(HasHit)); }
        return found;
    }

    public void Rename(string title) { (Title, _named) = (ChatWords.Title(title), true); Notify(); }
    public void Pin(bool pinned) { IsPinned = pinned; Notify(); }

    public ChatTurn Ask(string question, string? source = null, bool approval = false) {
        if (Turns.Count == 0 && !_named) Title = ChatWords.Title(question);
        foreach (var earlier in Turns) if (earlier.HasActions) earlier.ClearActions();
        var turn = new ChatTurn(question, source, approval);
        Turns.Add(turn);
        Changed();
        return turn;
    }

    /// <summary>A chat that starts while another one is being answered has a name before it has a turn.</summary>
    public void Wait(WaitingQuestion question) {
        if (Turns.Count == 0 && Waiting.Count == 0 && !_named) Title = ChatWords.Title(question.Text);
        Waiting.Add(question);
        Changed();
    }

    /// <summary>Takes a question and everything after it out of the chat.</summary>
    public ChatTurn[] CutFrom(ChatTurn turn) {
        var cut = Turns.Skip(Turns.IndexOf(turn)).ToArray();
        for (var count = cut.Length; count > 0; count--) Turns.RemoveAt(Turns.Count - 1);
        ShowEarlier(Step - Shown.Count);
        return cut;
    }

    public void Changed() { AtUtc = DateTimeOffset.UtcNow; Notify(); }

    /// <summary>Something about the open answer changed that the list shows too.</summary>
    public void Refresh() => Notify();

    public SavedChat Save() => new(Id, Title, ThreadId, AtUtc, Turns.Select(turn => turn.Save()).ToArray(), IsPinned, _named, HasWaiting ? Waiting.Select(item => item.Text).ToArray() : null);

    /// <summary>While a question is asked again, the turns as they were go to the file. Only a new answer replaces them there.</summary>
    public void KeepStored(bool keep = true) => _stored = keep ? (Turns.Select(turn => turn.Save()).ToArray(), ThreadId) : null;

    /// <summary>What the file gets: this chat, with the turns that are kept when there are any.</summary>
    public SavedChat ToStore() => _stored is { } kept ? Save() with { Turns = kept.Turns, ThreadId = kept.ThreadId } : Save();

    public static Conversation From(SavedChat saved) {
        var chat = new Conversation { Id = saved.Id, Title = saved.Title, ThreadId = saved.ThreadId, AtUtc = saved.AtUtc, IsPinned = saved.Pinned, _named = saved.Named };
        foreach (var turn in saved.Turns ?? []) chat.Turns.Add(ChatTurn.From(turn));
        foreach (var text in saved.Waiting ?? []) chat.Waiting.Add(new(text, 0));
        chat.IsHeld = chat.HasWaiting;
        chat.ShowLatest();
        return chat;
    }
}

internal static class ChatWords {
    public static string Title(string question) {
        var line = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 60 ? line[..59].TrimEnd() + "…" : line;
    }

    /// <summary>One line with a little text on both sides of a match.</summary>
    public static string Around(string text, int at, int length) {
        var to = Math.Min(text.Length, at + length + 60);
        // The row is narrow, so only the word before the match fits in front of it.
        var from = at < 2 ? 0 : text.LastIndexOfAny([' ', '\n'], at - 2) + 1;
        if (at - from > 12) from = at;
        // Half of a surrogate pair draws as a box.
        if (from > 0 && char.IsLowSurrogate(text[from])) from++;
        if (to < text.Length && char.IsLowSurrogate(text[to])) to--;
        return (from > 0 ? "…" : "") + string.Join(' ', text[from..to].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) + (to < text.Length ? "…" : "");
    }

    /// <summary>The service's word for how long a model thinks, as a person would write it.</summary>
    public static string Effort(string value) => value switch { "xhigh" => "Extra high", { Length: > 0 } => char.ToUpperInvariant(value[0]) + value[1..], _ => "" };

    public static string Seconds(double seconds) => seconds < 60 ? seconds.ToString(seconds < 10 ? "0.0" : "0") + " s" : (int)(seconds / 60) + " min " + (int)(seconds % 60) + " s";

    /// <summary>One line about the work: what runs now, or what was used and how long it all took.</summary>
    public static string StepLine(IReadOnlyList<ChatStep> steps, bool working, bool answering, double seconds) {
        if (working) return steps.LastOrDefault(step => step.IsWorking) is { } now ? now.Name : answering ? "" : steps.Count > 0 ? "Reading the results" : "Thinking";
        if (steps.Count == 0) return "";
        var failed = steps.Count(step => step.IsFailed);
        return "Used " + (steps.Count == 1 ? steps[0].Name : steps.Count + " tools") + (failed > 0 && steps.Count > 1 ? ", " + failed + " failed" : failed > 0 ? ", it failed" : "") + " · " + Seconds(seconds);
    }
}
