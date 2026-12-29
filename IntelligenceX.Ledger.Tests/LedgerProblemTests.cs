using System.Net;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Mcp;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

/// <summary>Problems with the Ledger reach one public issue each, without anything private in it.</summary>
public sealed class LedgerProblemTests {
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly CoordinationPrincipal Pc = new("pc-sessions", "client", "unused", ["sample"], "workstation");
    private static readonly CoordinationPrincipal Mac = new("mac-sessions", "client", "unused", ["sample"], "mac");

    private static CoordinationState CreateState() => new() { Policy = new(1, [
        new("workstation", 1, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["codex"]) ]) };

    [Fact]
    public void DelayedReportPreservesBothBoundsAndPostClosureEvidence() {
        var state = CreateState();
        var report = new LedgerProblemReport("wake", "failure", "Late result", Automatic: true);
        var revision = new string('a', 40);
        var id = new CoordinationEngine(state, Now.AddMinutes(1)).ReportProblem(report, Pc, "1.0+" + revision + "/10.0/os").Id;
        new CoordinationEngine(state, Now.AddMinutes(-1)).ReportProblem(report, Mac);
        var problem = state.Problems[id];
        Assert.Equal(Now.AddMinutes(-1), problem.FirstSeenUtc);
        Assert.Equal(Now.AddMinutes(1), problem.LastSeenUtc);
        Assert.Equal("possible-regression", ProblemHistory.Classify(problem, state.ProblemHistory[id], Now, revision));
    }

    [Fact]
    public void RepeatsOfOneProblemCountTowardOneEntryAndItsMilestones() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var first = engine.ReportProblem(new("pr_ready", "failure", "Timed out after 15 s reading checks"), Pc);
        for (var i = 0; i < 4; i++) engine.ReportProblem(new("pr_ready", "failure", "Timed out after 16 s reading checks"), Mac);
        var other = engine.ReportProblem(new("pr_ready", "wrong-answer", "Timed out after 15 s reading checks"), Pc);

        Assert.NotEqual(first.Id, other.Id);
        var problem = state.Problems[first.Id];
        Assert.Equal((5, 2), (problem.Count, problem.Machines.Length));
        Assert.Equal([first.Id, other.Id], engine.ProblemsToFile().Select(item => item.Id));

        Assert.True(engine.ProblemFiled(first.Id, "EvotecIT/IntelligenceX", 42, 1, 1));
        Assert.True(CoordinationEngine.CommentDue(state.Problems[first.Id]));
        engine.ProblemFiled(first.Id, "EvotecIT/IntelligenceX", 42, 5, 5);
        Assert.DoesNotContain(engine.ProblemsToFile(), item => item.Id == first.Id);
        Assert.False(CoordinationEngine.CommentDue(state.Problems[first.Id]));

