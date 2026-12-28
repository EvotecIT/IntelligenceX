using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Desktop.Sources;

/// <summary>The agent sessions on this PC, from the providers' own logs. It reads titles, folders and state, never messages.</summary>
internal sealed class LocalAgentsSource(string machine, IRawArtifactStore? cache = null, ILocalActions? actions = null) : IDeskSource {
    private readonly AgentWorkWatcher _watcher = new(options: new AgentWorkOptions { LocalSourcesOnly = true, Cache = cache });

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        void OnChanged(object? sender, AgentWorkSnapshotChangedEventArgs change) => report(Project(change.Snapshot, machine, actions));
        _watcher.SnapshotChanged += OnChanged;
        try {
            await _watcher.StartAsync(token).ConfigureAwait(false);
            report(Project(_watcher.CurrentSnapshot, machine, actions));
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        } finally { _watcher.SnapshotChanged -= OnChanged; }
    }

    /// <summary>Opens the session that waits, or the sign-in it needs. The person answers there; the logs can't take an answer.</summary>
    public Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) {
        if (actions is null) return Task.FromResult(false);
        var session = _watcher.CurrentSnapshot.Sessions.FirstOrDefault(session => need.Key == NeedKey(session) || need.Key == SignInKey(session, machine));
        return session is null ? Task.FromResult(false) : need.Kind == NeedKind.Problem ? Task.FromResult(actions.SignIn(session.Provider))
            : actions.OpenSessionAsync(session.Provider, session.Id, session.WorkingDirectory, token);
    }

    private static string NeedKey(AgentSessionState session) => "need:" + Providers.SessionKey(session.Provider, session.Id);
    private static string SignInKey(AgentSessionState session, string machine) => "signin:" + session.Provider + ":" + machine;

    internal static DeskPart Project(AgentWorkSnapshot snapshot, string machine, ILocalActions? actions = null) {
        // A helper belongs to the session that started it, so only top-level sessions count.
        var sessions = snapshot.Sessions.Where(session => !session.IsArchived && session.State != AgentWorkState.Finished &&
            session.ParentSessionId is null).ToArray();
        return new() {
            Work = sessions.Select(session => WithOpen(session, actions, new WorkItem(Providers.SessionKey(session.Provider, session.Id), Providers.Name(session.Provider),
                session.State == AgentWorkState.Running) {
                Title = session.Title, Project = ProjectName(session), Machine = machine,
                SinceUtc = session.State == AgentWorkState.Running ? session.TurnStartedAtUtc : session.LastActivityAtUtc
            })).ToArray(),
            Needs = sessions.Select(session => Need(session, machine)).OfType<NeedItem>().ToArray(),
            Machines = [new(machine, MachineHealth.Good) { IsThisPc = true }]
        };
    }

    /// <summary>The session where its provider can show one, otherwise the folder it works in.</summary>
    private static WorkItem WithOpen(AgentSessionState session, ILocalActions? actions, WorkItem item) =>
        actions is null || !item.Working ? item
        : LocalActions.CanOpen(session.Provider, session.Id) ? item with { OpenHint = "Open this session", Open = () => actions.OpenSessionAsync(session.Provider, session.Id, session.WorkingDirectory, default) }
        : LocalActions.IsFolder(session.WorkingDirectory) ? item with { OpenHint = "Open its folder", Open = () => Task.FromResult(actions.OpenFolder(session.WorkingDirectory!)) }
        : item;

    /// <summary>Only what the log states outright: a blocking question or approval, or a turn that failed because the
    /// provider is signed out. A quiet or interrupted session is not a request.</summary>
    private static NeedItem? Need(AgentSessionState session, string machine) {
        var agent = Providers.Name(session.Provider);
        var title = session.Title ?? ProjectName(session) ?? "a session";
        var meta = string.Join(" · ", new[] { agent, session.Title is null ? null : ProjectName(session), machine }.OfType<string>());
        if (session.State == AgentWorkState.WaitingOnPerson) {
            var input = session.PendingInputs.FirstOrDefault(item => item.IsBlocking);
            return new(NeedKey(session), NeedKind.Question, title, meta) {
                Why = agent + (input?.Kind == AgentInputKind.Approval ? " needs your approval to go on." : " asked you something and is waiting."),
                SinceUtc = input?.RequestedAtUtc ?? session.LastActivityAtUtc, Action = LocalActions.CanOpen(session.Provider, session.Id) ? "Open" : null
            };
        }
        return session is { LastTurnOutcome: AgentTurnOutcome.Failed, FailureCause: AgentFailureCause.Authentication }
            ? new(SignInKey(session, machine), NeedKind.Problem, agent + " is signed out on " + machine, "Sign in with its own app or command, then try again") {
                SinceUtc = session.TurnEndedAtUtc ?? session.LastActivityAtUtc, Action = LocalActions.SignInCommand(session.Provider) is null ? null : "Sign in"
            } : null;
    }

    private static string? ProjectName(AgentSessionState session) => Providers.Leaf(session.Repository) ?? Providers.Leaf(session.WorkingDirectory);

    public ValueTask DisposeAsync() => _watcher.DisposeAsync();
}
