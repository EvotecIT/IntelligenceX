using IntelligenceX.Desktop.Model;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Desktop.Sources;

/// <summary>What a Ledger adds: the other machines, decisions waiting on the person, account usage and sign-ins. Answers go
/// through <paramref name="owner"/>, the person's own connection; without one the questions are shown but can't be answered here.</summary>
internal sealed class LedgerSource(LedgerReadClient client, string? thisMachine, LedgerReadClient? owner = null, ILocalActions? actions = null) : PolledSource(TimeSpan.FromSeconds(60)) {
    private LedgerWorkView? _work;
    private OwnerDashboard? _dashboard;
    private BudgetStatus? _budget;

    private LedgerDesk? _desk;

    protected override async Task<DeskPart> ReadAsync(CancellationToken token) {
        var parts = ReadWorkAsync(token);
        var desk = DescribeAsync(client.HealthAsync(token), client.AuthStateAsync(changes: 100, token: token), client.GitHubBudgetAsync(token), DateTimeOffset.UtcNow, token);
        await Task.WhenAll(parts, desk).ConfigureAwait(false);
        return await parts with { Ledger = await desk };
    }

    /// <summary>The Ledger's own card. When it answers in part, the rest stays as it was last known and says so.</summary>
    internal async Task<LedgerDesk> DescribeAsync(Task<LedgerHealth> health, Task<AuthStateView> auth, Task<GitHubBudgetView> budget, DateTimeOffset now, CancellationToken token) {
        try { await Task.WhenAll(health, auth, budget).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { }
        if (!health.IsCompletedSuccessfully) return _desk = Silent(_desk);
        var desk = LedgerFacts.Describe(await health, auth.IsCompletedSuccessfully ? await auth : null, budget.IsCompletedSuccessfully ? await budget : null, thisMachine, now);
        return _desk = auth.IsCompletedSuccessfully ? desk
            : desk with { SignIns = _desk?.SignIns ?? [], Changes = _desk?.Changes ?? [], Problem = "Sign-ins couldn't be read. They show what was last known." };
    }

    private static LedgerDesk Silent(LedgerDesk? last) => new(MachineHealth.Bad, "Not answering") {
        SignIns = last?.SignIns ?? [], Changes = last?.Changes ?? [], Problem = last is null ? null : "Sign-ins show what was last known."
    };

    protected override DeskPart Fail(DeskPart last) => last with { Ledger = _desk = Silent(_desk) };

    /// <summary>Records an answer for the exact version of the card the person saw, or starts what the request needs on this PC.</summary>
    public override async Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) {
        if (need.Key.StartsWith(CardKey, StringComparison.Ordinal)) {
            if (owner is null || need.Version is not { } version || !need.Answers.Contains(answer, StringComparer.Ordinal)) return false;
            try { return await owner.RespondAsync(new(need.Key[CardKey.Length..], version, "answer", thisMachine ?? "desktop", Answer: answer), token).ConfigureAwait(false) is not null; }
            // The card is answered, it isn't what it was, or nobody knows. The next reading tells.
            finally { ReadNow(); }
        }
        if (actions is null || _work?.Items.Select(row => row.Item).FirstOrDefault(item => item.MachineId == thisMachine && need.Key == item.Kind switch { "sign-in" => SignInKey(item), "session" => "need:" + SessionKey(item), _ => null }) is not { } item) return false;
        return item.Kind == "sign-in" ? actions.SignIn(item.Provider)
            : item.SourceSessionId is { } id && await actions.OpenSessionAsync(item.Provider, id.ToString(), null, token).ConfigureAwait(false);
    }

    private const string CardKey = "card:";

    private Task<DeskPart> ReadWorkAsync(CancellationToken token) {
        var work = client.WorkAsync(token, verdict: null, limit: 200, includeOpen: true);
        var dashboard = client.OwnerDashboardAsync(token: token);
        var budget = client.BudgetStatusAsync(token);
        return ReadPartsAsync(work, dashboard, budget, token);
    }

