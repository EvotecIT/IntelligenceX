using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Mcp;
using ModelContextProtocol;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

// Exercise real loopback refusal and dropped connections without parallel workloads
// starving the connection timer before Windows can report the socket error.
[Collection("Ledger stability")]
public sealed class AskToolsTests {
    [Fact]
    public async Task AnOversizedBriefReportsTheByteCountBeforeResolvingTheSessionOrSending() {
        using var ledger = LedgerReadClient.ForCoordination(new("http://127.0.0.1:1", new string('t', 32)), LedgerTestLimits.Unhurried);
        var oversized = new string('é', CoordinationAsk.MaximumTaskBytes / 2) + "a";

        var refused = await Assert.ThrowsAsync<McpException>(() => new AskTools(ledger).Ask(oversized, sessionProvider: "unrecognized"));

        using var result = JsonDocument.Parse(refused.Message);
        Assert.Equal("ask-task-too-large", result.RootElement.GetProperty("error").GetString());
        Assert.Equal(CoordinationAsk.MaximumTaskBytes + 1, result.RootElement.GetProperty("actualBytes").GetInt32());
        Assert.Equal(CoordinationAsk.MaximumTaskBytes, result.RootElement.GetProperty("maxBytes").GetInt32());
    }

    [Fact]
    public void TheAskingSessionComesFromTheCallerOrTheEnvironment() {
        string? None(string _) => null;
        string? Native(string name) => name == "CLAUDE_CODE_SESSION_ID" ? "original" : null;
        Assert.Equal(("claude", "original"), CoordinationTools.RerouteSession("original", "claude", None));
        Assert.Equal(("claude", "original"), CoordinationTools.RerouteSession(null, null, Native));
        Assert.Throws<McpException>(() => CoordinationTools.RerouteSession("another", "claude", Native));
        Assert.Throws<McpException>(() => CoordinationTools.RerouteSession("original", "codex", Native));
        Assert.Equal(("codex", "01a1e9af-1b37"), AskTools.CurrentSession("01A1E9AF-1B37", null, None));
        Assert.Equal(("claude", "Session-1"), AskTools.CurrentSession("Session-1", "claude", None));
        Assert.Equal(("claude", "abc"), AskTools.CurrentSession("abc", null, name => name == "CLAUDECODE" ? "1" : null));
        Assert.Equal(("codex", "thread-1"), AskTools.CurrentSession(null, null, name => name == "CODEX_THREAD_ID" ? "THREAD-1" : null));
        Assert.Throws<McpException>(() => AskTools.CurrentSession(null, null, None));
        Assert.Throws<McpException>(() => AskTools.CurrentSession("x", "gemini", None));
    }

    // Protects #1585: the working agreement writes a session as claude:<id>. The prefix names the provider and is not
    // part of the id the native hook knows, even inside a Codex shell where CLAUDECODE is unset.
    [Fact]
    public void AProviderPrefixNamesTheProviderAndIsNotPartOfTheSessionId() {
        string? None(string _) => null;
        const string Claude = "87f043d0-0372-458e-8021-505514a434de";
        Assert.Equal(("claude", Claude), AskTools.CurrentSession("claude:" + Claude, null, None));
        Assert.Equal(("claude", Claude), AskTools.CurrentSession("claude:" + Claude, "claude", None));
        Assert.Equal(("codex", "thread-1"), AskTools.CurrentSession("codex:THREAD-1", null, name => name == "CLAUDECODE" ? "1" : null));
        using var conflict = JsonDocument.Parse(Assert.Throws<McpException>(() => AskTools.CurrentSession("claude:" + Claude, "codex", None)).Message);
        Assert.Equal("session-provider-conflict", conflict.RootElement.GetProperty("error").GetString());
    }

    private static readonly string Here = new('a', 40);
    private static (string?, string?, string?) Checkout() => ("ExampleOrg/LocalRepo", "feature/x", Here);

    // Protects asks about another repository: this checkout's branch and commit must not be attached to it, and an
    // qualified project keeps its owner throughout routing.
    [Fact]
    public void AnotherRepositoryDoesNotBorrowThisCheckoutsBranchOrCommit() {
        Assert.Equal(("ExampleOrg/Widget", AskTools.DefaultBranch, AskTools.Unpinned), AskTools.Source("ExampleOrg/Widget", null, null, null, Checkout));
        Assert.Equal(("SecondOrg/Widget", "main", AskTools.Unpinned), AskTools.Source("https://github.com/SecondOrg/Widget.git", "main", null, null, Checkout));
        Assert.Throws<McpException>(() => AskTools.Source("CanopyX", null, null, "review", Checkout));
        Assert.Throws<McpException>(() => AskTools.Source("bad name", null, null, null, Checkout));
    }

