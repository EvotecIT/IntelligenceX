using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IntelligenceX.Desktop.Model;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;
using IntelligenceX.Ledger.Contracts;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public class NeedTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly OwnerCard Question = new("topic:one", "rev-1", "Keep the export?", "contoso/reports", "question", "waiting", "It has two users.", null, Now, null, null, 0, 0) {
        Answers = ["Yes", "No"], PullRequests = ["contoso/reports#7"]
    };

    private static DeskPart Project(OwnerCard card, bool canAnswer, params LedgerWorkRow[] work) => LedgerSource.Project(new(Now, 0, [], [], work, [], false),
        new(Now, Now, [], false, [card], [], [], new() { ["waitingOnOwner"] = 1 }), new([], 0), "desk", canAnswer: canAnswer);

    [Fact]
    public void Answers_are_offered_only_where_they_can_be_delivered_and_a_card_opens_its_pull_request() {
        Assert.Equal(["Yes", "No"], Assert.Single(Project(Question, true).Needs).Answers);
        var reading = Assert.Single(Project(Question, false).Needs);
        Assert.Empty(reading.Answers);
        Assert.Equal(("https://github.com/contoso/reports/pull/7", "Open"), (reading.Url, reading.Action));
        const string address = "https://github.com/contoso/reports/pull/8";
        Assert.Equal(address, Assert.Single(Project(Question with { PullRequests = [address] }, false).Needs).Url);
    }

    /// <summary>Answers each request once with the given status and keeps what was sent.</summary>
    private static async Task<(List<string> Sent, bool Taken)> Answer(HttpStatusCode status, NeedItem need, string answer) {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sent = new List<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serving = Task.Run(async () => {
            try {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                var stream = client.GetStream();
                var buffer = new byte[16_384];
                var text = "";
                while (!text.EndsWith('}')) {
                    var read = await stream.ReadAsync(buffer, stop.Token);
                    if (read == 0) break;
                    text += Encoding.UTF8.GetString(buffer, 0, read);
                }
                sent.Add(text);
                var body = status == HttpStatusCode.OK ? JsonSerializer.Serialize(Question, JsonSerializerOptions.Web) : "";
                await stream.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 " + (int)status + " x\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body), stop.Token);
            } catch (OperationCanceledException) { }
        });
        var endpoint = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        bool taken;
        await using (var source = new LedgerSource(new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = new('a', 32) }), "desk",
            LedgerReadClient.ForOwner(new() { Endpoint = endpoint, OwnerToken = new('b', 32) })))
            taken = await source.AnswerAsync(need, answer, stop.Token);
        await stop.CancelAsync();
        await serving;
        return (sent, taken);
    }

    [Fact]
    public async Task An_answer_goes_out_once_with_the_persons_own_credential_and_the_version_they_saw() {
        var need = Assert.Single(Project(Question, true).Needs);
        var (sent, taken) = await Answer(HttpStatusCode.OK, need, "Yes");
        Assert.True(taken);
        var request = Assert.Single(sent);
        Assert.StartsWith("POST /api/ledger/v1/owner-receipt ", request);
        Assert.Contains("Bearer " + new string('b', 32), request);
        using var body = JsonDocument.Parse(request[request.IndexOf('{')..]);
        Assert.Equal(["topic:one", "rev-1", "answer", "desk", "Yes"], new[] { "id", "revision", "action", "device", "answer" }.Select(name => body.RootElement.GetProperty(name).GetString()));
    }

    [Fact]
    public async Task An_answer_to_a_changed_card_or_one_that_was_not_offered_is_not_delivered() {
        var need = Assert.Single(Project(Question, true).Needs);
        Assert.False((await Answer(HttpStatusCode.Conflict, need, "Yes")).Taken);
        var (sent, taken) = await Answer(HttpStatusCode.OK, need, "Maybe");
        Assert.False(taken);
        Assert.Empty(sent);
    }

    [Theory]
    [InlineData("https://ledger.example.com/", null, true)]
    [InlineData("https://other.example.com", null, false)]
    [InlineData("https://ledger.example.com", "b", false)]
    public void Answers_are_on_only_for_the_ledger_that_asked(string endpoint, string? pin, bool on) {
        var file = Path.GetTempFileName();
        try {
            File.WriteAllText(file, JsonSerializer.Serialize(new { endpoint, ownerToken = new string('b', 32), certificateSha256 = pin is null ? null : new string('b', 64) }));
            using var owner = AgentSources.OpenOwner(file, new() { Endpoint = "https://ledger.example.com", ReadToken = new('a', 32), CertificateSha256 = new('a', 64) });
            Assert.Equal(on, owner is not null);
            // Without a pin of its own, an answer still trusts only the server that was read from.
            Assert.Equal(new('a', 64), AgentSources.Pinned(new() { Endpoint = endpoint, OwnerToken = new('b', 32) }, new() { Endpoint = endpoint, ReadToken = new('a', 32), CertificateSha256 = new('a', 64) }).CertificateSha256);
        } finally { File.Delete(file); }
    }

    private sealed class Late : IDeskSource {
        public async Task RunAsync(Action<DeskPart> report, CancellationToken token) { report(new() { Needs = [new("1", NeedKind.Question, "Keep it?", "")] }); await Task.Delay(-1, token); }
        public Task<bool> AnswerAsync(NeedItem need, string answer, CancellationToken token) => Task.FromException<bool>(new OperationCanceledException());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task An_answer_that_runs_out_of_time_can_be_given_again() {
        await using var hub = new DeskHub([new Late()], TimeSpan.FromDays(7));
        var ready = new TaskCompletionSource<NeedItem>();
        hub.Changed += desk => { if (desk.Fresh.Count > 0) ready.TrySetResult(desk.Fresh[0]); };
        hub.Start();
        var row = new NeedRow(await ready.Task.WaitAsync(TimeSpan.FromSeconds(20)), hub.AnswerAsync, _ => { });
        await row.SendAsync("Yes", "Sent: Yes", "Not delivered");
        Assert.Equal((true, true, "Not delivered"), (row.IsFree, row.Failed, row.Outcome));
    }

    [Fact]
    public async Task A_sign_in_starts_even_when_a_session_of_the_same_provider_is_listed_first() {
        LedgerWorkRow Row(string kind) => new("Fix search", null, new(kind, kind, "desk", "claude", "needs-you", "question", Now, "source-event", Now, 1, [], false, null, [], [], [], null, [], Guid.NewGuid()));
        var actions = new PageTests.Actions();
        await using var source = new LedgerSource(new LedgerReadClient(new LedgerClientSettings { Endpoint = "http://127.0.0.1:7348", ReadToken = new('a', 32) }), "desk", actions: actions);
        var part = await source.ReadPartsAsync(Task.FromResult(new LedgerWorkView(Now, 0, [], [], [Row("session"), Row("sign-in")], [], false)),
            Task.FromResult(new OwnerDashboard(Now, Now, [], false, [], [], [], [])), Task.FromResult(new BudgetStatus([], 0)), default);
        Assert.True(await source.AnswerAsync(part.Needs.Single(need => need.Action == "Sign in"), "Sign in", default));
        Assert.Equal(["sign in claude"], actions.Done);
    }

    [Theory]
    [InlineData("healthy", "signed-in", true, "usage-limit", null, "at its limit", nameof(MachineHealth.Warn))]
    [InlineData("healthy", null, true, "usage-limit", null, "at its limit", nameof(MachineHealth.Warn))]
    [InlineData("healthy", "signed-in", true, "expired", null, "needs a new sign-in", nameof(MachineHealth.Bad))]
    [InlineData("healthy", "signed-in", false, "ready", null, "signed in", nameof(MachineHealth.Good))]
    [InlineData("healthy", "not-installed", false, "ready", "ready", "app ready", nameof(MachineHealth.Good))]
    [InlineData("reporter-silent", "signed-in", false, "ready", null, "signed in", nameof(MachineHealth.Warn))]
    public void A_sign_in_says_what_is_really_wrong(string reporter, string? state, bool required, string reason, string? app, string shown, string health) {
        var machine = new AuthMachine("desk", reporter, Now, null, state is null ? [] : [new("claude", state, Now.AddHours(-2))], [new("claude", required, reason, "", Now, Now)]) { ClaudeApp = app };
        var item = Assert.Single(LedgerFacts.Describe(new("ok", null, null), new(Now, [machine], [], []), null, "desk", Now).SignIns);
        Assert.Equal((shown, health), (item.State, item.Health.ToString()));
        Assert.Equal(reporter != "healthy", item.Detail?.Contains("last checked") == true);
    }

    [Fact]
    public void Sessions_and_sign_ins_can_be_opened_only_on_their_own_computer() {
        LedgerWorkRow Row(string machine, string kind) => new("Fix search", null, new(machine + kind, kind, machine, "claude", "needs-you", "question", Now, "source-event", Now, 1, [], false, null, [], [], [], null, [], Guid.NewGuid()));
        var needs = Project(Question with { Status = "done", Receipt = "answered" }, true, Row("desk", "session"), Row("builder", "session"), Row("desk", "sign-in"), Row("builder", "sign-in")).Needs;
        Assert.Equal(["Sign in", null, "Open", null], needs.Select(need => need.Action));
        Assert.Contains("on builder", needs[3].Why);
    }

    [Fact]
    public async Task Only_a_real_session_id_reaches_the_command_line() {
        Assert.True(LocalActions.CanOpen("claude", Guid.NewGuid().ToString()));
        Assert.False(LocalActions.CanOpen("copilot", Guid.NewGuid().ToString()));
        Assert.False(LocalActions.CanOpen("claude", "x & calc"));
        Assert.False(await LocalActions.Instance.OpenSessionAsync("claude", "x & calc", null, default));
    }

    [Fact]
    public async Task A_request_says_what_became_of_a_click_and_takes_one_answer() {
        var results = new Queue<TaskCompletionSource<bool>>([new(), new()]);
        var waiting = results.ToArray();
        var asked = 0;
        var row = new NeedRow(new("1", NeedKind.Question, "Keep it?", "") { Answers = ["Yes", "No"] }, (_, _) => { asked++; return results.Dequeue().Task; }, _ => { });
        var first = row.SendAsync("Yes", "Sent: Yes", "Not delivered");
        await row.SendAsync("No", "Sent: No", "Not delivered");
        Assert.Equal((1, false), (asked, row.IsFree));
        waiting[0].SetResult(false);
        await first;
        Assert.Equal((true, true, "Not delivered"), (row.IsFree, row.Failed, row.Outcome));
        var second = row.SendAsync("Yes", "Sent: Yes", "Not delivered");
        waiting[1].SetResult(true);
        await second;
        Assert.Equal((false, false, "Sent: Yes"), (row.IsFree, row.Failed, row.Outcome));
    }

    [Fact]
    public async Task The_ledger_card_tells_signed_out_blocked_and_silent_apart_and_keeps_what_it_knew() {
        await using var source = new LedgerSource(new LedgerReadClient(new LedgerClientSettings { Endpoint = "http://127.0.0.1:7348", ReadToken = new('a', 32) }), "desk");
        var auth = new AuthStateView(Now, [
            new("builder", "healthy", Now, null, [new("codex", "signed-in", Now)], []) { Blocked = [new("codex", 2, Now.AddMinutes(-6), "Sign in")] },
            new("desk", "healthy", Now, null, [new("github", "signed-out", Now), new("claude", "not-installed", Now), new("codex", "signed-in", Now) { Facts = new() { ["env-override"] = "OPENAI_API_KEY (user)" } }], [])
        ], [new("desk", "github", Now, "state", "signed-in", "signed-out"), new("desk", "codex", Now, "config-fingerprint", "a", "b"), new("desk", "github", Now.AddHours(-1), "scopes", "repo,gist", "repo")], []);
        var budget = new GitHubBudgetView(Now, [], [], []);
        var good = await source.DescribeAsync(Task.FromResult(new LedgerHealth("ok", null, Now.AddDays(-3))), Task.FromResult(auth), Task.FromResult(budget), Now, default);
        Assert.Equal([("desk", "GitHub", MachineHealth.Bad), ("desk", "Codex", MachineHealth.Warn), ("builder", "Codex", MachineHealth.Bad)], good.SignIns.Select(item => (item.Machine, item.Provider, item.Health)));
        Assert.Contains("2 jobs waiting", good.SignIns[2].Detail);
        Assert.Equal(["GitHub signed out", "GitHub lost gist"], good.Changes.Select(change => change.Text));

        var partly = await source.DescribeAsync(Task.FromResult(new LedgerHealth("ok", null, null)), Task.FromException<AuthStateView>(new IOException()), Task.FromResult(budget), Now, default);
        Assert.Equal((MachineHealth.Good, 3), (partly.Health, partly.SignIns.Count));
        Assert.NotNull(partly.Problem);
        var silent = await source.DescribeAsync(Task.FromException<LedgerHealth>(new IOException()), Task.FromResult(auth), Task.FromResult(budget), Now, default);
        Assert.Equal((MachineHealth.Bad, "Not answering", 3), (silent.Health, silent.State, silent.SignIns.Count));
    }
}
