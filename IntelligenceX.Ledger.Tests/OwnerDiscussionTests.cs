using System.Text.Json;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class OwnerDiscussionTests {
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private static readonly DiscussionView Escalation = new("private-id", "org/project", "How should we proceed?",
        new("private-machine", "claude", "private-initiator"), new("other", "codex", "private-peer"),
        new("private-proposal", "private-assignment", "private-task"), OwnerTopics.Revision("one"),
        3, 0, false, false, "needs-owner", Now, Now.AddHours(1), true, InitiatorEvidence: "private-evidence");
    private static readonly WorkReconcileView Empty = new(Now, Now, [], [], [], false);

    [Fact]
    public void OnlyCurrentEscalationsExposeThePublicQuestion() {
        Assert.Null(OwnerDiscussions.Card(Escalation with { State = "open" }, Now));
        Assert.Null(OwnerDiscussions.Card(Escalation, Escalation.ExpiresAtUtc));
        var card = Assert.IsType<OwnerCard>(OwnerDiscussions.Card(Escalation, Now));
        Assert.False(OwnerTopics.ValidId(card.Id));
        Assert.Equal(Escalation.Topic, card.Title);
        Assert.Equal(Escalation.Project, card.Repo);
        Assert.Equal(new[] { "Continue separately", "Pause work" }, card.Answers);
        var view = OwnerProjection.Build(Empty, [], Now, "ORG/project", [], card.Id, [card]);
        Assert.Equal(card, Assert.Single(view.Attention));
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(view, LedgerJson.Options));
        Assert.Empty(OwnerProjection.Build(Empty, [], Now, "org/another", [], discussions: [card]).Attention);
    }

    [Fact]
    public async Task AnswerIsScopedToCurrentDiscussionAndNeverRevivesAClosedQuestion() {
        var directory = LedgerTestPaths.NewDirectory("owner-discussion");
        try {
            using var store = new LedgerStore(Path.Combine(directory, "ledger.sqlite"), new(new()));
            await store.InitializeAsync();
            var card = Assert.IsType<OwnerCard>(OwnerDiscussions.Card(Escalation, Now));
            OwnerCard? live = card;
            Task<OwnerCard?> Send(OwnerReceipt input) =>
                store.RespondAsync(input, null, Now, default, _ => Task.FromResult(live));
            var seen = new OwnerReceipt(card.Id, card.Revision, "displayed", "strip");
            Assert.NotNull(await Send(seen));
            Assert.Null(await store.DiscussionAnswerAsync(Escalation.Id, card.Revision, default));
            var answer = seen with { Action = "answer", Answer = "Pause work" };
            await Assert.ThrowsAsync<ArgumentException>(() => Send(answer with { Answer = "Accept" }));
            Assert.NotNull(await Send(answer));
            Assert.Equal("Pause work", await store.DiscussionAnswerAsync(Escalation.Id, card.Revision, default));
            Assert.Null(await store.DiscussionAnswerAsync("another", card.Revision, default));
            Assert.Null(await store.DiscussionAnswerAsync(Escalation.Id, "stale", default));
            var saved = await store.OwnerCardsAsync(default);
            Assert.Equal("answered", Assert.Single(OwnerProjection.Build(Empty, saved, Now, null, [], discussions: [card]).Attention).Receipt);
            Assert.Empty(OwnerProjection.Build(Empty, saved, Now, null, []).Attention);
            var next = card with { Revision = OwnerTopics.Revision("two") };
            Assert.Null(Assert.Single(OwnerProjection.Build(Empty, saved, Now, null, [], discussions: [next]).Attention).Receipt);
            await store.WriterGate.WaitAsync();
            Task<OwnerCard?> pending;
            try {
                pending = Send(answer);
                live = next;
            } finally { store.WriterGate.Release(); }
            Assert.Null(await pending);
            Assert.NotNull(await Send(seen with { Revision = next.Revision }));
            live = null;
            Assert.Null(await Send(answer with { Revision = next.Revision }));
            Assert.Null(await store.RespondAsync(answer with { Revision = next.Revision }, null, Now, default));
        } finally {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
