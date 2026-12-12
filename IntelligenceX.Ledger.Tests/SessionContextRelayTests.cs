using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class SessionContextRelayTests {
    private const string Machine = "synthetic-machine";
    private static readonly SessionContextQuery Query = new(Machine, "codex", Guid.NewGuid().ToString("D"), "recent");

    [Fact]
    public async Task SingleUseRendezvousRejectsCrossMachineWrongRoleAndLateResults() {
        var relay = new SessionContextRelay([Machine, "other"]);
        using var cancel = new CancellationTokenSource();
        var request = relay.ReadAsync(Query, cancel.Token);
        Assert.Equal("busy", (await relay.ReadAsync(Query, default)).State);
        var job = Assert.IsType<SessionContextJob>(await relay.TakeAsync(Machine, default));
        Assert.Null(await relay.TakeAsync(Machine, default));
        SessionContextReply response = new(job.Id, new("ok", [new("assistant", "brief")]));
        Assert.False(relay.Complete("other", response));
        Assert.False(relay.Complete(Machine, new(job.Id, new("ok", [new("user", "hidden")]))));
        Assert.False(relay.Complete(Machine, new(job.Id, new("ok", [new("assistant", new string('a', 6001))]))));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        var fresh = relay.ReadAsync(Query, default);
        var next = Assert.IsType<SessionContextJob>(await relay.TakeAsync(Machine, default));
        Assert.False(relay.Complete(Machine, response));
        Assert.True(relay.Complete(Machine, response with { Id = next.Id }));
        Assert.Equal("brief", Assert.Single((await fresh).Entries).Text);
        Assert.False(relay.Complete(Machine, response with { Id = next.Id }));
    }

    [Fact]
    public async Task OfflineOrDisabledSourcesCannotImplyAnEmptyTranscript() {
        var relay = new SessionContextRelay([Machine], TimeSpan.FromMilliseconds(20));
        Assert.Equal("source-timeout", (await relay.ReadAsync(Query, default)).State);
        Assert.Equal("not-enrolled", (await relay.ReadAsync(Query with { Machine = "unknown" }, default)).State);
        Assert.False((Query with { Machine = ".." }).Valid());
        Assert.False((Query with { Mode = "plan", IncludeUser = true }).Valid());
        Assert.False((Query with { SessionId = "../x" }).Valid());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CoordinationPrincipalsCannotReuseContextCredentials(bool source) {
        var path = Path.GetTempFileName();
        try {
            var key = new string('x', 40);
            var settings = new LedgerSettings {
                DataDirectory = Path.GetTempPath(), ReadToken = new('r', 40), WriteToken = new('w', 40),
                ContextToken = new('c', 40), ContextSources = new() { [Machine] = new('s', 40) }
            };
            File.WriteAllText(path, JsonSerializer.Serialize(new CoordinationConfiguration {
                InitialPolicy = new(1, [new("machine", 1, 1, 4, 4096, ["test"])]),
                Principals = [new("host", "host", key, ["sample"], "machine")]
            }, LedgerJson.Options));
            Assert.Single(CoordinationEndpoints.Load(path, settings).Principals);
            var collision = source ? settings with { ContextSources = new() { [Machine] = key } } : settings with { ContextToken = key };
            Assert.Throws<InvalidDataException>(() => CoordinationEndpoints.Load(path, collision));
        } finally { File.Delete(path); }
    }

    [Fact]
    public async Task ContextHasDedicatedOperatorAndSourceRoles() {
        var source = new string('s', 40);
        var op = new string('c', 40);
        var owner = new string('o', 40);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("machine", 1, 1, 4, 4096, ["test"])]),
            Principals = [new("host", "host", new string('h', 32), ["sample"], "machine")]
        }, async (endpoint, settings, token) => {
            using var client = new HttpClient { BaseAddress = new Uri(endpoint + "api/ledger/v1/") };
            async Task<HttpResponseMessage> Post(string key, string path, object payload) {
                using var request = new HttpRequestMessage(HttpMethod.Post, "session-context" + path);
                request.Headers.Authorization = new("Bearer", key);
                request.Content = JsonContent.Create(payload);
                return await client.SendAsync(request, token);
            }
            foreach (var key in new[] { settings.ReadToken, settings.WriteToken, owner, source })
                Assert.Equal(HttpStatusCode.Unauthorized, (await Post(key, "", Query)).StatusCode);
            foreach (var key in new[] { settings.ReadToken, settings.WriteToken, owner, op })
                Assert.Equal(HttpStatusCode.Unauthorized, (await Post(key, "/" + Machine + "/take", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post(source, "/other/take", new { })).StatusCode);
            var pending = Post(op, "", Query);
            using var taken = await Post(source, "/" + Machine + "/take", new { });
            var job = await taken.Content.ReadFromJsonAsync<SessionContextJob>(token);
            Assert.Equal(Query, job!.Query);
            using var response = await Post(source, "/" + Machine + "/reply",
                new SessionContextReply(job.Id, new("ok", [new("assistant", "visible")])));
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            using var answer = await pending;
            Assert.True(answer.Headers.CacheControl?.NoStore);
            var result = await answer.Content.ReadFromJsonAsync<SessionContextResult>(token);
            Assert.Equal("visible", Assert.Single(result!.Entries).Text);
        }, prepare: s => File.WriteAllText(Path.Combine(s.DataDirectory, "settings.json"),
            JsonSerializer.Serialize(s with { ContextToken = op, ContextSources = new() { [Machine] = source }, OwnerToken = owner }, LedgerJson.Options)));
    }
}