        // A new report is looked at even between milestones, so an issue closed meanwhile is replaced at once.
        engine.ReportProblem(new("pr_ready", "failure", "Timed out after 17 s reading checks"), Pc);
        Assert.Contains(engine.ProblemsToFile(), item => item.Id == first.Id);
        Assert.False(CoordinationEngine.CommentDue(state.Problems[first.Id]));
    }

    // One failed call can be a passing network blip; it becomes an issue once it repeats or shows up on another machine.
    [Fact]
    public void AnAutomaticReportIsFiledOnlyOnceTheFailureRepeats() {
        var engine = new CoordinationEngine(CreateState(), Now);
        var report = new LedgerProblemReport("wake", "failure", "The Ledger answered HTTP 500.", Automatic: true);
        engine.ReportProblem(report, Pc);
        Assert.Empty(engine.ProblemsToFile());
        engine.ReportProblem(report, Mac);
        Assert.Single(engine.ProblemsToFile());
    }

    // A problem that went quiet for a month and comes back is a new problem, not the old count and issue.
    [Fact]
    public void AProblemQuietForAMonthStartsAgain() {
        var state = CreateState();
        var first = new CoordinationEngine(state, Now).ReportProblem(new("ask", "failure", "Broken"), Pc);
        new CoordinationEngine(state, Now).ProblemFiled(first.Id, "EvotecIT/IntelligenceX", 9, 1, 1);
        var later = Now.AddDays(31);
        Assert.Empty(new CoordinationEngine(state, later).ProblemsToFile());
        var again = new CoordinationEngine(state, later).ReportProblem(new("ask", "failure", "Broken"), Pc);
        Assert.Equal((1, (int?)null), (again.Count, again.Issue));
    }

    // New problems go first, so problems that keep coming back can't hold them off; an issue in a repository no longer
    // configured counts as none.
    [Fact]
    public void NewProblemsAreFiledBeforeRepeatsAndIssuesStayWithTheirRepository() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var old = Enumerable.Range(0, 5).Select(i => engine.ReportProblem(new("ask", "failure", "Old " + (char)('a' + i)), Pc)).ToArray();
        foreach (var view in old) {
            engine.ProblemFiled(view.Id, "EvotecIT/Old", 1, 1, 1);
            engine.ReportProblem(new("ask", "failure", view.Id == old[0].Id ? "Old a" : "Old " + (char)('a' + Array.IndexOf(old, view))), Pc);
        }
        var fresh = engine.ReportProblem(new("ask", "failure", "New"), Pc);
        Assert.Equal(fresh.Id, engine.ProblemsToFile()[0].Id);
        Assert.Null(state.Problems[old[0].Id].IssueIn("EvotecIT/IntelligenceX"));
        Assert.Equal(1, state.Problems[old[0].Id].IssueIn("evotecit/old"));
    }

    // One problem GitHub keeps refusing must not hold back the others.
    [Fact]
    public void AProblemWhoseFilingFailedWaitsWhileTheOthersGoAhead() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var first = engine.ReportProblem(new("ask", "failure", "First"), Pc);
        engine.ReportProblem(new("ask", "failure", "Second"), Pc);
        Assert.True(engine.ProblemFilingFailed(first.Id));
        Assert.Equal("Second", Assert.Single(engine.ProblemsToFile()).Summary);
        Assert.Equal(2, new CoordinationEngine(state, Now.AddHours(1)).ProblemsToFile().Length);
    }

    [Fact]
    public void ReportsAreCheckedAndCleanedBeforeTheyCanReachAPublicIssue() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Assert.Equal("invalid-problem", Assert.Throws<CoordinationConflictException>(() =>
            engine.ReportProblem(new("pr_ready", "complaint", "Something"), Pc)).Message);
        Assert.Equal("problem-role-denied", Assert.Throws<CoordinationConflictException>(() =>
            engine.ReportProblem(new("pr_ready", "failure", "Something"), Pc with { Role = "reader" })).Message);

        var view = engine.ReportProblem(new("ask", "failure", "Failed reading C:\\Users\\someone\\repo\\file.json with token=abc123",
            "Session 2db33419-31f8-4ca3-93fa-a4840d692a40 at /Users/someone/x and ghp_" + new string('a', 36)), Pc);
        var problem = state.Problems[view.Id];
        Assert.Equal("Failed reading [path] with [credential]", problem.Summary);
        Assert.Equal("Session [id] at [path] and [credential]", problem.Detail);
        var json = engine.ReportProblem(new("ask", "failure", "Rejected", "{\"password\":\"example-private-value\", \"api_key\": 'x y'}"), Pc);
        Assert.Equal("{[credential], [credential]}", state.Problems[json.Id].Detail);
        var header = engine.ReportProblem(new("ask", "failure", "Header", "Authorization: Bearer abc.def and Authorization: Basic dXNlcg=="), Pc);
        Assert.Equal("[credential] and [credential]", state.Problems[header.Id].Detail);
        var compound = engine.ReportProblem(new("ask", "failure", "Compound",
            "{\"client_secret\":\"example-private-value\",\"access_token\":\"short\"} refresh-token=abc"), Pc);
        Assert.Equal("{[credential],[credential]} [credential]", state.Problems[compound.Id].Detail);
        var more = engine.ReportProblem(new("ask", "failure", "More",
            "Request to https://someone:example-value@example.com/api failed reading C:\\Users\\Jane Doe\\private\\config.json today"), Pc);
        Assert.Equal("Request to https://[credential]@example.com/api failed reading [path] today", state.Problems[more.Id].Detail);
        var escaped = engine.ReportProblem(new("ask", "failure", "Escaped", "{\"password\":\"prefix\\\"private-suffix\"}"), Pc);
        Assert.Equal("{[credential]}", state.Problems[escaped.Id].Detail);
        var nearUrl = engine.ReportProblem(new("ask", "failure", "Near a link",
            "{\"url\":\"https://example.com\",\"password\":\"front@private-suffix\"}"), Pc);
        Assert.Equal("{\"url\":\"https://example.com\",[credential]}", state.Problems[nearUrl.Id].Detail);
        var aliases = engine.ReportProblem(new("ask", "failure", "Aliases",
            "{\"pwd\":\"one\"} https://user:a;b,c@example.com/x /root/private/finance.json"), Pc);
        Assert.Equal("{[credential]} https://[credential]@example.com/x [path]", state.Problems[aliases.Id].Detail);
        var at = engine.ReportProblem(new("ask", "failure", "Request to https://someone:front@tail@example.com/api failed"), Pc);
        Assert.Equal("Request to https://[credential]@example.com/api failed", state.Problems[at.Id].Summary);
        var after = engine.ReportProblem(new("ask", "failure", "Call https://someone:pw@service.example,token=abc@tail-value failed"), Pc);
        Assert.Equal("Call https://[credential]@service.example,[credential] failed", state.Problems[after.Id].Summary);

        var filer = new LedgerProblemFiler(null!, new LedgerProblemSettings { Repository = "EvotecIT/IntelligenceX" }, new string('c', 40));
        var body = filer.Body(problem, closed: 7);
        Assert.DoesNotContain("workstation", body);
        Assert.DoesNotContain(problem.Detail!, body);
        Assert.Contains("Seen 1 time on 1 machine", body);
        Assert.Contains("- Kind: failure", body);
        Assert.Contains(LedgerProblemFiler.Marker(problem), body);
        Assert.Contains("`cccccccccccc`", body);
        Assert.Contains("This came back after #7 was closed.", body);
        Assert.Equal("Ledger ask: Failed reading [path] with [credential]", LedgerProblemFiler.Title(problem));
    }

    // Rejections and timeouts are the caller's or the network's; only a server error or an unreadable answer is the Ledger's.
    [Fact]
    public void OnlyFailuresThatPointAtTheLedgerAreReportedAutomatically() {
        Assert.Equal("The Ledger answered HTTP 500.", ProblemTools.Describe(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)));
        Assert.NotNull(ProblemTools.Describe(new JsonException("bad")));
        var unreadable = new InvalidDataException("Ledger response is missing.");
        unreadable.Data[LedgerReadClient.UnreadableResponseKey] = true;
        Assert.NotNull(ProblemTools.Describe(unreadable));
        Assert.Null(ProblemTools.Describe(new InvalidDataException("Coordination command exceeds its bound.")));
        Assert.Null(ProblemTools.Describe(new HttpRequestException("x", null, HttpStatusCode.Conflict)));
        Assert.Null(ProblemTools.Describe(new HttpRequestException("refused")));
        Assert.Null(ProblemTools.Describe(new CoordinationCommandRejectedException("invalid-wake")));
        Assert.Null(ProblemTools.Describe(new TaskCanceledException()));
    }

    [Fact]
    public async Task AReportReachesTheWriterAndComesBackCounted() {
        var directory = LedgerTestPaths.NewDirectory("problems");
        try {
            using (var store = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), CreateState().Policy)) {
                await store.InitializeAsync();
                await store.ExecuteAsync((engine, _) => engine.ReportProblem(new("pr_ready", "missing", "No way to read a single check"), Pc), Now,
                    CancellationToken.None);
                var view = await store.ExecuteAsync((engine, _) => engine.ReportProblem(new("pr_ready", "missing", "No way to read a single check"), Mac,
                    "1.0+" + new string('a', 40) + "/10.0/os"),
                    Now.AddMinutes(1), CancellationToken.None);
                Assert.Equal((2, 2), (view.Count, view.Machines));
            }
            using var reopened = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), CreateState().Policy);
            await reopened.InitializeAsync();
            var problem = Assert.Single(await reopened.ExecuteAsync((engine, _) => engine.ProblemsToFile(), Now.AddMinutes(2), CancellationToken.None));
            var history = await reopened.ExecuteAsync((engine, state) => {
                engine.ProblemFiled(problem.Id, "org/project", 7, 1, 1);
                engine.ProblemFiled(problem.Id, "org/project", 8, 2, 2, 7, Now, new string('a', 40));
                return state.ProblemHistory[problem.Id];
            }, Now.AddMinutes(2), CancellationToken.None);
            var automatic = problem with { Automatic = true, CheckedCount = 1 };
            Assert.Equal("possible-regression", ProblemHistory.Classify(automatic, history, Now, history.ClosingCommit));
            Assert.Equal("historical", ProblemHistory.Classify(problem, history, problem.LastSeenUtc, null));
            Assert.Equal("recurrence-needs-verification", ProblemHistory.Classify(
                automatic with { Count = 3 }, history, Now, history.ClosingCommit));
            var repeat = history with { Reports = [new(1, Now.AddSeconds(-1), new string('a', 40)), history.Reports[^1]] };
            Assert.Equal("previous-build", ProblemHistory.Classify(automatic, repeat, Now, new string('b', 40)));
            Assert.Equal("recurrence-needs-verification", ProblemHistory.Classify(problem, repeat, Now, new string('b', 40)));
        } finally {
            Directory.Delete(directory, recursive: true);
        }
    }
}
