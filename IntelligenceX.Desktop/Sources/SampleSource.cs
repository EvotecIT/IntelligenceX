using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.GitHub;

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
            new(title, agent, true) { Title = title, Project = project, Machine = machine, SinceUtc = Ago(minutes),
                Open = machine == "workstation" ? () => Task.FromResult(true) : null, OpenHint = machine == "workstation" ? "Open this session" : null };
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
        // The windows an account has beside its tightest one.
        limits[1] = limits[1] with { Others = [Limit("Codex", 44, 168, 96)] };
        limits[3] = limits[3] with { Others = [Limit("Claude", 21, 168, 130) with { WindowName = "Weekly" }, Limit("Claude", 9, 168, 130) with { WindowName = "Opus weekly" }] };
        ResetItem[] resets = [new("Codex · work", "Codex · work", 2) { Expires = [now.AddDays(9), now.AddDays(20)], Note = "The limit is nearly used up, so one may help now." }];
        DeskPart part = day switch {
            "quiet" => new() { Work = work[..2], IdleNotListed = 4, Limits = limits[2..4],
                Machines = [machines[0], new("builder", MachineHealth.Good), machines[2]] },
            "busy" => new() { Needs = [.. needs, .. old], NeedsNotListed = 50, Work = work, IdleNotListed = 29, Limits = limits, Machines = machines },
            "one-pc" => new() { Needs = [needs[2]], Work = [work[0], work[4]], IdleNotListed = 1, Limits = [limits[1], limits[3]], Machines = machines[..1] },
            _ => new() { Needs = needs[..4], Work = work[..5], IdleNotListed = 6, Limits = limits[..4], Machines = machines[..3] }
        };
        return part with {
            Usage = Usage(now, day == "one-pc"), Resets = day is "typical" or "busy" ? resets : [],
            GitHub = day == "quiet" ? new(GitHubState.Ready) { ReadAtUtc = now } : day == "one-pc" ? new(GitHubState.Off) : GitHub(now),
            Ledger = day switch {
                "one-pc" => null,
                "busy" => Ledger(now) with { Health = MachineHealth.Bad, State = "Not answering", Detail = null, Problem = "Sign-ins show what was last known." },
                _ => Ledger(now)
            }
        };
    }

    /// <summary>Three months of made-up usage: busy weekdays, quiet weekends, and the same numbers on every run.</summary>
    private static UsageHistory Usage(DateTimeOffset now, bool small) {
        var random = new Random(7);
        var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime);
        (string Provider, string Model, double Millions, decimal Price)[] models = [("Claude", "claude-opus-5-6", 34, 1.1m), ("Codex", "gpt-6-codex", 26, 0.7m),
            ("Claude", "claude-sonnet-5-6", 15, 0.5m), ("Copilot", "gpt-6-mini", 5, 0.2m), ("LM Studio", "qwen3-coder-30b", 3, 0)];
        var slices = Enumerable.Range(0, UsageSource.Days).Select(back => today.AddDays(back + 1 - UsageSource.Days)).SelectMany(day => models.Take(small ? 2 : 5).Select(model => {
            var tokens = (long)(model.Millions * (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 0.15 : 1) * (0.5 + random.NextDouble()) * 1e6);
            var cost = Math.Round(tokens / 1e6m * model.Price, 2);
            return new UsageSlice(day, model.Provider, model.Model, tokens, cost, cost, model.Price == 0 ? tokens : 0);
        })).ToArray();
        return new(slices) { ReadAtUtc = now.AddMinutes(-4) };
    }

    private static GitHubDesk GitHub(DateTimeOffset now) {
        GitHubInboxPullRequest Pull(string repository, int number, string title, double hours) => new() {
            Repository = "contoso/" + repository, Number = number, Title = title, Url = "https://example.com/" + number, Author = "alex-morgan", UpdatedAtUtc = now.AddHours(-hours),
            Checks = AgentCheckState.Success, ChecksPassed = 12
        };
        var random = new Random(11);
        var today = now.ToLocalTime().Date;
        return new(GitHubState.Ready) {
            ReadAtUtc = now.AddMinutes(-1),
            Inbox = new() {
                Login = "alex-morgan",
                Open = [
                    Pull("mail-gateway", 88, "Retry messages the relay turned down", 0.6) with { Author = "sam-rivera", ReviewRequested = true, Review = GitHubReviewState.Required },
                    Pull("portal", 214, "Search the portal by customer number", 1.4) with { Review = GitHubReviewState.Approved },
                    Pull("invoice-importer", 57, "Read supplier files with spans", 3) with { Checks = AgentCheckState.Failure, ChecksPassed = 10, ChecksFailed = 2 },
                    Pull("billing-reports", 131, "Keep the seconds in exported times", 26) with { Review = GitHubReviewState.ChangesRequested },
                    Pull("billing-reports", 133, "Update the test dependencies", 5) with { Checks = AgentCheckState.Pending, ChecksPassed = 7, ChecksRunning = 5 },
                    Pull("portal", 209, "Dark theme for the sign-in page", 74) with { IsDraft = true, Checks = AgentCheckState.Unknown, ChecksPassed = 0 }
                ],
                Contributions = Enumerable.Range(0, 364).Select(back => today.AddDays(back - 363)).ToDictionary(day => day, day => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? random.Next(0, 3) : random.Next(0, 14))
            },
            Events = [
                new("Retry messages the relay turned down", "contoso/mail-gateway", "Review asked", now.AddHours(-0.6), "https://example.com/88"),
                new("Certificate expiry report", "contoso/portal #211", "Merged", now.AddHours(-4), "https://example.com/211"),
                new("Import stops at an empty line", "contoso/invoice-importer", "You were mentioned", now.AddHours(-9), "https://example.com/55"),
                new("Nightly build", "contoso/billing-reports", "Workflow finished", now.AddHours(-13), "https://example.com/runs"),
                new("Split the queue reader", "contoso/mail-gateway #84", "Merged", now.AddDays(-2), "https://example.com/84")
            ]
        };
    }

    private static LedgerDesk Ledger(DateTimeOffset now) => new(MachineHealth.Good, "Working") {
        Detail = "up 3 days · build 4be19c0",
        SignIns = [
            new("workstation", "GitHub", "signed in", MachineHealth.Good) { Detail = "alex-morgan" }, new("workstation", "Codex", "signed in", MachineHealth.Good),
            new("workstation", "Claude", "signed in", MachineHealth.Warn) { Detail = "2 versions installed" },
            new("builder", "GitHub", "signed in", MachineHealth.Good), new("builder", "Codex", "signed out", MachineHealth.Bad) { Detail = "2 jobs waiting for 6 min" }
        ],
        Changes = [
            new(now.AddMinutes(-6), "builder", "Codex signed out", MachineHealth.Bad), new(now.AddHours(-3), "workstation", "Claude updated to 2.4.1", MachineHealth.Good),
            new(now.AddHours(-20), "laptop", "GitHub gained read:project", MachineHealth.Warn)
        ]
    };

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
