using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Mcp;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class DiscussionProofTests {
    private const string Session = "65d413ba-e53c-4e88-9a98-81ae2900a6fc";

    [Fact]
    public void EveryIntentFieldIsBoundAcrossWireRoundTrip() {
        var peer = new DiscussionParty("mini", "claude", Guid.NewGuid().ToString());
        var terms = new DiscussionTerms("合作", "one", "two", "dependency", "source");
        var command = new DiscussionCommand("start", "a", "codex", Session, DateTimeOffset.UtcNow, "op", "revision",
            "project", "topic", peer, terms, true, "evidence");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var proof = DiscussionProof.Create(command, key);
        var contract = LedgerReadJson.Default.DiscussionCommand;
        var signed = JsonSerializer.Deserialize(JsonSerializer.Serialize(command with { Proof = proof }, contract), contract)!;
        Assert.True(signed.Proof!.Verify(signed));
        DiscussionCommand[] changes = [
            signed with { Action = "accept" }, signed with { Id = "b" }, signed with { SenderProvider = "claude" },
            signed with { SenderSessionId = peer.SessionId }, signed with { SentAtUtc = signed.SentAtUtc.AddTicks(1) },
            signed with { OperationId = "op2" }, signed with { Revision = null }, signed with { Project = null },
            signed with { Topic = "other" }, signed with { Peer = peer with { Machine = "studio" } },
            signed with { Terms = terms with { PeerTask = "one" } }, signed with { Notify = false }, signed with { Evidence = "" }
        ];
        Assert.All(changes, change => Assert.False(proof.Verify(change)));
        Assert.False((proof with { PublicKey = new string('!', 124) }).Verify(signed));
        Assert.False((proof with { Signature = new string('!', 88) }).Verify(signed));
        Assert.False((proof with { Signature = null! }).Verify(signed));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False((proof with { PublicKey = DiscussionProof.Create(command, other).PublicKey }).Verify(signed));
    }

    [Fact]
    public void OnlyOneNativeUuidIsAcceptedAndAnArgumentCannotOverrideIt() {
        Assert.Equal(("codex", Session), DiscussionSigner.ParseIdentity(Session.ToUpperInvariant(), null));
        Assert.Equal(("claude", Session), DiscussionSigner.ParseIdentity(null, Session));
        Assert.Throws<InvalidOperationException>(() => DiscussionSigner.ParseIdentity(null, null));
        Assert.Throws<InvalidOperationException>(() => DiscussionSigner.ParseIdentity(Session, Session));
        Assert.Throws<InvalidOperationException>(() => DiscussionSigner.ParseIdentity(null, "../" + Session));
        Assert.Throws<InvalidOperationException>(() => DiscussionSigner.ParseIdentity(Guid.Empty.ToString(), null));
        var signer = new DiscussionSigner("settings.json");
        var command = new DiscussionCommand("accept", "a", "override", Session, DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() => signer.Sign(command));
    }

    [Fact]
    public void ClearedClaudeSessionCannotUseTheExistingSigner() {
        var profile = Directory.CreateTempSubdirectory();
        try {
            var registrations = Directory.CreateDirectory(Path.Combine(profile.FullName, "sessions"));
            var path = Path.Combine(registrations.FullName, $"{Environment.ProcessId}.json");
            void Write(string id) => File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(
                new { pid = Environment.ProcessId, sessionId = id }));
            var registration = new ClaudeSessionRegistration();
            Assert.Throws<InvalidOperationException>(() => registration.Verify(profile.FullName, Session));
            Write(Session);
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
            Assert.Throws<InvalidOperationException>(() => registration.Verify(profile.FullName, Session));
            Write(Session);
            registration.Verify(profile.FullName, Session);
            var duplicate = Path.Combine(registrations.FullName, $"0{Environment.ProcessId}.json");
            File.Copy(path, duplicate);
            Assert.Throws<InvalidOperationException>(() => registration.Verify(profile.FullName, Session));
            File.Delete(duplicate);
            Write(Guid.NewGuid().ToString("D"));
            Assert.Throws<InvalidOperationException>(() => registration.Verify(profile.FullName, Session));
            File.Delete(path);
            Assert.Throws<InvalidOperationException>(() => registration.Verify(profile.FullName, Session));
        } finally { profile.Delete(true); }
    }

    [Fact]
    public void KeysPersistSeparatelyAndUnsafeOrDamagedFilesAreNeverReplaced() {
        var directory = Directory.CreateTempSubdirectory();
        try {
            var root = Path.Combine(directory.FullName, "discussion-keys");
            var id = Guid.Parse(Session);
            using var first = DiscussionKeyStore.Open(root, "codex", id);
            var path = Assert.Single(Directory.GetFiles(root));
            using var second = DiscussionKeyStore.Open(root, "codex", id);
            using var peer = DiscussionKeyStore.Open(root, "claude", id);
            using var other = DiscussionKeyStore.Open(root, "codex", Guid.NewGuid());
            Assert.Equal(first.ExportSubjectPublicKeyInfo(), second.ExportSubjectPublicKeyInfo());
            Assert.NotEqual(first.ExportSubjectPublicKeyInfo(), peer.ExportSubjectPublicKeyInfo());
            Assert.NotEqual(first.ExportSubjectPublicKeyInfo(), other.ExportSubjectPublicKeyInfo());
            if (!OperatingSystem.IsWindows()) {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert.Equal(mode, File.GetUnixFileMode(path));
                Assert.Equal(mode | UnixFileMode.UserExecute, File.GetUnixFileMode(root));
                File.SetUnixFileMode(path, mode | UnixFileMode.GroupRead);
                Assert.Throws<UnauthorizedAccessException>(() => DiscussionKeyStore.Open(root, "codex", id));
                File.SetUnixFileMode(path, mode);
                var alias = Path.Combine(directory.FullName, "alias");
                Directory.CreateSymbolicLink(alias, root);
                Assert.Throws<UnauthorizedAccessException>(() => DiscussionKeyStore.Open(alias, "codex", id));
            }
            File.WriteAllBytes(path, []);
            Assert.Throws<CryptographicException>(() => DiscussionKeyStore.Open(root, "codex", id));
            Assert.Empty(File.ReadAllBytes(path));
        } finally { directory.Delete(recursive: true); }
    }
}
