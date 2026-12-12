using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Catalog;
using IntelligenceX.Ledger.Contracts;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class TopicCloseoutTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("ix-topic-").FullName;
    private static readonly DateTimeOffset Updated = new(2026, 11, 12, 8, 0, 0, TimeSpan.Zero);
    private string PlanFile => Path.Combine(_root, "plan.json");
    private readonly TopicCloseoutPlan _plan;
    private readonly TopicJob _job;

    public TopicCloseoutTests() {
        var proof = Path.Combine(_root, "proof.log");
        File.WriteAllText(proof, "verified");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(proof)));
        _plan = new("topic:documentation", "sample/repo", 7, "I_id", Updated, "operator", "approved scope", "reviewer",
            DateTimeOffset.UtcNow.AddMinutes(15), [new("renders correctly", proof, hash, true)],
            new("project", "item", "field", "active", "done", Updated));
        File.WriteAllText(PlanFile, JsonSerializer.Serialize(_plan, LedgerJson.Options));
        _job = new(Path.Combine(_root, "agent.json"), PlanFile, TopicCloseoutPlan.Read(PlanFile).Digest);
    }

    private sealed class Remote : ITopicRemote {
        internal readonly List<string> Calls = [];
        internal TopicSnapshot Snapshot = new(false, Updated, false, "same", new(0, null));
        internal int ReadFailures;
        internal Action<string>? AfterSend;
        public Task<TopicSnapshot> InspectAsync(CancellationToken stop) {
            Calls.Add("read");
            if (ReadFailures-- > 0) throw new IOException();
            return Task.FromResult(Snapshot);
        }
        public Task<TopicCloseProof?> SendAsync(string action, CancellationToken stop) {
            Calls.Add(action);
            Snapshot = action == "issue" ? new(true, Updated.AddMinutes(1), false, "same", new(1, "closed")) : Snapshot with { BoardDone = true };
            AfterSend?.Invoke(action);
            return Task.FromResult<TopicCloseProof?>(action == "issue" ? new(Snapshot.IssueUpdatedAtUtc, Snapshot.Transition) : null);
        }
    }

    private Task<TopicReceipt> Run(Remote remote, bool enqueue = false, bool background = false) =>
        TopicCloseoutQueue.ProcessAsync(_root, _job, enqueue, background, default, remote);

    [Fact]
    public async Task RestartReadsOnlyOriginalConfigurationAndFinishesExactlyOnce() {
        var remote = new Remote();
        await Run(remote, enqueue: true);
        File.WriteAllText(Path.Combine(_root, "broken.job"), "{");
        await TopicCloseoutQueue.SweepAsync(_root, _job.Config + ".other", default, remote);
        Assert.Empty(remote.Calls);
        await TopicCloseoutQueue.SweepAsync(_root, _job.Config, default, remote);
        await TopicCloseoutQueue.SweepAsync(_root, _job.Config, default, remote);
        Assert.Equal(["read", "issue", "read", "board", "read"], remote.Calls);
        var receipt = JsonSerializer.Deserialize<TopicReceipt>(
            File.ReadAllText(Path.Combine(_root, _job.Digest + ".json")), LedgerJson.Options)!;
        Assert.Equal("complete", receipt.State);
        Assert.NotNull(receipt.CompletedAtUtc);
    }

    [Fact]
    public async Task TransientReadFailuresStopAfterThreeRetries() {
        var remote = new Remote { ReadFailures = 4 };
        await Run(remote, enqueue: true);
        var file = Path.Combine(_root, _job.Digest + ".json");
        for (var i = 1; i <= 3; i++) {
            var retry = await Run(remote, background: true);
            Assert.Equal(i, retry.Retries);
            Assert.Equal("retry", retry.State);
            File.WriteAllText(file, JsonSerializer.Serialize(retry with { RetryAtUtc = Updated }, LedgerJson.Options));
        }
        Assert.Equal("held", (await Run(remote, background: true)).State);
        Assert.Equal(["read", "read", "read", "read"], remote.Calls);
    }

    [Fact]
    public async Task ReconcileAfterInterruptedIssueCloseDoesNotSendAgain() {
        var remote = new Remote();
        remote.AfterSend = _ => remote.ReadFailures = 1;
        Assert.Equal("queued", (await Run(remote, enqueue: true)).State);
        Assert.Empty(remote.Calls);
        var failed = await Run(remote, background: true);
        Assert.Equal("retry", failed.State);
        Assert.Equal("issue", failed.Pending);
        Assert.Equal(1, failed.Retries);
        Assert.Equal(failed, await Run(remote, background: true));
        remote.AfterSend = null;
        var done = await Run(remote);
        Assert.Equal("complete", done.State);
        Assert.Equal(Updated.AddMinutes(1), done.ClosedRevisionUtc);
        Assert.NotNull(done.BoardVerifiedAtUtc);
        Assert.Null(done.Pending);
        Assert.Equal(done, await Run(remote));
        Assert.Empty(Directory.GetFiles(_root, "*.job"));
        Assert.Equal(["read", "issue", "read", "read", "board", "read"], remote.Calls);
    }

    [Fact]
    public async Task LostMutationResponseCannotAdoptAnotherClose() {
        var remote = new Remote { AfterSend = _ => throw new IOException() };
        Assert.Equal("issue", (await Run(remote)).Pending);
        remote.AfterSend = null;
        Assert.Equal("unconfirmed-issue", (await Run(remote)).Reason);
        Assert.Equal(["read", "issue", "read"], remote.Calls);
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("board")]
    public async Task LastLocalRefusalRestoresReceiptAndPermitsSameDigestRetry(string target) {
        var remote = new Remote();
        var saved = new TopicReceipt(_job.Digest, _plan.TopicId);
        var paused = true;
        var operation = new TopicCloseout(_plan, remote, next => saved = next, () => {
            if (paused && saved.Pending == target) throw new TopicHold("paused");
        }, TimeProvider.System);
        Assert.Equal("paused", (await Assert.ThrowsAsync<TopicHold>(() => operation.ApplyAsync(saved, default))).Message);
        Assert.Null(saved.Pending);
        Assert.Equal(target == "issue" ? "queued" : "issue-verified", saved.State);
        Assert.DoesNotContain(target, remote.Calls);
        paused = false;
        Assert.Equal("complete", (await operation.ApplyAsync(saved, default)).State);
        Assert.Equal(["issue", "board"], remote.Calls.Where(c => c != "read"));
    }

    [Fact]
    public async Task ReopenAndRecloseAtSameTimestampAfterInterruptedReadbackInvalidatesProof() {
        var remote = new Remote();
        remote.AfterSend = _ => remote.ReadFailures = 1;
        Assert.Equal("closed", (await Run(remote)).ClosedTransition!.EventId);
        remote.Snapshot = remote.Snapshot with { Transition = new(3, "different") };
        Assert.Equal("issue-changed", (await Run(remote)).Reason);
        Assert.Equal(["read", "issue", "read", "read"], remote.Calls);
    }

    [Fact]
    public async Task ExtraCloseTransitionsBeforeMutationResponseAreAmbiguous() {
        var remote = new Remote();
        remote.AfterSend = _ => remote.Snapshot = remote.Snapshot with { Transition = new(3, "different") };
        Assert.Equal("unconfirmed-issue", (await Run(remote)).Reason);
        Assert.Equal(["read", "issue"], remote.Calls);
    }

    [Fact]
    public async Task AutoCompletedBoardDoesNotNeedASecondWrite() {
        var remote = new Remote();
        remote.AfterSend = _ => remote.Snapshot = remote.Snapshot with { BoardDone = true };
        Assert.Equal("complete", (await Run(remote)).State);
        Assert.Equal(["read", "issue", "read"], remote.Calls);
    }

    [Fact]
    public async Task UnconfirmedBoardNeverBlindlyReplaysAndResumeRechecksClosedIssue() {
        var remote = new Remote();
        remote.AfterSend = action => {
            if (action == "board") remote.Snapshot = remote.Snapshot with { BoardDone = false };
        };
        Assert.Equal("unconfirmed-board", (await Run(remote)).Reason);
        Assert.Equal("unconfirmed-board", (await Run(remote)).Reason);
        remote.Snapshot = remote.Snapshot with { IssueUpdatedAtUtc = Updated.AddHours(1) };
        Assert.Equal("issue-changed", (await Run(remote)).Reason);
        remote.Snapshot = new(false, Updated, false, "same", new(2, "reopen"));
        Assert.Equal("issue-changed", (await Run(remote)).Reason);
        Assert.Equal(["issue", "board"], remote.Calls.Where(c => c != "read"));
    }

    [Fact]
    public async Task PausedAfterIssueDoesNotSendBoardOrAutomaticallyResume() {
        var remote = new Remote { AfterSend = _ => File.WriteAllText(PlanFile + ".pause", "") };
        await Run(remote, enqueue: true);
        Assert.Equal("held", (await Run(remote, background: true)).State);
        File.Delete(PlanFile + ".pause");
        Assert.Empty(Directory.GetFiles(_root, "*.job"));
        Assert.Equal(["read", "issue", "read"], remote.Calls);
        remote.AfterSend = null;
        await Run(remote, enqueue: true);
        Assert.Equal("complete", (await Run(remote, background: true)).State);
        Assert.Equal(["read", "issue", "read", "read", "board", "read"], remote.Calls);
    }

    [Fact]
    public async Task EmptyOrChangedProofAndChangedPlanBlockEvenEnrolledJob() {
        var remote = new Remote();
        await Run(remote, enqueue: true);
        File.WriteAllText(_plan.Acceptance[0].Artifact, "");
        Assert.Equal("evidence-mismatch", (await Run(remote, background: true)).Reason);
        File.WriteAllText(_plan.Acceptance[0].Artifact, "tampered");
        Assert.Equal("evidence-mismatch", (await Run(remote)).Reason);
        File.AppendAllText(PlanFile, " ");
        Assert.Equal("plan-changed", (await Run(remote)).Reason);
        Assert.Empty(remote.Calls);
    }

    [Fact]
    public async Task ANewerIssueBlocksBothWrites() {
        var remote = new Remote { Snapshot = new(false, Updated.AddSeconds(1), false, "same", new(0, null)) };
        Assert.Equal("issue-changed", (await Run(remote)).Reason);
        Assert.Equal(["read"], remote.Calls);
    }

    [Fact]
    public async Task ChangedDiscussionDuringClosePreventsBoardWrite() {
        var remote = new Remote();
        remote.AfterSend = _ => remote.Snapshot = remote.Snapshot with { Discussion = "new comment" };
        Assert.Equal("discussion-changed", (await Run(remote)).Reason);
        Assert.Equal(["read", "issue", "read"], remote.Calls);
    }

    [Fact]
    public async Task ExistingCompletedIssueOnlyUpdatesLinkedBoard() {
        var remote = new Remote { Snapshot = new(true, Updated, false, "same", new(1, "closed")) };
        Assert.Equal("complete", (await Run(remote)).State);
        Assert.Equal(["read", "board", "read"], remote.Calls);
    }

    [Fact]
    public async Task StaleOrRemovedQueueEntryCannotRun() {
        var remote = new Remote();
        await Run(remote, enqueue: true);
        File.Delete(Path.Combine(_root, _job.Digest + ".job"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Run(remote, background: true));
        Assert.Empty(remote.Calls);
    }

    [Fact]
    public async Task CliRejectsAnUnapprovedDigestBeforeLoadingCredentials() {
        var exit = await TopicCloseoutCommand.RunAsync([PlanFile, "--apply", new string('0', 64), "--enqueue"]);
        Assert.Equal(2, exit);
    }

    [Fact]
    public void AcceptanceIsMandatory() {
        Assert.Throws<TopicHold>(() => (_plan with { Acceptance = [] }).Validate());
        Assert.Throws<TopicHold>(() => (_plan with { Acceptance = [_plan.Acceptance[0] with { Accepted = false }] }).Validate());
        Assert.Throws<TopicHold>(() => (_plan with { Authority = "" }).Validate());
        Assert.Throws<TopicHold>(() => (_plan with { Reviewer = "" }).Validate());
        Assert.Throws<TopicHold>(() => (_plan with { IssueId = " " }).Validate());
        Assert.Throws<TopicHold>(() => (_plan with { Repo = "a/b/c" }).Validate());
    }

    [Fact]
    public void BoardMustReferToTheReviewedIssueAndTheRealDoneOption() {
        TopicSnapshot Read(string owner = "operator", string content = "I_id", string option = "Done",
            string state = "OPEN", string? stateReason = null, bool archived = false, string selected = "active") =>
            TopicGitHub.Parse(_plan, JsonSerializer.SerializeToElement(new {
                viewer = new { login = owner },
                repository = new {
                    nameWithOwner = _plan.Repo,
                    issue = new { number = 7, id = "I_id", state, stateReason, updatedAt = Updated,
                        title = "title", lastEditedAt = Updated, timelineItems = new { totalCount = state == "CLOSED" ? 1 : 0,
                            nodes = state == "CLOSED" ? new[] { new { __typename = "ClosedEvent", id = "closed" } } : [] } }
                },
                node = new {
                    isArchived = archived, id = "item", updatedAt = Updated, project = new { id = "project" }, content = new { id = content },
                    fieldValueByName = new { optionId = selected, field = new { id = "field", options = new[] { new { id = "done", name = option } } } }
                }
            }));
        Assert.False(Read().Completed);
        Assert.True(Read(state: "CLOSED", stateReason: "COMPLETED", selected: "done").BoardDone);
        Assert.Throws<TopicHold>(() => Read(owner: "other"));
        Assert.Throws<TopicHold>(() => Read(content: "I_different"));
        Assert.Throws<TopicHold>(() => Read(option: "Planned"));
        Assert.Throws<TopicHold>(() => Read(archived: true));
        Assert.Throws<TopicHold>(() => Read(selected: "waiting"));
        Assert.Throws<TopicHold>(() => Read(state: "CLOSED", stateReason: "NOT_PLANNED"));
    }

    private Task<TopicSnapshot> Discussion(DateTimeOffset firstEdit, string lastId = "second", int total = 2,
        bool more = false, int changed = 0) =>
        TopicGitHub.InspectPagesAsync(_plan with { Board = null }, cursor => {
            var first = cursor is null;
            var data = JsonSerializer.SerializeToElement(new {
                viewer = new { login = "operator" },
                repository = new { nameWithOwner = _plan.Repo,
                    issue = new {
                        number = 7, id = "I_id", state = "OPEN", updatedAt = Updated.AddSeconds(first ? 0 : changed),
                        title = "title", lastEditedAt = Updated,
                        timelineItems = new { totalCount = 0, nodes = Array.Empty<object>() },
                        comments = new {
                            totalCount = total, pageInfo = new { hasNextPage = first || more, endCursor = "next" },
                            nodes = new[] { new { id = first ? "first" : lastId, updatedAt = first ? firstEdit : Updated, lastEditedAt = Updated } }
                        }
                    }
                }
            });
            return Task.FromResult(data);
        });

    [Fact]
    public async Task EveryDiscussionPageContributesToRecovery() {
        var before = await Discussion(Updated);
        var after = await Discussion(Updated.AddMinutes(1));
        Assert.NotEqual(before.Discussion, after.Discussion);
        var remote = new Remote { Snapshot = before };
        remote.AfterSend = _ => remote.ReadFailures = 1;
        Assert.Equal("issue", (await Run(remote)).Pending);
        remote.Snapshot = remote.Snapshot with { Discussion = after.Discussion };
        Assert.Equal("discussion-changed", (await Run(remote)).Reason);
        Assert.DoesNotContain("board", remote.Calls);
    }

    [Fact]
    public async Task IncompleteDuplicateUnstableAndCappedDiscussionsRefuseCloseout() {
        await Assert.ThrowsAsync<TopicHold>(() => Discussion(Updated, total: 3));
        await Assert.ThrowsAsync<TopicHold>(() => Discussion(Updated, lastId: "first"));
        await Assert.ThrowsAsync<TopicHold>(() => Discussion(Updated, more: true, total: 3));
        await Assert.ThrowsAsync<TopicHold>(() => Discussion(Updated, changed: 1));
        await Assert.ThrowsAsync<TopicHold>(() => Discussion(Updated, total: 1001));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