    internal async Task<DeskPart> ReadPartsAsync(Task<LedgerWorkView> work, Task<OwnerDashboard> dashboard,
        Task<BudgetStatus> budget, CancellationToken token) {
        try { await Task.WhenAll(work, dashboard, budget).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) {
            if (!work.IsCompletedSuccessfully && !dashboard.IsCompletedSuccessfully && !budget.IsCompletedSuccessfully) throw;
        }
        token.ThrowIfCancellationRequested();
        var missing = new List<string>();
        if (work.IsCompletedSuccessfully) _work = await work;
        else missing.Add(_work is null ? "work and machines" : $"work and machines (as of {_work.AsOfUtc:u})");
        if (dashboard.IsCompletedSuccessfully) _dashboard = await dashboard;
        else missing.Add(_dashboard is null ? "decisions" : $"decisions (as of {_dashboard.AsOfUtc:u})");
        if (budget.IsCompletedSuccessfully) _budget = await budget;
        else missing.Add("limits");
        var now = DateTimeOffset.UtcNow;
        var part = Project(_work ?? new(now, 0, [], [], [], [], false),
            _dashboard ?? new(now, null, [], false, [], [], [], []), _budget ?? new([], 0), thisMachine, now, owner is not null);
        return part with {
            Problem = missing.Count == 0 ? null : "Ledger couldn't refresh " + string.Join(", ", missing) + ". Previous values may be shown.",
            Limits = budget.IsCompletedSuccessfully ? part.Limits : part.Limits.Select(Readings.Missing).ToArray()
        };
    }

    internal static DeskPart Project(LedgerWorkView work, OwnerDashboard dashboard, BudgetStatus budget, string? thisMachine, DateTimeOffset? observed = null, bool canAnswer = false) {
        var sessions = work.Items.Where(row => row.Item.Kind == "session" && row.Item.Session?.Archived != true).ToArray();
        var signIns = work.Items.Where(row => row.Item is { Kind: "sign-in", Verdict: "needs-you" }).Select(row => row.Item).ToArray();
        // The dashboard sends a short list and the full count beside it.
        var decisions = dashboard.Attention.Where(c => c.WaitingOnOwner).ToArray();
        var waiting = dashboard.Metrics.GetValueOrDefault("waitingOnOwner");
        return new() {
            Work = sessions.Select(row => new WorkItem(SessionKey(row.Item), Providers.Name(row.Item.Provider), row.Item.Verdict == "working") {
                Title = row.Label, Project = Repository(row.Item), Machine = row.Item.MachineId, SinceUtc = row.Item.SinceUtc
            }).ToArray(),
            // The open sessions come beside the current work, and only they are part of the count.
            IdleNotListed = Math.Max(0, (work.OpenCount ?? 0) - sessions.Count(row => row.Open)),
            Needs = [.. signIns.Select(item => SignIn(item, thisMachine)), .. sessions.Select(row => Session(row, thisMachine)).OfType<NeedItem>(), .. decisions.Select(card => Card(card, canAnswer))],
            NeedsNotListed = Math.Max(0, waiting - decisions.Length),
            Resets = budget.Accounts.Where(account => account.FreeResets > 0).Select(account => new ResetItem(LimitKey(account), Account(account, thisMachine), account.FreeResets!.Value)).ToArray(),
            Limits = budget.Accounts.Select(account => Limit(account, thisMachine, observed ?? work.AsOfUtc)).ToArray(),
            Machines = work.Machines.Select(machine => new MachineItem(machine.Id,
                machine.State != "healthy" ? MachineHealth.Warn : signIns.Any(item => item.MachineId == machine.Id) ? MachineHealth.Bad : MachineHealth.Good) {
                IsThisPc = machine.Id == thisMachine,
                Problem = machine.State switch {
                    "healthy" => signIns.FirstOrDefault(item => item.MachineId == machine.Id) is { } item ? Providers.Name(item.Provider) + " signed out" : null,
                    "not-enrolled" => "not set up",
                    _ => "silent" + (machine.LastHeartbeatAtUtc is { } seen ? " since " + Wording.When(seen, work.AsOfUtc) : "")
                }
            }).ToArray()
        };
    }

    private static string SessionKey(LedgerItemView item) =>
        item.SourceSessionId is { } id ? Providers.SessionKey(item.Provider, id.ToString()) : "ledger:" + item.Id;

