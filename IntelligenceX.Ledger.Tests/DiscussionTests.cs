using System.Security.Cryptography;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class DiscussionTests {
    private const string A = "52978311-3d2e-4fcb-8a12-a4ba5ed31551";
    private const string B = "224949cf-f9b9-4bad-abc5-bbab1e3ad725";
    private static DiscussionTerms Terms(string text) => new(text, "Implement", "Verify", "Contract", "sample@abc");
    private static readonly string MacHost = new('h', 32);
    private static readonly string PcHost = new('z', 32);
    private static DiscussionCommand Sign(DiscussionCommand c, ECDsa key) =>
        c with { Proof = DiscussionProof.Create(c, key).Attest(c.SenderSessionId == A ? PcHost : MacHost, c) };
    private static CoordinationPrincipal[] Hosts() =>
        [new("pc-host", "host", PcHost, ["sample"], "pc"), new("mac-host", "host", MacHost, ["sample"], "mac")];

    [Theory]
    [InlineData("codex", "codex")]
    [InlineData("codex", "claude")]
    [InlineData("claude", "codex")]
    [InlineData("claude", "claude")]
    public async Task AgreementAndCompletionRequireBothParticipants(string first, string second) {
        var pcToken = new string('p', 32);
        var macToken = new string('m', 32);
        var hostToken = new string('h', 32);
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = Policy(),
            Principals = [new("pc-client", "client", pcToken, ["sample"], "pc"),
                new("mac-client", "client", macToken, ["sample"], "mac"),
                .. Hosts()]
        }, async (endpoint, _, token) => {
            using var pc = LedgerReadClient.ForCoordination(new(endpoint, pcToken), LedgerTestLimits.Unhurried);
            using var mac = LedgerReadClient.ForCoordination(new(endpoint, macToken), LedgerTestLimits.Unhurried);
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
            using var a = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var b = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Task<DiscussionResult> Send(DiscussionCommand cmd) => cmd.SenderSessionId == A ?
                pc.DiscussAsync(Sign(cmd, a), token) : mac.DiscussAsync(Sign(cmd, b), token);
            var now = DateTimeOffset.UtcNow;
            var start = new DiscussionCommand("start", "api", first, A, now, "one", Project: "sample",
                Topic: "API design", Peer: new("mac", second, B), Terms: Terms("proposal"));
            var opened = Assert.Single((await Send(start)).Items);
            Assert.Equal("open", opened.State);
            Assert.True(opened.InitiatorAccepted);
            Assert.False(opened.PeerAccepted);
            Assert.Null(opened.Delivery);
            Assert.Equal(second == "codex", (await host.CodexArchiveGuardAsync(Guid.Parse(B), token)).Pending);
            Assert.Empty((await host.ThreadMessagesAsync(0, token)).Items);
            Assert.Equal(opened, Assert.Single((await Send(start with { SentAtUtc = DateTimeOffset.UtcNow })).Items));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => Send(start with { Topic = "changed" }));
            var inbox = new DiscussionCommand("inbox", "", second, B, now);
            Assert.Equal(opened, Assert.Single((await Send(inbox)).Items));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => pc.DiscussAsync(Sign(inbox, b), token));
            using var outsider = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => mac.DiscussAsync(Sign(inbox, outsider), token));
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                mac.DiscussAsync(inbox with { Proof = DiscussionProof.Create(inbox, b) }, token));
            var counter = new DiscussionCommand("counter", "api", second, B, now, "two", opened.Revision, Terms: Terms("revision"));
            var revised = Assert.Single((await Send(counter)).Items);
            Assert.False(revised.InitiatorAccepted);
            Assert.True(revised.PeerAccepted);
            Assert.Equal(2, revised.Round);
            Assert.Equal(revised, Assert.Single((await Send(counter)).Items));
            var accept = new DiscussionCommand("accept", "api", first, A, now, "three", opened.Revision);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => Send(accept));
            accept = accept with { Revision = revised.Revision };
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => pc.DiscussAsync(Sign(accept, b), token));
            var agreed = Assert.Single((await Send(accept)).Items);
            Assert.Equal("agreed", agreed.State);
            Assert.True(agreed.InitiatorAccepted && agreed.PeerAccepted);
            var complete = new DiscussionCommand("complete", "api", first, A, now, "four", agreed.Revision, Evidence: "build passed");
            var partial = Assert.Single((await Send(complete)).Items);
            Assert.Equal("agreed", partial.State);
            await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() =>
                Send(complete with { OperationId = "again", Revision = partial.Revision }));
            var done = Assert.Single((await Send(new("complete", "api", second, B, now, "five", partial.Revision, Evidence: "tests passed"))).Items);
            Assert.Equal("completed", done.State);
            Assert.False((await host.CodexArchiveGuardAsync(Guid.Parse(B), token)).Pending);
            Assert.Empty((await Send(inbox)).Items);
            Assert.Equal(done, Assert.Single((await Send(inbox with { Action = "read", Id = "api" })).Items));
        });
    }

    private static CoordinationPolicy Policy() =>
        new(1, [new("pc", 1, 1, 4, 4096, ["reservation"]), new("mac", 1, 1, 4, 4096, ["reservation"])]);

    [Fact]
    public void PassiveInboxHasAStableContinuationAndRequiresProjectResolution() {
        var now = DateTimeOffset.UtcNow;
        using var a = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var b = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var state = new CoordinationState { Policy = Policy() };
        var client = new CoordinationPrincipal("client", "client", "", ["sample", "org/sample"], "pc") { RepositoryCatalogAvailable = false };
        var peer = client with { MachineId = "mac" };
        var engine = new CoordinationEngine(state, now, Hosts()) { RepositoryCatalogAvailable = false };
        var start = new DiscussionCommand("start", "topic", "codex", A, now, "open", Project: "org/sample",
            Topic: "Design", Peer: new("mac", "claude", B), Terms: Terms("proposal"));
        Assert.Throws<CoordinationConflictException>(() => engine.Discuss(Sign(start, a), client));
        for (int i = 0; i < 13; i++)
            engine.Discuss(Sign(start with { Id = $"a-{i:D2}", Topic = $"Topic {i}", Project = "sample" }, a), client);
        var inbox = new DiscussionCommand("inbox", "", "claude", B, now);
        var page = engine.Discuss(Sign(inbox, b), peer);
        Assert.True(page.Truncated);
        Assert.Equal("a-11", page.Next);
        var last = engine.Discuss(Sign(inbox with { After = page.Next }, b), peer);
        Assert.Equal("a-12", Assert.Single(last.Items).Id);
        Assert.False(last.Truncated);
        Assert.Null(last.Next);
        Assert.Empty(state.ThreadMessages);
    }

    [Fact]
    public void NotificationsStopAtThreeAndCannotApproveTerms() {
        var now = DateTimeOffset.UtcNow;
        using var a = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var b = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var state = new CoordinationState { Policy = Policy() };
        var engine = new CoordinationEngine(state, now, Hosts());
        DiscussionView Send(DiscussionCommand c) => Assert.Single(engine.Discuss(Sign(c, c.SenderSessionId == A ? a : b),
            c.SenderSessionId == A ? new("pc-client", "client", "", ["sample"], "pc") :
            new("mac-client", "client", "", ["sample"], "mac")).Items);
        var start = new DiscussionCommand("start", "design", "codex", A, now, "open", Project: "sample",
            Topic: "Design", Peer: new("mac", "claude", B), Terms: Terms("private"), Notify: true);
        var first = Send(start);
        var message = Assert.Single(state.ThreadMessages.Values);
        Assert.DoesNotContain("private", message.Prompt);
        Assert.Equal("accepted", first.Delivery);
        Assert.False(first.PeerAccepted);
        var second = Send(new("counter", "design", "claude", B, now, "two", first.Revision, Terms: Terms("two")));
        Assert.Equal("cancelled", state.ThreadMessages[message.Id].State);
        var third = Send(new("counter", "design", "codex", A, now, "three", second.Revision, Terms: Terms("three")));
        var stop = Send(new("counter", "design", "claude", B, now, "four", third.Revision, Terms: Terms("four")));
        Assert.Equal("needs-owner", stop.State);
        Assert.Equal(3, stop.Round);
        Assert.Equal(3, state.ThreadMessages.Count);
        Assert.All(state.ThreadMessages.Values, m => Assert.Equal("cancelled", m.State));
        engine = new CoordinationEngine(state, stop.ExpiresAtUtc, Hosts());
        Assert.Equal("expired", Send(new("read", "design", "codex", A, stop.ExpiresAtUtc)).State);
    }
}