    [Fact]
    public void ThisCheckoutFillsWhatTheCallerLeftOut() {
        Assert.Equal(("ExampleOrg/LocalRepo", "feature/x", Here), AskTools.Source(null, null, null, null, Checkout));
        Assert.Equal(("ExampleOrg/LocalRepo", "feature/x", Here), AskTools.Source("ExampleOrg/LocalRepo.GIT", null, null, "review", Checkout));
        Assert.Equal("tools.git", AskTools.ProjectName("tools.git"));
        Assert.Equal("exampleorg/localrepo", CoordinationProjects.ProjectKey("ExampleOrg/LocalRepo.GIT"));
        Assert.Null(CoordinationProjects.GitHubProject("ExampleOrg/LocalRepo.git.git"));
        Assert.Equal(("ExampleOrg/LocalRepo", "main", Here), AskTools.Source("exampleorg/localrepo", "main", null, null, Checkout));
        Assert.Equal(("LocalRepo", AskTools.DefaultBranch, AskTools.Unpinned), AskTools.Source("LocalRepo", null, null, null, Checkout));
        Assert.Equal(("ExampleOrg/LocalRepo", "main", new string('b', 40)), AskTools.Source("exampleorg/localrepo", "main", new('b', 40), null, Checkout));
        Assert.Equal(("SecondOrg/LocalRepo", AskTools.DefaultBranch, AskTools.Unpinned),
            AskTools.Source("SecondOrg/LocalRepo", null, null, null, Checkout));
        Assert.Throws<McpException>(() => AskTools.Source(null, null, null, null, () => (null, null, null)));
    }

    [Fact]
    public void AnImplicitOriginRequiresAGitHubTransport() {
        Assert.Null(AskTools.OriginProject("ExampleOrg/LocalRepo"));
        Assert.Null(AskTools.OriginProject("https://elsewhere.example/ExampleOrg/LocalRepo.git"));
        Assert.Equal("ExampleOrg/LocalRepo", AskTools.OriginProject("git@github.com:ExampleOrg/LocalRepo.git"));
    }

    // Protects the fallback decision when the Ledger host is off: a connection that never opened must say so, with the
    // id to retry and the configured fallback, instead of "uncertain", which forbids using another route.
    [Fact]
    public async Task AnAskThatCannotConnectIsReportedUnreachableWithTheConfiguredFallback() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var config = Path.Combine(Path.GetTempPath(), "ix-ask-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new {
            endpoint = $"http://127.0.0.1:{port}/", token = new string('t', 32), fallback = "Use the local bridge."
        }));
        try {
            using var client = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(config), LedgerTestLimits.Unhurried);

            var error = await Assert.ThrowsAsync<McpException>(() => AskAsync(new AskTools(client), null));

            using var outcome = JsonDocument.Parse(error.Message);
            Assert.Equal("unreachable", outcome.RootElement.GetProperty("outcome").GetString());
            Assert.False(outcome.RootElement.GetProperty("sent").GetBoolean());
            Assert.Equal("connection-refused", outcome.RootElement.GetProperty("reason").GetString());
            Assert.StartsWith("ask-", outcome.RootElement.GetProperty("id").GetString());
            Assert.Equal("Use the local bridge.", outcome.RootElement.GetProperty("fallback").GetString());

            // A retry may follow an earlier attempt that did arrive, so it must not be offered the fallback.
            var retry = await Assert.ThrowsAsync<McpException>(() => AskAsync(new AskTools(client), "ask-unreachable-1"));
            using var retried = JsonDocument.Parse(retry.Message);
            Assert.Equal("ask-unreachable-1", retried.RootElement.GetProperty("id").GetString());
            Assert.False(retried.RootElement.TryGetProperty("fallback", out _));
            // So may an answer: the Ledger takes an identical one again, but the same answer sent another way would not be.
            var answer = await Assert.ThrowsAsync<McpException>(() => new AskTools(client).Answer("ask-unreachable-1", 1, "yes"));
            using var answered = JsonDocument.Parse(answer.Message);
            Assert.Equal("unreachable", answered.RootElement.GetProperty("outcome").GetString());
            Assert.False(answered.RootElement.TryGetProperty("fallback", out _));
        } finally { File.Delete(config); }
    }

    // The other side of that decision: once the request was written, a dropped connection may still have been taken by
    // the service, so it stays "uncertain" and the caller retries with the id rather than sending the work elsewhere.
    [Fact]
    public async Task AnAskWhoseConnectionDropsAfterSendingStaysUncertain() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(LedgerTestLimits.Hang);
        var server = Task.Run(async () => {
            using var socket = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var stream = socket.GetStream();
            var buffer = new byte[65536];
            var request = "";
            while (!request.Contains("\"task\"", StringComparison.Ordinal)) {
                var count = await stream.ReadAsync(buffer, deadline.Token);
                if (count == 0) break;
                request += System.Text.Encoding.UTF8.GetString(buffer, 0, count);
            }
            socket.Client.LingerState = new LingerOption(true, 0);
            return request;
        });
        using var client = LedgerReadClient.ForCoordination(new($"http://127.0.0.1:{port}/", new string('t', 32)), LedgerTestLimits.Unhurried);

        var error = await Assert.ThrowsAsync<McpException>(() => AskAsync(new AskTools(client), "ask-dropped-1"));

        Assert.Contains("POST /api/coordination/v1/ask ", await server);
        using var outcome = JsonDocument.Parse(error.Message);
        Assert.Equal("uncertain", outcome.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("ask-dropped-1", outcome.RootElement.GetProperty("id").GetString());
    }

    private static Task<IntelligenceX.Ledger.Contracts.CoordinationWork> AskAsync(AskTools tools, string? id) =>
        tools.Ask("probe", machine: "mac", provider: "codex", id: id, project: "OfficeIMO", branch: "master",
            commit: new string('c', 40), sessionId: "session-1", sessionProvider: "claude");
}
