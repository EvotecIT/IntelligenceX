using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Hosting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class PullRequestFeedbackTests {
    private static PullRequestReadiness Snapshot(params FeedbackItem[] feedback) => new() {
        Repo = "example/repo", Pr = 7, HeadSha = new('a', 40), RecheckedAfterObservedHead = true,
        Feedback = feedback, UnresolvedThreads = feedback.Length, UnresolvedThreadIds = feedback.Select(i => i.Id).ToArray()
    };

    [Fact]
    public void PaginationRejectsDriftAndDeltaIncludesChangedRepliesAndRemovedThreads() {
        var pages = new PullRequestFeedback();
        var initial = Snapshot(Enumerable.Range(1, 7).Select(i =>
            new FeedbackItem(i.ToString(), "file", "opening", false, 1, "", false, "v" + i)).ToArray());
        var first = pages.Read(initial, null, null, 0);
        Assert.True(first.Reset);
        Assert.Equal(5, first.NextOffset);
        var second = pages.Read(initial, null, first.Revision, 5);
        Assert.Equal(["6", "7"], second.Items.Select(i => i.Id).ToArray());
        Assert.Null(second.NextOffset);
        var changed = initial.Feedback[0] with { Latest = "reply", Comments = 2, Version = "edited" };
        var next = Snapshot([changed, .. initial.Feedback[1..^1]]);
        Assert.Equal("restart", pages.Read(next, null, first.Revision, 5).State);
        var delta = pages.Read(next, first.Revision, null, 0);
        Assert.False(delta.Reset);
        Assert.Equal(changed, Assert.Single(delta.Items));
        Assert.Equal("7", Assert.Single(delta.Removed));
        Assert.Empty(pages.Read(next, delta.Revision, null, 0).Items);
        Assert.Equal("incomplete", pages.Read(next with { RecheckedAfterObservedHead = false }, first.Revision, null, 0).State);
        Assert.Equal("baseline-expired", new PullRequestFeedback().Read(next, first.Revision, null, 0).State);
    }
}
