using IntelligenceX.Desktop.Model;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Desktop.Sources;

/// <summary>What a Ledger adds: the other machines, decisions waiting on the person, and account usage. Read only.</summary>
internal sealed class LedgerSource(LedgerReadClient client, string? thisMachine) : PolledSource(TimeSpan.FromSeconds(60)) {
    private LedgerWorkView? _work;
    private OwnerDashboard? _dashboard;
    private BudgetStatus? _budget;

    protected override Task<DeskPart> ReadAsync(CancellationToken token) {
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
            _dashboard ?? new(now, null, [], false, [], [], [], []), _budget ?? new([], 0), thisMachine, now);
        return part with {
            Problem = missing.Count == 0 ? null : "Ledger couldn't refresh " + string.Join(", ", missing) + ". Previous values may be shown.",
            Limits = budget.IsCompletedSuccessfully ? part.Limits : part.Limits.Select(Readings.Missing).ToArray()
        };
    }

    internal static DeskPart Project(LedgerWorkView work, OwnerDashboard dashboard, BudgetStatus budget, string? thisMachine, DateTimeOffset? observed = null) {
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
            Needs = [.. signIns.Select(SignIn), .. sessions.Select(Session).OfType<NeedItem>(), .. decisions.Select(Card)],
            NeedsNotListed = Math.Max(0, waiting - decisions.Length),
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

    private static NeedItem SignIn(LedgerItemView item) =>
        new("signin:" + item.Provider + ":" + item.MachineId, NeedKind.Problem, Providers.Name(item.Provider) + " is signed out on " + item.MachineId,
            item.SignIn is { Command: { Length: > 0 } command } ? "Run " + command + " there" : "Sign in there to continue") { SinceUtc = item.SinceUtc };

    /// <summary>A session asks for the person, or is stuck for a stated reason. A verdict without a reason is not shown.</summary>
    private static NeedItem? Session(LedgerWorkRow row) {
        var item = row.Item;
        if (item.Verdict is not ("needs-you" or "stuck") || item.ReasonCode is "" or "unknown") return null;
        var agent = Providers.Name(item.Provider);
        return new("need:" + SessionKey(item), item.Verdict == "stuck" ? NeedKind.Problem : NeedKind.Question, row.Label, agent + " · " + item.MachineId) {
            Why = item.ReasonCode == "question" ? agent + " asked you something and is waiting." : "It stopped: " + item.ReasonCode.Replace('-', ' ') + ".",
            SinceUtc = item.SinceUtc
        };
    }

    private static NeedItem Card(OwnerCard card) => new("card:" + card.Id, card.Kind == "question" ? NeedKind.Question : NeedKind.Decision, card.Title,
        Providers.Leaf(card.Repo) ?? card.Repo) {
        // A board item's reason is only its column name, which says nothing on its own.
        Why = card.Id.StartsWith("board:", StringComparison.Ordinal) ? null : card.Reason,
        SinceUtc = card.UpdatedAtUtc, Url = card.Url, Action = card.Url is null ? null : "Open"
    };

    private static LimitItem Limit(AccountLimit account, string? thisMachine, DateTimeOffset now) {
        var name = Providers.Name(account.Provider) + (account.Machine is null || account.Machine == thisMachine ? "" : " · " + account.Machine);
        var key = "ledger:" + account.Provider + ":" + account.Machine;
        return Readings.Current(new(key, name, account.UsedPercent) {
            Window = account.WindowMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null, ResetsAtUtc = account.ResetsAtUtc, ObservedAtUtc = account.ObservedAtUtc,
            Others = [new(key, name, account.ShortUsedPercent) { ResetsAtUtc = account.ShortResetsAtUtc, ObservedAtUtc = account.ObservedAtUtc }]
        }, now);
    }

    protected override string Explain(Exception error) => "The Ledger can't be reached. Other machines show what was last known.";

    public override ValueTask DisposeAsync() {
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
