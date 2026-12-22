using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Desktop.Sources;

/// <summary>The agent sessions on this PC, from the providers' own logs. It reads titles, folders and state, never messages.</summary>
internal sealed class LocalAgentsSource(string machine, IRawArtifactStore? cache = null) : IDeskSource {
    private readonly AgentWorkWatcher _watcher = new(options: new AgentWorkOptions { LocalSourcesOnly = true, Cache = cache });

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        void OnChanged(object? sender, AgentWorkSnapshotChangedEventArgs change) => report(Project(change.Snapshot, machine));
        _watcher.SnapshotChanged += OnChanged;
        try {
            await _watcher.StartAsync(token).ConfigureAwait(false);
            report(Project(_watcher.CurrentSnapshot, machine));
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        } finally { _watcher.SnapshotChanged -= OnChanged; }
    }

    internal static DeskPart Project(AgentWorkSnapshot snapshot, string machine) {
        // A helper belongs to the session that started it, so only top-level sessions count.
        var sessions = snapshot.Sessions.Where(session => !session.IsArchived && session.State != AgentWorkState.Finished &&
            session.ParentSessionId is null).ToArray();
        return new() {
            Work = sessions.Select(session => new WorkItem(Providers.SessionKey(session.Provider, session.Id), Providers.Name(session.Provider),
                session.State == AgentWorkState.Running) {
                Title = session.Title, Project = ProjectName(session), Machine = machine,
                SinceUtc = session.State == AgentWorkState.Running ? session.TurnStartedAtUtc : session.LastActivityAtUtc
            }).ToArray(),
            Needs = sessions.Select(session => Need(session, machine)).OfType<NeedItem>().ToArray(),
            Machines = [new(machine, MachineHealth.Good) { IsThisPc = true }]
        };
    }

    /// <summary>Only what the log states outright: a blocking question or approval, or a turn that failed because the
    /// provider is signed out. A quiet or interrupted session is not a request.</summary>
    private static NeedItem? Need(AgentSessionState session, string machine) {
        var agent = Providers.Name(session.Provider);
        var title = session.Title ?? ProjectName(session) ?? "a session";
        var meta = string.Join(" · ", new[] { agent, session.Title is null ? null : ProjectName(session), machine }.OfType<string>());
        var key = "need:" + Providers.SessionKey(session.Provider, session.Id);
        if (session.State == AgentWorkState.WaitingOnPerson) {
            var input = session.PendingInputs.FirstOrDefault(item => item.IsBlocking);
            return new(key, NeedKind.Question, title, meta) {
                Why = agent + (input?.Kind == AgentInputKind.Approval ? " needs your approval to go on." : " asked you something and is waiting."),
                SinceUtc = input?.RequestedAtUtc ?? session.LastActivityAtUtc
            };
        }
        return session is { LastTurnOutcome: AgentTurnOutcome.Failed, FailureCause: AgentFailureCause.Authentication }
            ? new("signin:" + session.Provider + ":" + machine, NeedKind.Problem, agent + " is signed out on " + machine, "Sign in with its own app or command, then try again") {
                SinceUtc = session.TurnEndedAtUtc ?? session.LastActivityAtUtc
            } : null;
    }

    private static string? ProjectName(AgentSessionState session) => Providers.Leaf(session.Repository) ?? Providers.Leaf(session.WorkingDirectory);

    public ValueTask DisposeAsync() => _watcher.DisposeAsync();
}
