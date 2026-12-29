using DBAClientX;
using IntelligenceX.Ledger.Agents;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed partial class CoordinationAskTests {
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Commit = new('b', 40);
    private static readonly CoordinationPrincipal Sessions = new("pc-sessions", "client", "unused", ["sample"], "pc");
    private static readonly CoordinationPrincipal PcHost = new("pc-host", "host", "unused", ["sample"], "pc");
    private static readonly CoordinationPrincipal MacHost = new("mac-host", "host", "unused", ["sample"], "mac");

    private static CoordinationState CreateState() {
        var state = new CoordinationState { Policy = new(1, [
            new("pc", 1, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["codex"]),
            new("mac", 2, 1, 4, 4096, ["macos-shell"], AllowedCreateProviders: ["codex"]) ]) };
        Observe(new CoordinationEngine(state, Now), Now);
        return state;
    }

    private static void Observe(CoordinationEngine engine, DateTimeOffset at) {
        engine.ObserveHost(new("pc", "boot", at, ["windows-shell"], CreatableProviders: ["codex"]), PcHost);
        engine.ObserveHost(new("mac", "boot", at, ["macos-shell"], CreatableProviders: ["codex"]), MacHost);
    }

    private static CoordinationAsk Ask(string id = "ask-1", string machine = "mac") =>
        new(id, "Run the macOS tests and report failures.", "sample", "main", Commit, "codex", "requester-thread", machine);

    /// <summary>Binds and starts the helper thread the way the machine's agent service does.</summary>
    private static ExecutionReceipt StartHelper(CoordinationEngine engine, CoordinationWork work, string thread = "helper-thread") {
        engine.ObserveWorker(new("codex-" + thread, "mac", "codex", true, null, Now, thread, "workspace-" + thread,
            work.Request.Checkpoint, "boot", TemporaryWorker: true), MacHost);
        engine.BindSession(new(work.Request.Id, work.Generation, work.GrantId!, "codex-" + thread, "mac", "codex", thread,
            "workspace-" + thread, work.Request.Checkpoint), MacHost);
        var receipt = new ExecutionReceipt(work.GrantId!, work.Generation, "boot", "execution-" + work.Request.Id);
        engine.Receipt(work.Request.Id, "submitted", receipt, MacHost);
        engine.Receipt(work.Request.Id, "started", receipt, MacHost);
        return receipt;
    }

    [Fact]
    public void AskCreatesGoalAndAdmittedCreationGrantInOneCall() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        Assert.Equal("admitted", work.State);
        Assert.Equal(("mac", "codex", "worker-creation-required"), (work.Machine, work.Provider, work.Reason));
        Assert.Equal("ask", work.Origin);
        Assert.Equal("macos-shell", work.Request.Capability);
        Assert.Equal(("pc", "codex", "requester-thread"), (work.Request.ReturnTo!.MachineId, work.Request.ReturnTo.Provider, work.Request.ReturnTo.SessionId));
        Assert.Equal("pc-sessions", state.Goals["ask-ask-1"].Owner);
        Assert.Same(state.Work["ask-1"], engine.Ask(Ask(), Sessions));
        // A second ask from the same branch is not held behind the first: helpers use their own workspaces.
        Assert.Equal("admitted", engine.Ask(Ask("ask-2"), Sessions).State);
    }

    [Fact]
    public void AnAskIdIsReusedOnlyForTheSameAskEvenAfterItIsArchived() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Ask(Ask(), Sessions);
        Assert.Equal("request-id-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask() with { Commit = new string('c', 40) }, Sessions)).Message);
        Assert.Equal("request-id-conflict", Assert.Throws<CoordinationConflictException>(() => engine.Ask(Ask(machine: "pc"), Sessions)).Message);

        Complete(engine, state, "done-1");
        var archiving = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays + 1));
        archiving.Schedule();
        var entry = Assert.Single(archiving.Archived, e => e.RequestId == "done-1");
        var retry = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays + 1));
        Assert.Equal("succeeded", retry.Ask(Ask("done-1"), Sessions, entry).State);
        Assert.False(state.Work.ContainsKey("done-1"));
        Assert.Equal("request-id-conflict", Assert.Throws<CoordinationConflictException>(() =>
            retry.Ask(Ask("done-1") with { Task = "Something else." }, Sessions, entry)).Message);
    }

    [Theory]
    [InlineData(ExecutionReceipt.CodexRefreshFailed, false)]
    [InlineData(ExecutionReceipt.GitHubAuthBlocked, false)]
    [InlineData(ExecutionReceipt.GitHubAuthBlocked, true)]
    public void AnAuthBlockedAskRetainsItsResultAcrossNewAndLegacyReceipts(string failureCode, bool legacyWriterFirst) {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var receipt = StartHelper(engine, work) with {
            ResultRef = "result-1", Succeeded = false, ExclusionVerified = true, FailureCode = failureCode
        };

        Assert.Throws<CoordinationConflictException>(() => engine.Receipt("ask-1", "renew", receipt, MacHost));
        Assert.Throws<CoordinationConflictException>(() => engine.Receipt("ask-1", "terminal", receipt with { Succeeded = true }, MacHost));
        var initial = legacyWriterFirst ? receipt with { FailureCode = null } : receipt;
        var failed = engine.Receipt("ask-1", "terminal", initial, MacHost);

        Assert.Equal(("failed", initial.FailureCode, "result-1"), (failed.State, failed.Reason, failed.ResultRef));
        Assert.Equal("result-1", state.ResultOutbox["ask-1"].ResultRef);
        Assert.Equal(failed, engine.Receipt("ask-1", "terminal", receipt, MacHost));
        Assert.Equal(failed, engine.Receipt("ask-1", "terminal", receipt with { FailureCode = null }, MacHost));
        if (!legacyWriterFirst) {
            var otherCode = failureCode == ExecutionReceipt.CodexRefreshFailed ? ExecutionReceipt.GitHubAuthBlocked : ExecutionReceipt.CodexRefreshFailed;
            Assert.Equal("terminal-receipt-conflict", Assert.Throws<CoordinationConflictException>(() =>
                engine.Receipt("ask-1", "terminal", receipt with { FailureCode = otherCode }, MacHost)).Message);
        }
    }

    [Fact]
    public void ADeliveryLeftSendingBecomesUncertainAndTheRequesterIsToldWhereToReadIt() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var receipt = StartHelper(engine, work);
        engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which Xcode version?"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "sending"), PcHost);
        engine.Answer("ask-1", 1, new("16.2"), Sessions);
        engine.RecordQuestionDelivery("ask-1", 1, new("answer", "answer-1", "sending"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("answer", "answer-1", "submitted", "codex-turn-2"), MacHost);
        engine.Receipt("ask-1", "terminal", receipt with { ResultRef = "result-1", Succeeded = true, ExclusionVerified = true }, MacHost);
        engine.ObserveWorker(new("codex-requester-thread", "pc", "codex", true, null, Now, "requester-thread", BootId: "boot"), PcHost);
        engine.BeginResultDelivery("ask-1", work.Generation, "deliver-1", PcHost);

        var later = new CoordinationEngine(state, Now.AddMinutes(state.Policy.Ask.DeliveryUnconfirmedMinutes + 1));
        later.Schedule();
        Assert.Equal(("uncertain", "delivery-unconfirmed"), (state.ResultOutbox["ask-1"].State, state.ResultOutbox["ask-1"].EvidenceRef));
        Assert.Equal("uncertain", state.Questions["ask-1#1"].Delivery!.Stage);
        var notice = Assert.Single(state.Questions.Values, q => q.Kind == "notice");
        Assert.Contains("request_result", notice.Text);
        // A late receipt from the host that sent it still settles it.
        later.RecordResultDelivery("ask-1", work.Generation, new("deliver-1", "submitted", "codex-turn"), PcHost);
        Assert.NotNull(state.ResultOutbox["ask-1"].ConsumedAtUtc);
    }

    [Fact]
    public void RoutingPicksAProviderThatAMachineWithTheCapabilityOffers() {
        var state = new CoordinationState { Policy = new(1, [
            new("pc", 1, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["claude"]),
            new("mac", 2, 1, 4, 4096, ["macos-shell"], AllowedCreateProviders: ["codex"]) ]) };
        state.Policy.Routing["engine"] = ["claude", "codex"];
        var engine = new CoordinationEngine(state, Now);
        Observe(engine, Now);
        var work = engine.Ask(Ask(machine: null!) with { MachineId = null, Capability = "macos-shell" }, Sessions);
        Assert.Equal(("codex", "macos-shell"), (work.Request.RequiredProvider, work.Request.Capability));
    }

    [Fact]
    public void AResultAHostReportsUncertainTellsTheAskerOnceWhereToReadIt() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var receipt = StartHelper(engine, work);
        engine.Receipt("ask-1", "terminal", receipt with { ResultRef = "result-1", Succeeded = true, ExclusionVerified = true }, MacHost);
        engine.ObserveWorker(new("codex-requester-thread", "pc", "codex", true, null, Now, "requester-thread", BootId: "boot"), PcHost);
        engine.BeginResultDelivery("ask-1", work.Generation, "deliver-1", PcHost);
        engine.RecordResultDelivery("ask-1", work.Generation, new("deliver-1", "uncertain", "codex-delivery-unresolved"), PcHost);
        engine.RecordResultDelivery("ask-1", work.Generation, new("deliver-1", "uncertain", "codex-delivery-unresolved"), PcHost);
        Assert.Contains("request_result", Assert.Single(state.Questions.Values, q => q.Kind == "notice").Text);
    }

    [Theory]
    [InlineData("uncertain", "codex-queued-not-resumed")]
    [InlineData("submitted", "codex-queued-in-app")]
    [InlineData("submitted", "codex-steer-turn-1")]
    public void AResultQueuedIntoTheAskersOwnThreadSendsNoNoticeBehindIt(string stage, string evidence) {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var receipt = StartHelper(engine, work);
        engine.Receipt("ask-1", "terminal", receipt with { ResultRef = "result-1", Succeeded = true, ExclusionVerified = true }, MacHost);
        engine.ObserveWorker(new("codex-requester-thread", "pc", "codex", true, null, Now, "requester-thread", BootId: "boot"), PcHost);
        engine.BeginResultDelivery("ask-1", work.Generation, "deliver-1", PcHost);
        // Queued while the thread was busy: the result waits there for the next turn, and a notice would queue behind it.
        engine.RecordResultDelivery("ask-1", work.Generation, new("deliver-1", stage, evidence), PcHost);
        var pending = state.ResultOutbox["ask-1"];
        Assert.Equal("uncertain", pending.State);
        Assert.Null(pending.ConsumedAtUtc);
        Assert.DoesNotContain(state.Questions.Values, q => q.Kind == "notice");
        if (stage == "submitted") {
            var legacy = pending with { State = "submitted", ConsumedAtUtc = Now };
            state.ResultOutbox["ask-1"] = legacy;
            Assert.Same(legacy, engine.RecordResultDelivery("ask-1", work.Generation, new("deliver-1", stage, evidence), PcHost));
            state.ResultOutbox["ask-1"] = pending;
        }
        var artifact = new CoordinationArtifact("result-1", "Finished");
        var input = AgentService.ResultText(pending, artifact, pending.AttemptId!);
        var turns = JsonSerializer.SerializeToElement(new[] { new { id = "turn-1", startedAt = Now.ToUnixTimeSeconds(),
            items = new[] { new { type = "userMessage", content = new[] { new { type = "text", text = input } } } } } });
        Assert.Null(CodexRunner.WakePickupTurn(turns, AgentService.ResultText(pending, artifact, "older"), Now));
        var turn = CodexRunner.WakePickupTurn(turns, input, Now);
        Assert.Equal("turn-1", turn);
        var reopened = Reload(state);
        var restarted = new CoordinationEngine(reopened, Now.AddMinutes(2));
        Assert.Throws<CoordinationConflictException>(() => restarted.BeginResultDelivery("ask-1", work.Generation, "replacement", PcHost));
        var observed = new CoordinationDeliveryReceipt(pending.AttemptId!, "submitted", "codex-turn-" + turn);
        var confirmed = restarted.RecordResultDelivery("ask-1", work.Generation, observed, PcHost);
        Assert.NotNull(confirmed.ConsumedAtUtc);
        Assert.Equal(confirmed, restarted.RecordResultDelivery("ask-1", work.Generation, observed, PcHost));
    }

    [Fact]
    public void AnAskGetsANewHelperEvenWhenAnIdleTemporaryWorkerMatches() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.ObserveWorker(new("codex-idle", "mac", "codex", true, null, Now, "idle", "workspace-idle",
            new WorkCheckpoint("sample", "main", Commit, null, "ask", "ask"), "boot", TemporaryWorker: true), MacHost);
        var work = engine.Ask(Ask(), Sessions);
        Assert.Equal(("admitted", null, "worker-creation-required"), (work.State, work.Assignee, work.Reason));
    }

    [Fact]
    public void AnAskReturnsToTheWorkerTheSessionIsAlreadyEnrolledAs() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.ObserveWorker(new("pc-session-worker", "pc", "codex", true, null, Now, "requester-thread", BootId: "boot"), PcHost);
        Assert.Equal("pc-session-worker", engine.Ask(Ask(), Sessions).Request.ReturnTo!.WorkerId);
    }

    // Protects asks made before the Ledger stored native session ids (#1585): an identical retry still returns the
    // stored ask, and the requester's hook, which names its bare id, still receives the helper's question.
    [Fact]
    public void AnAskStoredWithAPrefixedClaudeSessionKeepsItsRetryAndReachesTheBareSession() {
        const string Native = "87f043d0-0372-458e-8021-505514a434de";
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var ask = Ask() with { ReturnProvider = "claude", ReturnSessionId = "claude:" + Native };
        var work = engine.Ask(ask, Sessions);
        Assert.Equal(Native, work.Request.ReturnTo!.SessionId);
        state.Work["ask-1"] = work with { Request = work.Request with { ReturnTo = work.Request.ReturnTo with { SessionId = "claude:" + Native } } };

        Assert.Same(state.Work["ask-1"], engine.Ask(ask, Sessions));
        Assert.Same(state.Work["ask-1"], engine.Ask(ask with { ReturnSessionId = Native.ToUpperInvariant() }, Sessions));
        StartHelper(engine, state.Work["ask-1"]);
        engine.RaiseQuestion("ask-1", new(state.Work["ask-1"].Generation, state.Work["ask-1"].GrantId!, "boot", "Which Xcode version?"), MacHost);
        Assert.Single(engine.QuestionsToDeliver(PcHost, 0, "claude", Native).Items);
    }

    // A requester enrolled with an upper-case UUID keeps a return binding equal to its worker's session, or the result
    // would be held as for another recipient.
    [Fact]
    public void AnEnrolledRequesterKeepsTheSessionIdItsWorkerRecords() {
        const string Enrolled = "87F043D0-0372-458E-8021-505514A434DE";
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.ObserveWorker(new("pc-claude", "pc", "claude", true, null, Now, Enrolled, BootId: "boot"), PcHost);
        var back = engine.Ask(Ask() with { ReturnProvider = "claude", ReturnSessionId = "claude:" + Enrolled.ToLowerInvariant() }, Sessions)
            .Request.ReturnTo!;
        Assert.Equal(("pc-claude", Enrolled), (back.WorkerId, back.SessionId));
    }

    [Fact]
    public void AQuestionTheHelperStoppedWaitingOnIsNotOfferedToTheRequester() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        StartHelper(engine, work);
        engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which Xcode version?"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "hold-1", "held", "claude-signed-out"), PcHost);
        Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items);
        var later = new CoordinationEngine(state, Now.AddMinutes(state.Policy.Ask.QuestionWaitMinutes + 1));
        later.Schedule();
        Assert.Equal("expired", state.Questions["ask-1#1"].State);
        Assert.Empty(later.QuestionsToDeliver(PcHost, 0).Items);
        Assert.Single(later.QuestionsToDeliver(MacHost, 0).Items);
    }

    [Fact]
    public void ArchivedRequestsTakeTheirResultFilesToTheArchiveTier() {
        var root = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            var state = CreateState();
            Complete(new CoordinationEngine(state, Now), state, "done-1");
            var archiving = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays + 1));
            archiving.Schedule();
            var entry = Assert.Single(archiving.Archived);
            var artifacts = new CoordinationArtifactStore(root);
            var artifact = artifacts.Put("done-1", entry.Work.Generation, entry.Work.GrantId!, "The tests pass.");
            artifacts.ArchiveEntries([entry with { Work = entry.Work with { ResultRef = artifact.ResultRef } }]);
            Assert.Empty(Directory.EnumerateFiles(root));
            Assert.Equal(2, Directory.EnumerateFiles(Path.Combine(root, CoordinationArtifactStore.ArchiveDirectoryName)).Count());
            Assert.Equal("The tests pass.", artifacts.ReadForAssignment("done-1", entry.Work.Generation, entry.Work.GrantId!, artifact.ResultRef)!.Content);
        } finally {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AskKeepsTheAddressAClaudeSessionIsReachedBy() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask() with { ReturnProvider = "claude", ReturnSessionId = "cli-session", ReturnAddress = "Build the agent service [bba9bb]" }, Sessions);
        Assert.Equal(("claude", "cli-session", "Build the agent service [bba9bb]"),
            (work.Request.ReturnTo!.Provider, work.Request.ReturnTo.SessionId, work.Request.ReturnTo.Address));
        Assert.Equal("invalid-ask", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("bad") with { ReturnAddress = "line\nbreak" }, Sessions)).Message);
    }

    [Fact]
    public void AskDistinguishesAnOversizedUtf8BriefFromOtherInvalidFields() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var brief = new string('é', CoordinationAsk.MaximumTaskBytes / 2);
        Assert.Equal("ask-task-too-large", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("brief") with { Task = brief + "a" }, Sessions)).Message);
        Assert.Empty(state.Work);
        Assert.Equal(brief, engine.Ask(Ask("brief") with { Task = brief }, Sessions).Request.TaskBrief);
    }

    [Fact]
    public void FullLongBriefStorageStillAllowsExactRetriesAndShortAsks() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var ask = Ask("long") with { Task = new string('&', 65_536) };
        var original = engine.Ask(ask, Sessions);
        for (var index = 0; index < 43; index++) {
            var id = $"retained-{index}";
            state.Work.Add(id, original with { State = "cancelled", Request = original.Request with { Id = id } });
        }

        Assert.Equal("long-task-brief-capacity", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(ask with { Id = "another-long" }, Sessions)).Message);
        Assert.False(state.Work.ContainsKey("another-long"));
        Assert.Equal(original.Order, engine.Ask(ask, Sessions).Order);
        Assert.Equal("short", engine.Ask(Ask("short"), Sessions).Request.Id);
    }

    [Fact]
    public void SummaryKeepsAllMachineMetadataWhenALongBriefDoesNotFit() {
        var processors = Enumerable.Range(1_000_000, 1900).ToArray();
        var machines = Enumerable.Range(0, 128).Select(index => new MachineCapacity($"host-{index}",
            1, 1, 4, 4096, ["test"], BenchmarkProcessors: processors, AllowedCreateProviders: ["codex"])).ToArray();
        var state = new CoordinationState { Policy = new(1, machines) };
        var engine = new CoordinationEngine(state, Now);
        var sender = Sessions with { MachineId = "host-0" };
        var work = engine.Ask(Ask("long", "host-1") with { Task = new string('&', 65_536) }, sender);

        var summary = engine.Summary("sample");

        Assert.Equal(128, summary.Machines.Length);
        Assert.Equal(1, summary.Counts["queued"]);
        Assert.True(summary.Truncated);
        Assert.Empty(summary.Items);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(summary, LedgerJson.Options).Length <= LedgerJson.MaximumResponseBytes);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(summary with { Items = [work] }, LedgerJson.Options).Length > LedgerJson.MaximumResponseBytes);
    }

    [Fact]
    public void AskRoutesByPolicyAndRejectsWhatPolicyDoesNotAllow() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Assert.Equal("codex", engine.Ask(Ask() with { Kind = "engine" }, Sessions).Provider);
        Assert.Equal("ask-provider-unavailable", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("other") with { Provider = "claude" }, Sessions)).Message);
        Assert.Equal("ask-machine-or-capability-required", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("any") with { MachineId = null }, Sessions)).Message);
        Assert.Equal("ask-role-denied", Assert.Throws<CoordinationConflictException>(() => engine.Ask(Ask("host"), MacHost)).Message);
        Assert.Equal("project-not-authorized", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("foreign") with { Project = "elsewhere" }, Sessions)).Message);
        Assert.Equal("request-id-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask() with { Task = "Something else." }, Sessions)).Message);
    }

    [Fact]
    public void QuestionReachesRequesterAndAnswerResumesTheSameHelper() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var receipt = StartHelper(engine, work);
        var question = engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which Xcode version?"), MacHost);
        Assert.Equal("question", state.Work["ask-1"].State);
        Assert.Same(question, engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which Xcode version?"), MacHost));
        engine.Receipt("ask-1", "renew", receipt, MacHost);

        // The requester's host delivers the question; the helper's host has nothing to deliver yet.
        Assert.Equal("question", Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items).Target);
        Assert.Empty(engine.QuestionsToDeliver(MacHost, 0).Items);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "sending"), PcHost);
        Assert.Empty(engine.QuestionsToDeliver(PcHost, 0).Items);
        Assert.Equal("delivery-needs-reconciliation", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-2", "sending"), PcHost)).Message);
        var senderClock = Now.AddSeconds(-12);
        var delivered = engine.RecordQuestionDelivery("ask-1", 1,
            new("question", "send-1", "submitted", "codex-turn-1") { SendStartedAtUtc = senderClock }, PcHost);
        Assert.Equal(("turn-observed", "1"), (delivered.Pickup!.State, delivered.Pickup!.TurnId));
        Assert.Equal(senderClock, delivered.Delivery!.AtUtc);

        Assert.Equal("answer-owner-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Answer("ask-1", 1, new("16.2"), new("someone", "client", "unused", ["sample"], "pc"))).Message);
        engine.Answer("ask-1", 1, new("Xcode 16.2"), Sessions);
        // A saved receipt from before pickup tracking still identifies the native turn.
        state.Questions["ask-1#1"] = state.Questions["ask-1#1"] with {
            Pickup = null, Delivery = delivered.Delivery with { AtUtc = null }
        };
        var legacyPickup = Assert.Single(engine.QuestionsFor("ask-1")).Pickup;
        Assert.Equal(("turn-observed", "1"), (legacyPickup!.State, legacyPickup.TurnId));
        Assert.Null(legacyPickup.ObservedAtUtc);
        Assert.Empty(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
        var answer = Assert.Single(engine.QuestionsToDeliver(MacHost, 0).Items);
        Assert.Equal(("answer", "Xcode 16.2"), (answer.Target, answer.Question.Answer));
        engine.RecordQuestionDelivery("ask-1", 1, new("answer", "answer-1", "sending"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("answer", "answer-1", "submitted", "codex-turn-2"), MacHost);
        Assert.Equal("started", state.Work["ask-1"].State);
        Assert.Equal("resumed", state.Questions["ask-1#1"].State);

        engine.Receipt("ask-1", "terminal", receipt with { ResultRef = "result-1", Succeeded = true, ExclusionVerified = true }, MacHost);
        Assert.Equal("intent", state.ResultOutbox["ask-1"].State);
        Assert.Contains("ask-1", state.Retirements.Keys);
    }

    [Fact]
    public void ConfirmNoticeFromBeforeAdmissionWithoutReopeningOldQuestions() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var notice = new CoordinationQuestion("ask-1", work.Generation - 1, 1, "notice", "queued", Now,
            Delivery: new("attempt", "submitted", PcHost.Id, "codex-queued-in-app", Now), Order: 2);
        state.Questions["ask-1#1"] = notice;
        state.Questions["ask-1#2"] = notice with { Number = 2, Kind = "question", AnsweredAtUtc = Now };
        Assert.Equal(notice, Assert.Single(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items).Question);
        var confirmed = engine.RecordQuestionPickup("ask-1", 1, new("attempt", "matched"), PcHost);
        Assert.Equal("codex-turn-matched", confirmed.Delivery!.EvidenceRef);
        Assert.Empty(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
    }

    [Fact]
    public void QueuedQuestionPickupUsesTheSameAttemptAndLeavesTheAnswerIndependent() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        StartHelper(engine, work);
        engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which branch?"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "sending"), PcHost);
        Assert.Empty(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "uncertain", "codex-queued-for-holder"), PcHost);
        var pending = Assert.Single(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
        Assert.Equal("requester-thread", pending.ReturnTo.SessionId);
        Assert.Empty(engine.CodexQuestionsAwaitingPickup(MacHost, 0).Items);
        Assert.Empty(engine.QuestionsToDeliver(PcHost, 0).Items);
        Assert.Equal("question-pickup-owner-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordQuestionPickup("ask-1", 1, new("send-1"), MacHost)).Message);
        Assert.Equal("delivery-attempt-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordQuestionPickup("ask-1", 1, new("other-attempt"), PcHost)).Message);

        var queued = engine.RecordQuestionPickup("ask-1", 1, new("send-1"), PcHost);
        Assert.Equal(("asked", "uncertain", "queued"), (queued.State, queued.Delivery?.Stage, queued.Pickup?.State));
        Assert.Null(queued.Answer);
        Assert.Same(queued, engine.RecordQuestionPickup("ask-1", 1, new("send-1"), PcHost));
        var nextSweep = new CoordinationEngine(state, Now.AddMinutes(1));
        queued = nextSweep.RecordQuestionPickup("ask-1", 1, new("send-1"), PcHost);
        Assert.Equal(Now.AddMinutes(1), queued.Pickup!.ObservedAtUtc);
        Assert.Same(queued, engine.RecordQuestionPickup("ask-1", 1, new("send-1"), PcHost));
        var afterReconnect = new CoordinationEngine(state, Now.AddMinutes(2));
        Assert.Same(queued, afterReconnect.RecordQuestionPickup("ask-1", 1,
            new("send-1") { ObservedAtUtc = Now.AddSeconds(30) }, PcHost));
        Assert.Equal("question-input-observed", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "not-submitted", "stale"), PcHost)).Message);
        Assert.Empty(engine.QuestionsToDeliver(PcHost, 0).Items);

        var answered = engine.Answer("ask-1", 1, new("main"), Sessions);
        Assert.Equal("answered", answered.State);
        Assert.Equal(queued.Pickup, answered.Pickup);
        Assert.Single(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
        var observed = engine.RecordQuestionPickup("ask-1", 1, new("send-1", "exact-turn"), PcHost);
        Assert.Equal(("turn-observed", "exact-turn"), (observed.Pickup!.State, observed.Pickup!.TurnId));
        Assert.Equal(("answered", "main"), (observed.State, observed.Answer));
        Assert.Same(observed, engine.RecordQuestionPickup("ask-1", 1, new("send-1"), PcHost));
        Assert.Empty(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
        Assert.Equal("question", state.Work["ask-1"].State);
        Assert.Single(engine.Changes, change => change.Stage == "question-queued");
        Assert.Single(engine.Changes, change => change.Stage == "question-turn-observed");
        Assert.Single(engine.Changes, change => change.Stage == "question-answered");
    }

    [Fact]
    public async Task PickupSurvivesWriterRestartWithoutChangingTheLegacyQuestionPayload() {
        var root = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        var dbPath = Path.Combine(root, "coordination.db");
        var policy = CreateState().Policy;
        try {
            using (var store = new CoordinationStore(dbPath, policy)) {
                await store.InitializeAsync();
                await store.ExecuteAsync((engine, _) => {
                    Observe(engine, Now);
                    var work = engine.Ask(Ask(), Sessions);
                    StartHelper(engine, work);
                    engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which branch?"), MacHost);
                    engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "sending"), PcHost);
                    engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "uncertain", "codex-queued-for-holder"), PcHost);
                    return engine.RecordQuestionPickup("ask-1", 1, new("send-1", "native-turn"), PcHost);
                }, Now);
            }
            await using (var db = await new SQLite().OpenSessionAsync(dbPath)) {
                var legacy = Assert.IsType<string>(await db.ExecuteScalarAsync("SELECT json FROM coordination_state WHERE id=1"));
                Assert.DoesNotContain("\"pickup\"", legacy, StringComparison.Ordinal);
            }
            using var reopened = new CoordinationStore(dbPath, policy);
            await reopened.InitializeAsync();
            var question = await reopened.ExecuteAsync((engine, _) => Assert.Single(engine.QuestionsFor("ask-1")), Now);
            Assert.Equal(("turn-observed", "native-turn"), (question.Pickup!.State, question.Pickup.TurnId));
        } finally {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PickupEvidenceSurvivesLocalArchiveExportAndAnIdenticalImportRetry() {
        var root = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            var state = CreateState();
            Complete(new CoordinationEngine(state, Now), state, "local-1");
            var work = state.Work["local-1"];
            work = work with { Machine = "pc", Request = work.Request with { MachineId = "pc" } };
            var question = new CoordinationQuestion("local-1", work.Generation, 1, "question", "Which branch?", Now,
                "resumed", "main", Now, new("send-1", "uncertain", PcHost.Id, "codex-queued-for-holder")) {
                Pickup = new("turn-observed", Now, "native-turn")
            };
            var entry = new CoordinationArchiveEntry("local-1", Now, work, null, null, null, null, [question], [], null);
            using var local = new CoordinationStore(Path.Combine(root, "local.db"), state.Policy);
            using var writer = new CoordinationStore(Path.Combine(root, "writer.db"), state.Policy);
            await local.InitializeAsync();
            await writer.InitializeAsync();
            await local.ImportAsync(entry, "Local ask", PcHost, () => { }, Now, default);
            var exported = Assert.Single(await local.ArchivedSinceAsync(Now));
            Assert.Empty(await local.ArchivePageAsync(exported.FinishedAtUtc, exported.RequestId, default));
            Assert.Equal(question.Pickup, Assert.Single(exported.Questions).Pickup);

            var accepted = 0;
            var legacy = exported with { Questions = [question with { Pickup = null }] };
            await writer.ImportAsync(legacy, "Local ask", PcHost, () => accepted++, Now, default);
            Assert.Null(Assert.Single((await writer.ArchivedAsync("local-1"))!.Questions).Pickup);
            await writer.ImportAsync(exported, "Local ask", PcHost, () => accepted++, Now, default);
            await writer.ImportAsync(exported, "Local ask", PcHost, () => accepted++, Now, default);
            await writer.ImportAsync(legacy, "Local ask", PcHost, () => accepted++, Now, default);
            Assert.Equal(1, accepted);
            Assert.Equal(question.Pickup, Assert.Single((await writer.ArchivedAsync("local-1"))!.Questions).Pickup);
        } finally {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SteeredQuestionPickupRequiresItsNamedTurn() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        StartHelper(engine, work);
        engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which branch?"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "sending"), PcHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "submitted", "codex-steer-active-turn"), PcHost);

        Assert.Single(engine.CodexQuestionsAwaitingPickup(PcHost, 0).Items);
        Assert.Equal("question-pickup-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordQuestionPickup("ask-1", 1, new("send-1"), PcHost)).Message);
        Assert.Equal("question-pickup-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordQuestionPickup("ask-1", 1, new("send-1", "other-turn"), PcHost)).Message);
        Assert.Equal("active-turn", engine.RecordQuestionPickup("ask-1", 1, new("send-1", "active-turn"), PcHost).Pickup?.TurnId);
    }

    [Fact]
    public void AskResultIsDeliveredOnceToTheAskingSessionAndEndsTheAsk() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        var receipt = StartHelper(engine, work);
        engine.Receipt("ask-1", "terminal", receipt with { ResultRef = "result-1", Succeeded = true, ExclusionVerified = true }, MacHost);
        Assert.Equal("result-recipient-held", Assert.Throws<CoordinationConflictException>(() =>
            engine.BeginResultDelivery("ask-1", work.Generation, "deliver-1", PcHost)).Message);
        // The requester's host attests the asking session just before delivering to it.
        engine.ObserveWorker(new("codex-requester-thread", "pc", "codex", true, null, Now, "requester-thread", BootId: "boot"), PcHost);
        Assert.Equal("result-host-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.BeginResultDelivery("ask-1", work.Generation, "deliver-1", MacHost)).Message);
        engine.BeginResultDelivery("ask-1", work.Generation, "deliver-1", PcHost);
        var delivered = engine.RecordResultDelivery("ask-1", work.Generation, new("deliver-1", "submitted", "codex-turn-3"), PcHost);
        Assert.NotNull(delivered.ConsumedAtUtc);
        Assert.True(state.Work["ask-1"].Stages!.ContainsKey("accepted"));
        Assert.Equal("delivery-needs-reconciliation", Assert.Throws<CoordinationConflictException>(() =>
            engine.BeginResultDelivery("ask-1", work.Generation, "deliver-2", PcHost)).Message);
    }

    [Fact]
    public void UncertainOrNegativeDeliveriesFollowTheirOwnRules() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        StartHelper(engine, work);
        engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Which branch?"), MacHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "sending"), PcHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-1", "not-submitted", "codex-thread-unreachable"), PcHost);
        Assert.Single(engine.QuestionsToDeliver(PcHost, 0).Items);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-2", "sending"), PcHost);
        engine.RecordQuestionDelivery("ask-1", 1, new("question", "send-2", "uncertain", "codex-delivery-unresolved"), PcHost);
        Assert.Empty(engine.QuestionsToDeliver(PcHost, 0).Items);
    }

    [Fact]
    public void PolicyWaitsExpireQuestionsAndTellRequestersAboutUnadmittedAsks() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var work = engine.Ask(Ask(), Sessions);
        StartHelper(engine, work);
        engine.RaiseQuestion("ask-1", new(work.Generation, work.GrantId!, "boot", "Proceed?"), MacHost);
        var later = Now.AddMinutes(state.Policy.Ask.QuestionWaitMinutes + 1);
        var next = new CoordinationEngine(state, later);
        Observe(next, later);
        Assert.Equal("expired", state.Questions["ask-1#1"].State);
        Assert.Equal("answer", Assert.Single(next.QuestionsToDeliver(MacHost, 0).Items).Target);

        // The pc machine has one agent slot; a second ask there waits and its requester hears about it once.
        var held = CreateState();
        var first = new CoordinationEngine(held, Now);
        first.Ask(Ask("a", "pc"), Sessions);
        Assert.Equal("queued", first.Ask(Ask("b", "pc"), Sessions).State);
        var overdue = Now.AddMinutes(held.Policy.Ask.AdmissionMinutes + 1);
        var check = new CoordinationEngine(held, overdue);
        Observe(check, overdue);
        Observe(new CoordinationEngine(held, overdue.AddSeconds(1)), overdue.AddSeconds(1));
        var notice = Assert.Single(held.Questions.Values);
        Assert.Equal(("b", "notice"), (notice.RequestId, notice.Kind));
        Assert.Equal("question", Assert.Single(check.QuestionsToDeliver(PcHost, 0).Items).Target);
    }

    /// <summary>Runs an ask to a delivered result and a retired helper, as the two hosts do.</summary>
    internal static void Complete(CoordinationEngine engine, CoordinationState state, string id, bool uncertain = false,
        string session = "requester-thread") {
        var work = engine.Ask(Ask(id) with { ReturnSessionId = session }, Sessions);
        var receipt = StartHelper(engine, work, "thread-" + id);
        engine.Receipt(id, "terminal", receipt with { ResultRef = "result-" + id, Succeeded = true, ExclusionVerified = true }, MacHost);
        engine.ObserveWorker(new("codex-" + session, "pc", "codex", true, null, Now, session, BootId: "boot"), PcHost);
        engine.BeginResultDelivery(id, work.Generation, "deliver-" + id, PcHost);
        engine.RecordResultDelivery(id, work.Generation, new("deliver-" + id, uncertain ? "uncertain" : "submitted", uncertain ? "codex-queued-not-resumed" : "codex-turn"), PcHost);
        engine.RecordUsage(id, new("worker", "codex", "gpt-6", 10, 0, 1, 11, "mac", Now), MacHost);
        var binding = state.Bindings[id];
        foreach (var stage in new[] { "processes-released", "descendants-resolved", "archived", "source-preserved", "workspace-released", "verified" })
            engine.Retire(new(binding, stage, stage + "-" + id, Dirty: stage is not ("source-preserved" or "workspace-released" or "verified"),
                Unpublished: stage is not ("source-preserved" or "workspace-released" or "verified")), MacHost);
    }

    private static CoordinationState Reload(CoordinationState state) =>
        JsonSerializer.Deserialize<CoordinationState>(JsonSerializer.SerializeToUtf8Bytes(state, JsonSerializerOptions.Web),
            JsonSerializerOptions.Web)!;

    [Fact]
    public void ANewDependencyCannotPinAnOperatorClosedAskInTheLiveQueue() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        const string id = "unverified";
        Complete(engine, state, id, uncertain: true);
        var work = state.Work[id];
        var goal = engine.SetGoal(new("build-goal", Sessions.Id, 0, false, false, "scope", ["pass"]), Sessions, 0);
        var build = new CoordinationRequest("dependent", goal.Id, "build", "macos-shell", null, null,
            new(BuildSlots: 1), work.Request.Checkpoint, [id], 1, goal.AuthorizationRef);
        engine.CloseUnverified(id, new(work.Generation, "result-" + id, "deliver-" + id, "review-42"),
            new("reviewer", "operator", "unused", ["sample"]));
        Assert.Equal("dependency-not-accepted", Assert.Throws<CoordinationConflictException>(() =>
            engine.Submit(build, Sessions)).Message);
        Assert.False(state.Work.ContainsKey(build.Id));
        var later = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays + 1));
        later.Schedule();
        Assert.Equal(id, Assert.Single(later.Archived).RequestId);
        var reopened = new CoordinationEngine(state, Now) { ArchivedDependencies = new Dictionary<string, CoordinationWork> {
            [id] = later.Archived[0].Work
        } };
        Assert.Equal("dependency-not-accepted", Assert.Throws<CoordinationConflictException>(() =>
            reopened.Submit(build, Sessions)).Message);
    }

    [Fact]
    public void OperatorReviewLeavesPausedControlsAndNeverAcknowledgesTheDelivery() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        const string id = "paused-review";
        var thread = Guid.NewGuid();
        Complete(engine, state, id, uncertain: true, session: thread.ToString("D"));
        state.ResultOutbox[id] = state.ResultOutbox[id] with { EvidenceRef = "direct-send-uncertain" };
        var op = new CoordinationPrincipal("reviewer", "operator", "unused", ["sample"]);
        var original = state.Goals["ask-" + id];
        var held = engine.SetGoal(original with { Paused = true }, op, original.Revision);
        var command = new PausedDisposition(held.Id, held.Revision,
            new(state.Work[id].Generation, "result-" + id, "deliver-" + id, "review-42"));
        Assert.Throws<CoordinationConflictException>(() => engine.ClosePausedUnverified(id, command, Sessions));
        Assert.Throws<CoordinationConflictException>(() => engine.ClosePausedUnverified(id, command with { GoalRevision = 0 }, op));
        Assert.Throws<CoordinationConflictException>(() => engine.ClosePausedUnverified(id, command with { GoalId = "other" }, op));
        var result = engine.ClosePausedUnverified(id, command, op);
        Assert.Equal("closed-unverified", result.State);
        Assert.Null(result.ConsumedAtUtc);
        Assert.Equal(held, state.Goals[held.Id]);
        Assert.Equal(result, engine.ClosePausedUnverified(id, command, op));
        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
        Assert.False(state.Work[id].Stages!.ContainsKey("accepted"));
        Assert.False(engine.DeliveryAllowed(state.Work[id]));
        var stopped = engine.SetGoal(held with { Stopped = true }, op, held.Revision);
        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
        Assert.Throws<CoordinationConflictException>(() =>
            engine.ClosePausedUnverified(id, command with { GoalRevision = stopped.Revision }, op));
    }

    [Theory]
    [InlineData("codex-queued-not-resumed")]
    [InlineData("codex-queued-resumed")]
    [InlineData("codex-steer-turn")]
    [InlineData("claude-hook-prompt")]
    [InlineData("delivery-interrupted")]
    [InlineData("delivery-unconfirmed")]
    [InlineData("codex-delivery-unresolved")]
    public void PausedReviewPreservesOutstandingNativePickup(string evidence) {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        const string id = "native-pending";
        Complete(engine, state, id, uncertain: true);
        var result = state.ResultOutbox[id] = state.ResultOutbox[id] with {
            EvidenceRef = evidence, AttemptId = "result-" + LocalFiles.Hash(id, 1, null)[..32]
        };
        var op = new CoordinationPrincipal("reviewer", "operator", "unused", ["sample"]);
        var original = state.Goals["ask-" + id];
        var held = engine.SetGoal(original with { Paused = true }, op, original.Revision);
        var command = new PausedDisposition(held.Id, held.Revision,
            new(result.Generation, result.ResultRef, result.AttemptId!, "review-42"));
        Assert.Throws<CoordinationConflictException>(() => engine.ClosePausedUnverified(id, command, op));
        Assert.Equal(result, state.ResultOutbox[id]);
        var recorded = engine.RecordResultDelivery(id, result.Generation,
            new(result.AttemptId!, "submitted", "native-turn-seen"), PcHost);
        Assert.NotNull(recorded.ConsumedAtUtc);
        Assert.Equal(held, state.Goals[held.Id]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PickupReviewRequiresOneExactCompletedTurnForTheSameAttempt(bool tagged) {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        const string id = "pickup-review";
        Complete(engine, state, id, uncertain: true);
        var attempt = tagged ? "pickup-" + Guid.NewGuid().ToString("N") : "result-" + LocalFiles.Hash(id, 1, null)[..32];
        var result = state.ResultOutbox[id] with { AttemptId = attempt, SendingAtUtc = Now, EvidenceRef = "codex-queued-not-resumed" };
        var artifact = new CoordinationArtifact(result.ResultRef, "Finished");
        var notice = tagged ? AgentService.ResultText(result, artifact, attempt) : CoordinationResultNotice.Format(result, artifact);
        var key = Guid.NewGuid().ToString();
        JsonElement Turns(string text, int count = 1, object? status = null, int seconds = 1) =>
            JsonSerializer.SerializeToElement(Enumerable.Repeat(new { id = key, startedAt = Now.AddSeconds(seconds).ToUnixTimeSeconds(),
                status = status ?? "completed", items = new[] { new { type = "userMessage", content = new[] { new { type = "text", text } } } } }, count));
        var expected = new ResultReviewCommand.PickupMatch(key, tagged);
        Assert.Equal(expected, ResultReviewCommand.Match(result, artifact, Turns(notice)));
        Assert.Equal(tagged ? expected : null, ResultReviewCommand.Match(
            result with { EvidenceRef = "delivery-interrupted" }, artifact, Turns(notice)));
        Assert.Equal(expected, ResultReviewCommand.Match(result, artifact, Turns(notice, status: new { type = "completed" })));
        Assert.Equal(tagged ? expected : null, ResultReviewCommand.Match(result, artifact, Turns(notice, seconds: 0)));
        Assert.Null(ResultReviewCommand.Match(result, artifact, Turns(notice + " ")));
        Assert.Null(ResultReviewCommand.Match(result, artifact, Turns(notice, 2)));
        Assert.Null(ResultReviewCommand.Match(result, artifact, Turns(notice, status: "interrupted")));
        Assert.Null(ResultReviewCommand.Match(result, artifact, Turns(notice, seconds: -1)));
        Assert.Null(ResultReviewCommand.Match(result with { AttemptId = "different" }, artifact, Turns(notice)));
        Assert.Null(ResultReviewCommand.Match(result, artifact with { ResultRef = "different" }, Turns(notice)));
    }

    [Fact]
    public async Task PickupReviewRequiresTheSameAttemptInTheCurrentHostFeed() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Complete(engine, state, "feed-review", uncertain: true);
        var result = state.ResultOutbox["feed-review"];
        var changed = result with { AttemptId = "different" };
        Task<CoordinationResultPage> Read(long after) => Task.FromResult(after switch {
            0 => new CoordinationResultPage([changed], 17),
            17 => new CoordinationResultPage([result], null),
            _ => throw new InvalidOperationException()
        });
        Assert.True(await ResultReviewCommand.OfferedAsync(result, Read));
        Assert.False(await ResultReviewCommand.OfferedAsync(result with { Generation = result.Generation + 1 }, Read));
        Assert.False(await ResultReviewCommand.OfferedAsync(result, _ => Task.FromResult(new CoordinationResultPage([], null))));
        Assert.False(await ResultReviewCommand.OfferedAsync(result, _ => Task.FromResult(new CoordinationResultPage([changed], 17))));
    }

    [Fact]
    public void OnlyReviewedRetiredAttemptsCanAgeOutWithoutAcknowledgement() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        const string id = "unverified";
        var thread = Guid.NewGuid();
        Complete(engine, state, id, uncertain: true, session: thread.ToString("D"));
        Assert.True(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
        var op = new CoordinationPrincipal("reviewer", "operator", "unused", ["sample"]);
        var review = new UnverifiedDisposition(state.Work[id].Generation, "result-" + id, "deliver-" + id, "review-42");
        Assert.Throws<CoordinationConflictException>(() => engine.CloseUnverified(id, review, Sessions));
        Assert.Throws<CoordinationConflictException>(() => engine.CloseUnverified(id, review with { AttemptId = "changed" }, op));
        var retirement = state.Retirements[id];
        state.Retirements[id] = retirement with { CompletedAtUtc = null };
        Assert.Throws<CoordinationConflictException>(() => engine.CloseUnverified(id, review, op));
        state.Retirements[id] = retirement;
        var original = state.Goals["ask-" + id];
        var held = engine.SetGoal(original with { Paused = true }, op, original.Revision);
        Assert.Throws<CoordinationConflictException>(() => engine.CloseUnverified(id, review, op));
        engine.SetGoal(held with { Paused = false }, op, held.Revision);
        Assert.False(engine.DeliveryAllowed(state.Work[id]));
        Assert.Single(engine.Summary(null).Items);
        engine.CloseUnverified(id, review, op);
        state = Reload(state);
        engine = new CoordinationEngine(state, Now.AddMinutes(2));
        Assert.Null(engine.CloseUnverified(id, review, op).ConsumedAtUtc);
        Assert.Empty(engine.Summary(null).Items);
        Assert.Single(engine.Summary(null).Counts);
        Assert.False(CoordinationEngine.CodexArchiveGuardFor(state, PcHost, thread).Pending);
        var closed = state.ResultOutbox[id];
        var recipient = closed.ReturnTo;
        state.Workers[recipient.WorkerId] = state.Workers[recipient.WorkerId] with { Candidate = recipient.Candidate };
        var worker = Sessions with { WorkerId = recipient.WorkerId, MachineId = recipient.MachineId };
        Assert.Equal("result-already-closed", Assert.Throws<CoordinationConflictException>(() =>
            engine.ConsumeResult(id, review.Generation, closed.ResultRef, closed.Candidate, worker)).Message);
        Assert.Throws<CoordinationConflictException>(() => engine.CloseUnverified(id, review with { ReviewRef = "other" }, op));
        Assert.Throws<CoordinationConflictException>(() => engine.RecordResultDelivery(id, review.Generation,
            new(review.AttemptId, "not-submitted", "late"), PcHost));
        Assert.Throws<CoordinationConflictException>(() => engine.BeginResultDelivery(id, review.Generation, "replacement", PcHost));
        Assert.Empty(engine.Archived);
        var goal = state.Goals["ask-" + id];
        var stopped = engine.SetGoal(goal with { Stopped = true }, op, goal.Revision);
        var cutoff = Now.AddDays(state.Policy.RetainFinishedDays + 1);
        var heldEngine = new CoordinationEngine(state, cutoff);
        heldEngine.Schedule();
        Assert.Empty(heldEngine.Archived);
        engine.SetGoal(stopped with { Stopped = false }, op, stopped.Revision);
        var legacy = Reload(state);
        legacy.ResultOutbox[id] = closed with { ConsumedAtUtc = Now };
        legacy.Work[id].Stages!["accepted"] = Now;
        var conflict = new CoordinationEngine(legacy, cutoff);
        conflict.Schedule();
        Assert.Empty(conflict.Archived);
        Assert.Equal("disposition-conflict", CoordinationStore.Classify(legacy, legacy.Work[id], cutoff).Delivery);
        var later = new CoordinationEngine(state, cutoff);
        later.Schedule();
        var archived = Assert.Single(later.Archived);
        Assert.Null(archived.Result!.ConsumedAtUtc);
        Assert.Equal("closed-unverified", archived.Result.State);
        Assert.DoesNotContain("accepted", archived.Work.Stages!.Keys);
    }

    [Fact]
    public void FinishedRequestsLeaveTheLiveStateAfterTheRetentionPeriod() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Complete(engine, state, "done-1");
        Assert.NotNull(state.Retirements["done-1"].CompletedAtUtc);
        var early = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays - 1));
        early.Schedule();
        Assert.Empty(early.Archived);
        var later = Now.AddDays(state.Policy.RetainFinishedDays + 1);
        var archiving = new CoordinationEngine(state, later);
        archiving.Schedule();
        var entry = Assert.Single(archiving.Archived);
        Assert.Equal(("done-1", "succeeded", 1), (entry.RequestId, entry.Work.State, entry.Usage.Length));
        Assert.NotNull(entry.Retirement);
        Assert.NotNull(entry.Goal);
        Assert.False(state.Work.ContainsKey("done-1"));
        Assert.False(state.Goals.ContainsKey("ask-done-1") || state.Bindings.ContainsKey("done-1") || state.ResultOutbox.ContainsKey("done-1") ||
            state.Retirements.ContainsKey("done-1") || state.Usage.ContainsKey("done-1"));
        // Workers last seen before the cutoff with nothing pointing at them go too.
        Assert.DoesNotContain("codex-thread-done-1", state.Workers.Keys);
    }

    [Fact]
    public void ARequestStillNamedByLiveWorkStaysInTheLiveState() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Complete(engine, state, "base");
        state.Work["follow-up"] = state.Work["base"] with { Request = state.Work["base"].Request with { Id = "follow-up", Dependencies = ["base"] },
            State = "queued", Order = 999 };
        var archiving = new CoordinationEngine(state, Now.AddDays(state.Policy.RetainFinishedDays + 1));
        archiving.Schedule();
        Assert.DoesNotContain(archiving.Archived, entry => entry.RequestId == "base");
        Assert.True(state.Work.ContainsKey("base"));
    }

    [Fact]
    public async Task ArchivedRequestsStayReadableWithTheirUsage() {
        var directory = Path.Combine(Path.GetTempPath(), "ix-ledger-tests", Guid.NewGuid().ToString("N"));
        try {
            using var store = new CoordinationStore(Path.Combine(directory, "coordination.sqlite"), CreateState().Policy);
            await store.InitializeAsync();
            await store.ExecuteAsync((engine, state) => {
                Observe(engine, Now);
                Complete(engine, state, "kept");
                return true;
            }, Now);
            var later = Now.AddDays(15);
            var bytesBefore = await store.ReadAsync(state => System.Text.Json.JsonSerializer.Serialize(state).Length);
            var archivedCount = await store.ExecuteAsync((engine, _) => { engine.Schedule(); return engine.Archived.Count; }, later);
            Assert.Equal(1, archivedCount);
            Assert.True(await store.ReadAsync(state => System.Text.Json.JsonSerializer.Serialize(state).Length) < bytesBefore);
            var entry = await store.ArchivedAsync("kept");
            Assert.Equal(("kept", 1), (entry!.RequestId, entry.Usage.Length));
            // The archived id stays taken: the store reads the archive inside the command that would reuse it.
            Assert.Equal("succeeded", (await store.ExecuteAsync("kept", (engine, _, archived) => engine.Ask(Ask("kept"), Sessions, archived), later)).State);
            await Assert.ThrowsAsync<CoordinationConflictException>(() =>
                store.ExecuteAsync("kept", (engine, _, archived) => engine.Ask(Ask("kept") with { Task = "Something else." }, Sessions, archived), later));
            var since = await store.ArchivedSinceAsync(Now.AddDays(-1));
            var report = await store.ExecuteAsync((engine, _) => engine.UsageReport(DateOnly.FromDateTime(Now.UtcDateTime), _ => true, since), later);
            Assert.Equal(11, Assert.Single(report.ByRequest).TotalTokens);
        } finally {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void OverallOverflowPreservesRepresentableUsageGroups() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Ask(Ask(), Sessions);
        engine.Ask(Ask("other"), Sessions);
        engine.RecordUsage("ask-1", new("wake", "codex", "gpt-6", long.MaxValue, 0, 0, long.MaxValue, "pc", Now), PcHost);
        engine.RecordUsage("other", new("delivery", "claude", "haiku", 1, 0, 0, 1, "pc", Now), PcHost);
        var report = engine.UsageReport(DateOnly.FromDateTime(Now.UtcDateTime), _ => true);
        Assert.Null(report.Total);
        Assert.Equal([long.MaxValue, 1L], report.ByRequest.Select(row => row.InputTokens).ToArray());
        Assert.Equal([1L, long.MaxValue], report.ByKind.Select(row => row.TotalTokens).ToArray());
    }

    [Fact]
    public void NonfiniteOverallCostDoesNotPreventSerializingGroups() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Ask(Ask(), Sessions);
        engine.Ask(Ask("other"), Sessions);
        engine.RecordUsage("ask-1", new("wake", "codex", "gpt-6", 1, 0, 0, 1, "pc", Now, double.MaxValue), PcHost);
        engine.RecordUsage("other", new("delivery", "claude", "haiku", 1, 0, 0, 1, "pc", Now, double.MaxValue), PcHost);
        var report = engine.UsageReport(DateOnly.FromDateTime(Now.UtcDateTime), _ => true);
        Assert.Null(report.Total);
        Assert.Equal(2, report.ByKind.Length);
        Assert.All(report.ByRequest, row => Assert.Equal(double.MaxValue, row.CostUsd));
        Assert.NotEmpty(System.Text.Json.JsonSerializer.Serialize(report));
    }

    [Fact]
    public void UsageIsRecordedOnceAndTotalledByDay() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        engine.Ask(Ask(), Sessions);
        var wake = new CoordinationUsage("wake", "codex", "gpt-6", 1200, 800, 90, 1290, "pc", Now, SessionId: "requester-thread");
        engine.RecordUsage("ask-1", wake, PcHost);
        engine.RecordUsage("ask-1", wake, PcHost);
        engine.RecordUsage("ask-1", new("delivery", "claude", "haiku", 3000, 0, 40, 3040, "pc", Now, 0.004), PcHost);
        engine.RecordUsage("ask-1", new("delivery", "claude", "-synthetic-", 0, 0, 0, 0, "pc", Now, 0d), PcHost);
        Assert.Equal("usage-owner-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.RecordUsage("ask-1", wake with { MachineId = "elsewhere" }, PcHost)).Message);
        Assert.Equal(3, state.Usage["ask-1"].Count);
        var report = engine.UsageReport(DateOnly.FromDateTime(Now.UtcDateTime), _ => true);
        var total = Assert.Single(report.ByRequest);
        Assert.Equal(1, total.UnknownCostCount);
        Assert.Equal(total with { Key = "all" }, report.Total);
        Assert.Equal(1, total.SyntheticCount);
        Assert.Equal((3, 4330L, 0.004), (total.Count, total.TotalTokens, total.CostUsd));
        Assert.Equal(new int?[] { 1, 0, 0 }, report.ByKind.Select(row => row.SyntheticCount).ToArray());
        Assert.Equal(["delivery/claude/-synthetic-", "delivery/claude/haiku", "wake/codex/gpt-6"], report.ByKind.Select(row => row.Key).ToArray());
    }

    [Fact]
    public void AskPolicyIsValidatedAndEditableByPath() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var operator_ = new CoordinationPrincipal("operator", "operator", "unused", ["sample"]);
        var updated = engine.SetPolicyValue(new("ask.questionWaitMinutes", System.Text.Json.JsonDocument.Parse("30").RootElement, 1), operator_);
        Assert.Equal(30, updated.Ask.QuestionWaitMinutes);
        Assert.Equal("invalid-ask-policy", Assert.Throws<CoordinationConflictException>(() =>
            engine.SetPolicyValue(new("ask.codexEffort", System.Text.Json.JsonDocument.Parse("\"extreme\"").RootElement, 2), operator_)).Message);
    }


    [Fact]
    public void AFollowUpForksTheEarlierHelperOnTheSameMachineWithItsOwnOptions() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        var running = engine.Ask(Ask("running"), Sessions);
        StartHelper(engine, running, "running-thread");
        Assert.Equal("ask-continues-running", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("too-early", machine: null!) with { Continues = "running" }, Sessions)).Message);

        Complete(engine, state, "first");
        var followUp = Ask("second", machine: null!) with { Continues = "first", Model = "gpt-6", Effort = "high", Output = "review" };
        var work = engine.Ask(followUp, Sessions);
        Assert.Equal(("mac", "codex"), (work.Request.MachineId, work.Request.RequiredProvider));
        Assert.Equal(new CoordinationHelperOptions("gpt-6", "high", "review", "first", "thread-first"), work.Request.Helper);
        Assert.Same(state.Work["second"], engine.Ask(followUp, Sessions));
        Assert.Equal("request-id-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(followUp with { Effort = "low" }, Sessions)).Message);
        Assert.Equal("ask-continues-machine-conflict", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("third", machine: "pc") with { Continues = "first" }, Sessions)).Message);
        var other = Sessions with { Id = "other-sessions" };
        Assert.Equal("ask-continues-unavailable", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("fourth", machine: null!) with { Continues = "first" }, other)).Message);
    }

    [Fact]
    public void HelperOptionsAreValidatedAndAForkIsNeverSuppliedDirectly() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        Assert.Equal("invalid-helper-options", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("bad-effort") with { Effort = "extreme" }, Sessions)).Message);
        Assert.Equal("invalid-helper-options", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("bad-output") with { Output = "essay" }, Sessions)).Message);
        // A plain ask carries the policy's choice for its kind and provider: engine work on Codex, at high effort.
        Assert.Equal((null, "high"), (engine.Ask(Ask("plain"), Sessions).Request.Helper!.Model, state.Work["plain"].Request.Helper!.Effort));
        Assert.Equal("ultra", engine.Ask(Ask("ultra") with { Model = "gpt-6.1-sol", Effort = "ultra" }, Sessions).Request.Helper!.Effort);

        var request = state.Work["plain"].Request with { Id = "forged", Helper = new(ContinuesRequestId: "plain", ForkSessionId: "someone-else") };
        Assert.Equal("invalid-helper-options", Assert.Throws<CoordinationConflictException>(() => engine.Submit(request, Sessions)).Message);
    }


    [Fact]
    public void AReviewRoutesToAnOfferedProviderAndAFollowUpNeedsTheEarlierProject() {
        var state = CreateState();
        var engine = new CoordinationEngine(state, Now);
        // These machines offer only Codex, so a review that names Claude has nowhere to run.
        Assert.Equal("ask-provider-unavailable", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("claude-review") with { Provider = "claude", Output = "review" }, Sessions)).Message);
        Assert.Equal("codex", engine.Ask(Ask("routed-review") with { Output = "review" }, Sessions).Request.RequiredProvider);

        Complete(engine, state, "first");
        var moved = Sessions with { Projects = ["other"] };
        Assert.Equal("ask-continues-project-denied", Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("second", machine: null!) with { Continues = "first", Project = "other" }, moved)).Message);
        Assert.Equal("macos-shell", engine.Ask(Ask("third", machine: null!) with { Continues = "first" }, Sessions).Request.Capability);
    }
}
