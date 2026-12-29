using System.Globalization;
using System.Text.Json;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Telemetry.GitHub;
using Microsoft.Extensions.Hosting;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Where the writer files problems reported with the Ledger. Without it, reports are only counted.</summary>
public sealed record LedgerProblemSettings {
    public string Repository { get; init; } = "";
    public string Label { get; init; } = "ledger";

    internal void Validate() {
        if (Repository.Split('/') is not [var owner, var name] || !Catalog.WorkCatalogSettings.ValidName(owner) ||
            !Catalog.WorkCatalogSettings.ValidName(name) || string.IsNullOrWhiteSpace(Label) || Label.Length > 50)
            throw new InvalidDataException("Invalid Ledger problem report settings.");
    }
}

/// <summary>Files reported Ledger problems as GitHub issues with the service's own GitHub sign-in, and adds a comment as a
/// problem keeps coming back. A closed issue is not reopened: the problem gets a new issue that links the old one.</summary>
internal sealed class LedgerProblemFiler(CoordinationStore store, LedgerProblemSettings settings, string? commit) : BackgroundService {
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stop) {
        while (!stop.IsCancellationRequested) {
            try { await FileAsync(stop).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException || !stop.IsCancellationRequested) {
                Console.Error.WriteLine("ledger-problem-filing-failed " + error.GetType().Name);
            }
            await Task.Delay(Interval, stop).ConfigureAwait(false);
        }
    }

    private async Task FileAsync(CancellationToken stop) {
        var due = await store.ExecuteAsync((engine, state) => engine.ProblemsToFile()
            .Select(p => (Problem: p, History: state.ProblemHistory.GetValueOrDefault(p.Id))).ToArray(), DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
        if (due.Length == 0) return;
        using var github = await GitHubAsync(stop).ConfigureAwait(false);
        if (github is null) return;
        foreach (var (problem, history) in due) {
            try {
                // An issue in another repository, from before the setting changed, counts as no issue here.
                var current = problem.IssueIn(settings.Repository);
                var closure = current is { } known ? await github.IssueClosureAsync(settings.Repository, known, stop).ConfigureAwait(false) : null;
                var filed = problem.FiledCount;
                int issue;
                var status = closure is { } closed ? ProblemHistory.Classify(problem, history, closed.At, closed.Commit) : null;
                if (status is "historical" or "previous-build") {
                    // Keep delayed reports and repeats from the previously affected build on their existing issue.
                    issue = current!.Value;
                } else if (current != null && closure == null) {
                    issue = current!.Value;
                    if (CoordinationEngine.CommentDue(problem)) {
                        await github.CommentOnIssueAsync(settings.Repository, issue, Comment(problem), stop).ConfigureAwait(false);
                        filed = problem.Count;
                    }
                } else if (await github.FindIssueAsync(settings.Repository, settings.Label, Marker(problem), current, stop).ConfigureAwait(false)
                    is { } created) {
                    // An earlier pass created it, but its answer or record was lost.
                    issue = created;
                } else {
                    issue = await github.CreateIssueAsync(settings.Repository, Title(problem), Body(problem, current,
                        status == "possible-regression"), [settings.Label], stop)
                        .ConfigureAwait(false);
                    filed = problem.Count;
                }
                // GitHub has the issue or comment now, so record it even when shutdown canceled the pass.
                using var record = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await store.ExecuteAsync((engine, _) => engine.ProblemFiled(problem.Id, settings.Repository, issue, filed, problem.Count,
                    closure == null ? null : current, closure?.At, closure?.Commit), DateTimeOffset.UtcNow,
                    record.Token).ConfigureAwait(false);
            } catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or IOException or
                KeyNotFoundException || error is OperationCanceledException && !stop.IsCancellationRequested) {
                Console.Error.WriteLine("ledger-problem-filing-failed " + error.GetType().Name);
                using var record = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await store.ExecuteAsync((engine, _) => engine.ProblemFilingFailed(problem.Id), DateTimeOffset.UtcNow, record.Token)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task<GitHubDashboardService?> GitHubAsync(CancellationToken token) {
        var network = new HttpClientHandler { AllowAutoRedirect = false };
        try {
            var access = await GitHubCredentialResolver.ResolveRepositoryAccessAsync(token).ConfigureAwait(false);
            if (access.HasToken) return new(access.Token!, access.WrapHandler(network));
        } catch {
            network.Dispose();
            throw;
        }
        network.Dispose();
        return null;
    }

    internal static string Title(LedgerProblem problem) {
        var title = "Ledger " + problem.Tool + ": " + problem.Summary.Split('\n')[0].Trim();
        return title.Length > 120 ? title[..119] + "…" : title;
    }

    /// <summary>The public issue text. The detail stays in the Ledger: it is free text, and no cleaning catches every way a
    /// credential or private path can be written.</summary>
    internal string Body(LedgerProblem problem, int? closed, bool possibleRegression = false) => string.Join("\n", new[] {
        problem.Summary,
        "",
        "- Tool: `" + problem.Tool + "`",
        "- Kind: " + KindText(problem.Kind),
        "- " + Seen(problem),
        commit is null ? null : "- Writer version: `" + commit[..Math.Min(12, commit.Length)] + "`",
        closed is null ? null : "\nThis came back after #" + closed.Value.ToString(CultureInfo.InvariantCulture) + " was closed.",
        "",
        possibleRegression ? "A report names the closing revision. Check for a possible regression." : null,
        problem.Automatic
            ? "The Ledger tools filed this after the same call failed more than once. Further reports of it are added here."
            : "Reported through the Ledger's problem reports. Further reports of the same problem are added here.",
        Marker(problem)
    }.Where(line => line is not null));

    private static string KindText(string kind) => kind switch { "failure" => "failure", "wrong-answer" => "wrong answer", _ => "missing capability" };

    /// <summary>The line that ties an issue to its problem, so a creation whose answer was lost is found instead of repeated.</summary>
    internal static string Marker(LedgerProblem problem) => "<!-- ledger-problem: " + problem.Id + " -->";

    internal string Comment(LedgerProblem problem) => Seen(problem) +
        (commit is null ? "." : ", recorded by writer `" + commit[..Math.Min(12, commit.Length)] + "`.");

    private static string Seen(LedgerProblem problem) => "Seen " + problem.Count.ToString(CultureInfo.InvariantCulture) +
        (problem.Count == 1 ? " time" : " times") + " on " + problem.Machines.Length.ToString(CultureInfo.InvariantCulture) +
        (problem.Machines.Length == 1 ? " machine" : " machines") + ", first on " + Day(problem.FirstSeenUtc) +
        " and last on " + Day(problem.LastSeenUtc);

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
