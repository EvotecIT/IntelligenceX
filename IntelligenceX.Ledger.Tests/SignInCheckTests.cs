using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class SignInCheckTests : IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
    private readonly List<SignInFact> _published = [];
    private static readonly DateTimeOffset Now = new(2026, 1, 12, 12, 0, 0, TimeSpan.Zero);

    private AgentService Service(CodexRefreshIncident? incident = null, bool local = false) {
        Directory.CreateDirectory(_directory);
        var settings = new AgentSettings {
            MachineId = "workstation", ReporterConfig = Path.Combine(_directory, "reporter.json"), CoordinationConfig = Path.Combine(_directory, "host.json"),
            StateDirectory = Path.Combine(_directory, local ? "local" : "state"), WorkspaceRoot = Path.Combine(_directory, "work"), Capabilities = ["windows-powershell"]
        };
        var ledger = new LedgerReadClient(new LedgerClientSettings { Endpoint = "http://127.0.0.1:9/", ReadToken = new string('r', 32) });
        return new AgentService(settings, "workstation", ledger, local ? null : _published.Add, codexRefresh: incident) {
            SignInPrompt = (_, _) => Task.CompletedTask
        };
    }

    [Theory]
    [InlineData("codex", "claude")]
    [InlineData("claude", "codex")]
    public void OnlyTheProviderAwaitingConfirmationRetriesAfterOneMinute(string waiting, string healthy) {
        var service = Service();
        Assert.True(service.TryScheduleProbe(healthy, Now));
        Assert.True(service.TryScheduleProbe(waiting, Now));
        service.ObserveCheck(healthy, "signed-in");
        service.ObserveCheck(waiting, "signed-out");

        Assert.False(service.TryScheduleProbe(waiting, Now.AddSeconds(59)));
        Assert.True(service.TryScheduleProbe(waiting, Now.AddMinutes(1)));
        Assert.False(service.TryScheduleProbe(healthy, Now.AddMinutes(1)));
        service.ObserveCheck(waiting, "signed-in");
        Assert.False(service.TryScheduleProbe(waiting, Now.AddMinutes(5)));
        Assert.True(service.TryScheduleProbe(healthy, Now.AddMinutes(5)));
        Assert.True(service.TryScheduleProbe(waiting, Now.AddMinutes(6)));
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData(0, "signed-in")]
    [InlineData(1, "signed-out")]
    public void ACodexCheckThatDidNotFinishIsUnknownNotSignedOut(int? exit, string expected) =>
        Assert.Equal(expected, AgentService.CodexStatus(exit));

    [Theory]
    [InlineData(null, "", "unknown")]
    [InlineData(1, "", "unknown")]
    [InlineData(1, "{\"error\":\"internal\"}", "unknown")]
    [InlineData(0, "", "signed-in")]
    [InlineData(1, "{\"loggedIn\":false}", "signed-out")]
    [InlineData(0, "{\"loggedIn\":true,\"loginExpiresAt\":\"2026-01-12T11:00:00Z\"}", "expired")]
    [InlineData(0, "{\"loggedIn\":true,\"loginExpiresAt\":\"2026-01-12T13:00:00Z\"}", "signed-in")]
    public void AClaudeCheckIsSignedOutOnlyWhenItSaysSo(int? exit, string output, string expected) =>
        Assert.Equal(expected, AgentService.ClaudeStatus(exit, output, Now));

    [Theory]
    [InlineData("failed", "Your access token could not be refreshed because you have since logged out or signed in to another account. Please sign in again.", true)]
    [InlineData("rejected", "turn/start rejected: Your access token could not be refreshed because your refresh token has expired. Please log out and sign in again.", true)]
    [InlineData("failed", "HTTP 401: Bad credentials from gh pr create.", false)]
    [InlineData("completed", "Your access token could not be refreshed", false)]
    public void CodexRefreshIncidentRequiresRuntimeProofToClear(string status, string error, bool blocked) {
        Directory.CreateDirectory(_directory);
        var shared = new CodexRefreshIncident(_directory, _published.Add);
        var service = Service(shared);
        service.ObserveCheck("codex", "signed-in");
        var oldTurn = shared.Revision;

        Assert.Equal(blocked, service.ObserveCodexRefreshFailure(new("test-turn", status, null, TurnTokens.None, "test-model", error)));
        Assert.Equal(!blocked, service.CanCreateHelper("codex"));
        service.ObserveCheck("codex", "signed-in");

        Assert.True(service.CanCreateHelper("codex"));
        Assert.Equal(blocked ? "refresh-failed" : "signed-in", _published[^1].Reason);
        Assert.Equal(blocked, _published[^1].Required);
        Assert.Equal(blocked ? 2 : 1, _published.Count);

        service.ObserveCodexTurnSuccess(oldTurn);
        Assert.Equal(blocked, _published[^1].Required);
        service.ObserveCodexTurnSuccess(shared.Revision);
        Assert.Equal(("signed-in", false), (_published[^1].Reason, _published[^1].Required));
    }

    [Fact]
    public void LocalCodexRefreshFailureSurvivesOlderProbesQuotaAndRestart() {
        var path = Path.Combine(_directory, "state");
        Directory.CreateDirectory(path);
        var shared = new CodexRefreshIncident(path, _published.Add);
        var central = Service(shared);
        var local = Service(shared, local: true);
        central.ObserveCheck("codex", "signed-in");
        var oldProbe = shared.Revision;

        Assert.True(local.ObserveCodexRefreshFailure(new("local-turn", "failed", null, TurnTokens.None, "test-model",
            "Your access token could not be refreshed because your refresh token has expired.")));
        var incident = _published[^1];
        Assert.Equal("refresh-failed", incident.Reason);
        central.ObserveCheck("codex", "signed-in", oldProbe);
        Assert.False(central.CanCreateHelper("codex"));
        central.ObserveCheck("codex", "signed-in", shared.Revision);
        Assert.True(central.CanCreateHelper("codex"));
        central.Observe("codex", false, "usage-limit");
        Assert.False(central.CanCreateHelper("codex"));
        Assert.Equal(incident, _published[^1]);

        var restarted = new CodexRefreshIncident(path, _published.Add);
        var afterRestart = Service(restarted);
        Assert.Equal(incident.SinceUtc, _published[^1].SinceUtc);
        Assert.False(afterRestart.CanCreateHelper("codex"));
        afterRestart.ObserveCheck("codex", "signed-in", restarted.Revision);
        Assert.True(afterRestart.CanCreateHelper("codex"));
        Assert.Equal("refresh-failed", _published[^1].Reason);

        afterRestart.Observe("codex", false, "usage-limit");
        Assert.False(afterRestart.CanCreateHelper("codex"));
        Service(restarted, local: true).ObserveCodexTurnSuccess(restarted.Revision);
        Assert.True(afterRestart.CanCreateHelper("codex"));
        Assert.Equal(("signed-in", false), (_published[^1].Reason, _published[^1].Required));
        afterRestart.Observe("codex", false, "usage-limit");
        Assert.False(afterRestart.CanCreateHelper("codex"));
        Assert.Null(new CodexRefreshIncident(path, _published.Add).SinceUtc);
    }

    // Protects Claude helpers after a usage limit: nothing else tries Claude, so a limit that never lapsed would end them for good.
    [Fact]
    public void AClaudeUsageLimitLapsesAfterThePolicysInterval() {
        Directory.CreateDirectory(_directory);
        var service = Service(new CodexRefreshIncident(_directory, _published.Add));
        service.ObserveCheck("claude", "signed-in");
        service.Observe("claude", false, "usage-limit");
        service.ObserveCheck("claude", "signed-in");
        Assert.False(service.CanCreateHelper("claude"));
        service._policy = new() { UsageLimitProbeMinutes = 0 };
        service.ObserveCheck("claude", "unknown");
        Assert.False(service.CanCreateHelper("claude"));
        service.ObserveCheck("claude", "signed-in");
        Assert.True(service.CanCreateHelper("claude"));
    }

    [Fact]
    public void SharedRecoverySeparatesSignedOutConfirmations() {
        Directory.CreateDirectory(_directory);
        var shared = new CodexRefreshIncident(_directory, _published.Add);
        var central = Service(shared);
        central.ObserveCheck("codex", "signed-in");
        central.ObserveCheck("codex", "signed-out");

        var local = Service(shared, local: true);
        Assert.True(local.ObserveCodexRefreshFailure(new("local-turn", "failed", null, TurnTokens.None, "test-model",
            "Your access token could not be refreshed because your refresh token has expired.")));
        central.ObserveCheck("codex", "signed-in", shared.Revision);
        local.ObserveCodexTurnSuccess(shared.Revision);

        central.ObserveCheck("codex", "signed-out", shared.Revision);
        Assert.True(central.CanCreateHelper("codex"));
        Assert.Equal("signed-in", _published[^1].Reason);
        central.ObserveCheck("codex", "signed-out", shared.Revision);
        Assert.False(central.CanCreateHelper("codex"));
        Assert.Equal("signed-out", _published[^1].Reason);
    }

    [Fact]
    public void FailedIncidentWritesRetryOnlyTheLatestValue() {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "codex-refresh-incident.json");
        var incident = new CodexRefreshIncident(_directory, _published.Add);

        Directory.CreateDirectory(path);
        incident.Failed();
        Directory.Delete(path);
        Assert.False(File.Exists(path));
        incident.PersistPending();
        Assert.Equal(incident.SinceUtc, new CodexRefreshIncident(_directory, _published.Add).SinceUtc);

        File.Delete(path);
        Directory.CreateDirectory(path);
        incident.Recovered();
        Directory.Delete(path);
        incident.PersistPending();
        Assert.Equal("null", File.ReadAllText(path));
    }

    [Fact]
    public void OneSignedOutCheckKeepsSignedInAndTheSecondInARowAsksForSignIn() {
        var service = Service();
        service.ObserveCheck("codex", "signed-in");
        service.ObserveCheck("codex", "signed-out");
        Assert.Equal(("signed-in", false), (_published[^1].Reason, _published[^1].Required));
        service.ObserveCheck("codex", "signed-out");
        Assert.Equal(("signed-out", true), (_published[^1].Reason, _published[^1].Required));
        Assert.Equal(["signed-in", "signed-out"], _published.Select(fact => fact.Reason));
    }

    [Fact]
    public void FailedChecksBetweenGoodOnesPublishNothing() {
        var service = Service();
        service.ObserveCheck("claude", "signed-in");
        service.ObserveCheck("claude", "unknown");
        service.ObserveCheck("claude", "signed-in");
        service.ObserveCheck("claude", "unknown");
        service.ObserveCheck("claude", "signed-out");
        service.ObserveCheck("claude", "signed-in");
        Assert.Equal(["signed-in"], _published.Select(fact => fact.Reason));
    }

    [Theory]
    [InlineData("claude", "signed-out")]
    [InlineData("codex", "unknown")]
    public void StartupWaitsForConfirmedSignInBeforeOfferingNewHelpers(string provider, string firstCheck) {
        var service = Service();
        service.ObserveCheck(provider, firstCheck);
        Assert.Equal(("unknown", false), (_published[^1].Reason, _published[^1].Required));
        Assert.False(service.CanCreateHelper(provider));
        service.ObserveCheck(provider, "signed-in");
        Assert.True(service.CanCreateHelper(provider));
        service.ObserveCheck(provider, "unknown");
        Assert.True(service.CanCreateHelper(provider));
        Assert.Equal(["unknown", "signed-in"], _published.Select(fact => fact.Reason));
    }

    [Fact]
    public void ASignedOutCheckBetweenGoodOnesNeverAsksForSignIn() {
        var service = Service();
        service.ObserveCheck("claude", "signed-in");
        service.ObserveCheck("claude", "signed-out");
        service.ObserveCheck("claude", "signed-in");
        service.ObserveCheck("claude", "expired");
        Assert.DoesNotContain(_published, fact => fact.Required);
    }

    [Fact]
    public void ASuccessfulTurnRestartsTheConfirmationCount() {
        var service = Service();
        service.ObserveCheck("codex", "signed-out");
        service.ObserveCodexTurnSuccess(startRevision: 0);
        service.ObserveCheck("codex", "signed-out");
        Assert.DoesNotContain(_published, fact => fact.Required);
    }

    [Fact]
    public void AnUnknownCheckDoesNotClearASignInFailureFromASend() {
        var service = Service();
        service.Observe("claude", false, "expired");
        service.ObserveCheck("claude", "unknown");
        service.ObserveCheck("claude", "signed-out");
        Assert.Equal(("expired", true), (_published[^1].Reason, _published[^1].Required));
    }

    [Fact]
    public void AnUnknownCheckKeepsAConfirmedSignOutAndASignInClearsIt() {
        var service = Service();
        service.ObserveCheck("codex", "signed-out");
        service.ObserveCheck("codex", "signed-out");
        service.ObserveCheck("codex", "unknown");
        Assert.Equal(("signed-out", true), (_published[^1].Reason, _published[^1].Required));
        service.ObserveCheck("codex", "signed-in");
        Assert.Equal(("signed-in", false), (_published[^1].Reason, _published[^1].Required));
    }

    [Fact]
    public async Task TheLedgerShowsAnUnknownCheckAsDoneWithItsOwnReason() {
        Directory.CreateDirectory(_directory);
        var settings = new LedgerSettings { DataDirectory = _directory, ReadToken = new('r', 32), WriteToken = new('w', 32),
            ExpectedReporters = new() { ["workstation"] = ["workstation-watcher"] } };
        var unknown = new LedgerEvent {
            EventId = Guid.NewGuid(), Epoch = new Guid("00000000-0000-0000-0000-000000000001"), Sequence = 1, MachineId = "workstation",
            ReporterId = "workstation-watcher", ItemId = "workstation:sign-in:codex", ItemKind = "sign-in", Provider = "codex", Source = "watcher",
            ObservedAtUtc = Now, SignIn = new("codex", false, "unknown", "codex login", Now, Now)
        };
        Assert.True(EventAdmission.Valid(unknown, settings, Now));
        Assert.False(EventAdmission.Valid(unknown with { SignIn = unknown.SignIn! with { Required = true } }, settings, Now));
        using var store = new LedgerStore(Path.Combine(_directory, "sign-in.sqlite"), new(new()));
        await store.InitializeAsync();
        await store.IngestAsync([unknown], Now);
        var view = LedgerItemView.From(Assert.Single(await store.EvaluateAllAsync(Now)));
        Assert.Equal(("done", "sign-in-unknown", Now), (view.Verdict, view.ReasonCode, view.SignIn!.SinceUtc));
    }

    public void Dispose() {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
