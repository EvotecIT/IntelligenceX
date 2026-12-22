using IntelligenceX.Desktop.Model;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Made-up days for screenshots and for judging the design without private data. Started with --sample.</summary>
internal sealed class SampleSource(string day, DateTimeOffset now) : IDeskSource {
    public static readonly string[] Days = ["typical", "quiet", "busy", "one-pc"];
    private readonly TaskCompletionSource<Action<DeskPart>> _report = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DeskPart _part = Build(day, now);

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        _report.TrySetResult(report);
        report(_part);
        await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
    }

    public async Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) {
        _part = _part with { Needs = _part.Needs.Where(item => item.Key != need.Key).ToArray() };
        (await _report.Task.WaitAsync(token).ConfigureAwait(false))(_part);
        return true;
    }

    internal static DeskPart Build(string day, DateTimeOffset now) {
        DateTimeOffset Ago(double minutes) => now.AddMinutes(-minutes);
        const string link = "https://example.com/";
        NeedItem[] needs = [
            new("1", NeedKind.Question, "How many times should the importer retry?", "Claude · invoice-importer · laptop") {
                Why = "The supplier API drops about one call in fifty. More retries hide it; fewer fail the nightly run.",
                Answers = ["3, then fail", "5 with back-off"], SinceUtc = Ago(1), Url = link, Action = "Open" },
            new("2", NeedKind.Problem, "Codex is signed out on builder", "2 jobs are waiting there") { SinceUtc = Ago(2), Url = link, Action = "Sign in" },
            new("3", NeedKind.Decision, "Force replication on DC04", "IX Chat wants to change contoso.com") { SinceUtc = Ago(3), Url = link, Action = "Review" },
            new("4", NeedKind.Ready, "Portal search is ready to merge", "contoso/portal #214 · checks passed") { SinceUtc = Ago(12), Url = link, Action = "Open" },
            new("5", NeedKind.Question, "Keep the old CSV export?", "Codex · billing-reports · workstation") { SinceUtc = Ago(41), Url = link, Action = "Open" }
        ];
        NeedItem[] old = [new("6", NeedKind.Decision, "Rename the export package", "billing-reports") { SinceUtc = now.AddDays(-9), Url = link, Action = "Open" },
            new("7", NeedKind.Decision, "Drop the 32-bit build", "mail-gateway") { SinceUtc = now.AddDays(-15), Url = link, Action = "Open" }];
        WorkItem Working(string title, string project, string agent, string machine, double minutes) =>
            new(title, agent, true) { Title = title, Project = project, Machine = machine, SinceUtc = Ago(minutes) };
        WorkItem[] work = [
            Working("Move the parser to spans", "invoice-importer", "Codex", "workstation", 14),
            Working("Portal accessibility pass", "portal", "Claude", "laptop", 9),
            Working("Update test dependencies", "billing-reports", "Claude", "builder", 7),
            Working("Document the export format", "billing-reports", "Claude", "workstation", 3),
            Working("Certificate expiry report", "contoso.com", "IX Chat", "workstation", 1),
            Working("Refactor the queue reader and split retry policy from transport", "mail-gateway", "Codex", "workstation", 72),
            Working("Investigate slow startup", "portal", "Claude", "laptop", 22)
        ];
        LimitItem Limit(string name, double? used, double windowHours, double resetHours) =>
            new(name, name, used) { Window = TimeSpan.FromHours(windowHours), ResetsAtUtc = now.AddHours(resetHours) };
        LimitItem[] limits = [Limit("Codex · work", 91, 168, 50), Limit("Codex", 72, 5, 2), Limit("Copilot", 55, 720, 240), Limit("Claude", 38, 5, 3),
            Limit("Claude · work", null, 5, 0), Limit("Codex · lab", 24, 168, 120)];
        MachineItem[] machines = [new("workstation", MachineHealth.Good) { IsThisPc = true }, new("builder", MachineHealth.Bad) { Problem = "Codex signed out" },
            new("laptop", MachineHealth.Good), new("build-agent-03", MachineHealth.Warn) { Problem = "silent for 2 h" }];
        return day switch {
            "quiet" => new() { Work = work[..2], IdleNotListed = 4, Limits = limits[2..4],
                Machines = [machines[0], new("builder", MachineHealth.Good), machines[2]] },
            "busy" => new() { Needs = [.. needs, .. old], NeedsNotListed = 50, Work = work, IdleNotListed = 29, Limits = limits, Machines = machines },
            "one-pc" => new() { Needs = [needs[2]], Work = [work[0], work[4]], IdleNotListed = 1, Limits = [limits[1], limits[3]], Machines = machines[..1] },
            _ => new() { Needs = needs[..4], Work = work[..5], IdleNotListed = 6, Limits = limits[..4], Machines = machines[..3] }
        };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