    private static string? Repository(LedgerItemView item) => Providers.Leaf(item.Session?.Repository?.Repo);

    private static string SignInKey(LedgerItemView item) => "signin:" + item.Provider + ":" + item.MachineId;

    private static NeedItem SignIn(LedgerItemView item, string? thisMachine) =>
        new(SignInKey(item), NeedKind.Problem, Providers.Name(item.Provider) + " is signed out on " + item.MachineId,
            item.SignIn is { Command: { Length: > 0 } command } ? "Run " + command + " there" : "Sign in there to continue") {
            SinceUtc = item.SinceUtc, Action = item.MachineId == thisMachine && LocalActions.SignInCommand(item.Provider) is not null ? "Sign in" : null };

    /// <summary>A session asks for the person, or is stuck for a stated reason. A verdict without a reason is not shown.</summary>
    private static NeedItem? Session(LedgerWorkRow row, string? thisMachine) {
        var item = row.Item;
        if (item.Verdict is not ("needs-you" or "stuck") || item.ReasonCode is "" or "unknown") return null;
        var agent = Providers.Name(item.Provider);
        var here = item.MachineId == thisMachine;
        return new("need:" + SessionKey(item), item.Verdict == "stuck" ? NeedKind.Problem : NeedKind.Question, row.Label, agent + " · " + item.MachineId) {
            Why = item.ReasonCode == "question" ? agent + " asked you something and is waiting" + (here ? "." : " on " + item.MachineId + ".") : "It stopped: " + item.ReasonCode.Replace('-', ' ') + ".",
            SinceUtc = item.SinceUtc, Action = here && LocalActions.CanOpen(item.Provider, item.SourceSessionId?.ToString()) ? "Open" : null
        };
    }

    private static NeedItem Card(OwnerCard card, bool canAnswer) => new(CardKey + card.Id, card.Kind == "question" ? NeedKind.Question : NeedKind.Decision, card.Title,
        Providers.Leaf(card.Repo) ?? card.Repo) {
        // A board item's reason is only its column name, which says nothing on its own.
        Why = card.Id.StartsWith("board:", StringComparison.Ordinal) ? null : card.Reason,
        SinceUtc = card.UpdatedAtUtc, Url = Link(card), Action = Link(card) is null ? null : "Open", Answers = canAnswer ? card.Answers : [], Version = card.Revision
    };

    /// <summary>The card's own page, or the first pull request it names.</summary>
    private static string? Link(OwnerCard card) => card.Url ?? card.PullRequests.Select(PullRequest).FirstOrDefault(url => url is not null);

    /// <summary>A topic names its pull requests by address, other cards as "owner/name#7".</summary>
    private static string? PullRequest(string name) => name.StartsWith("https://github.com/", StringComparison.Ordinal) ? name
        : name.Split('#') is [var repository, var number] && repository.Count(letter => letter == '/') == 1 && int.TryParse(number, out _) ? "https://github.com/" + repository + "/pull/" + number : null;

    private static string Account(AccountLimit account, string? thisMachine) =>
        Providers.Name(account.Provider) + (account.Machine is null || account.Machine == thisMachine ? "" : " · " + account.Machine);

    private static string LimitKey(AccountLimit account) => "ledger:" + account.Provider + ":" + account.Machine;

    private static LimitItem Limit(AccountLimit account, string? thisMachine, DateTimeOffset now) {
        var name = Account(account, thisMachine);
        var key = LimitKey(account);
        return Readings.Current(new(key, name, account.UsedPercent) {
            Window = account.WindowMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null, ResetsAtUtc = account.ResetsAtUtc, ObservedAtUtc = account.ObservedAtUtc, Remembered = account.Provider,
            Others = [new(key, name, account.ShortUsedPercent) { ResetsAtUtc = account.ShortResetsAtUtc, ObservedAtUtc = account.ObservedAtUtc, Remembered = account.Provider }]
        }, now);
    }

    protected override string Explain(Exception error) => "The Ledger can't be reached. Other machines show what was last known.";

    public override ValueTask DisposeAsync() {
        client.Dispose();
        owner?.Dispose();
        return ValueTask.CompletedTask;
    }
}
