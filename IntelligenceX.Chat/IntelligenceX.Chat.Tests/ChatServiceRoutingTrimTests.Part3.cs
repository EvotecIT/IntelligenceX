using System;
using System.IO;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Service;
using Xunit;

namespace IntelligenceX.Chat.Tests;

public sealed partial class ChatServiceRoutingTrimTests {
    [Fact]
    public void ExtractPrimaryUserRequest_ReturnsEmptyForAllCodeMessages() {
        var input = """
            ```powershell
            Get-EventLog -LogName System
            ```
            """;

        var result = ExtractPrimaryUserRequestMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.Equal(string.Empty, text);
    }

    [Fact]
    public void ExtractIntentUserText_RemovesFenceMarkersButKeepsContent() {
        var input = """
            ```powershell
            Get-EventLog -LogName System
            ```
            """;

        var result = ExtractIntentUserTextMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.Contains("Get-EventLog -LogName System", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("```", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtractPrimaryUserRequest_UsesStructuredContinuationContractFollowUp() {
        var input = """
            ix:continuation:v1
            enabled: true
            intent_anchor: Run forest-wide replication and LDAP diagnostics.
            follow_up: Keep going with the same scope and include AD2.
            """;

        var result = ExtractPrimaryUserRequestMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.Equal("Keep going with the same scope and include AD2.", text);
    }

    [Fact]
    public void ExtractPrimaryUserRequest_UsesStructuredContinuationContractFollowUp_WhenContractIsWrappedInMarkdownQuoteAndFence() {
        var input = """
            > ```yaml
            > ix:continuation:v1
            > enabled: true
            > intent_anchor: Run forest-wide replication and LDAP diagnostics.
            > follow_up: Keep going with the same scope and include AD2.
            > ```
            """;

        var result = ExtractPrimaryUserRequestMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.Equal("Keep going with the same scope and include AD2.", text);
    }

    [Fact]
    public void ExtractPrimaryUserRequest_DoesNotActivateStructuredContractWhenNonWrapperPrefixAppearsBeforeMarker() {
        var input = """
            Please continue this work:
            ```yaml
            ix:continuation:v1
            enabled: true
            intent_anchor: Run forest-wide replication and LDAP diagnostics.
            follow_up: Keep going with the same scope and include AD2.
            ```
            """;

        var result = ExtractPrimaryUserRequestMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.Contains("Please continue this work:", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Keep going with the same scope and include AD2.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractPrimaryUserRequest_DoesNotActivateStructuredContractWhenPunctuationPrefaceAppearsBeforeMarker() {
        var input = """
            ---
            ix:continuation:v1
            enabled: true
            intent_anchor: Run forest-wide replication and LDAP diagnostics.
            follow_up: Keep going with the same scope and include AD2.
            """;

        var result = ExtractPrimaryUserRequestMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.StartsWith("---", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep going with the same scope and include AD2.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractIntentUserText_UsesStructuredContinuationContractIntentAnchor() {
        var input = """
            ix:continuation:v1
            enabled: true
            intent_anchor: Run forest-wide replication and LDAP diagnostics.
            follow_up: Keep going with the same scope and include AD2.
            """;

        var result = ExtractIntentUserTextMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.Equal("Run forest-wide replication and LDAP diagnostics.", text);
    }

    [Fact]
    public void ExtractIntentUserText_NormalizesStructuredIntentAnchorLikePlainIntent() {
        const string anchor = "Please run ```replication``` diagnostics and `LDAP` checks.";
        var structuredInput = """
            ix:continuation:v1
            enabled: true
            intent_anchor: "Please run ```replication``` diagnostics and `LDAP` checks."
            follow_up: run now
            """;

        var structuredResult = ExtractIntentUserTextMethod.Invoke(null, new object?[] { structuredInput });
        var plainResult = ExtractIntentUserTextMethod.Invoke(null, new object?[] { anchor });
        var structuredText = Assert.IsType<string>(structuredResult);
        var plainText = Assert.IsType<string>(plainResult);

        Assert.Equal(plainText, structuredText);
        Assert.DoesNotContain("```", structuredText, StringComparison.Ordinal);
        Assert.DoesNotContain("`", structuredText, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractPrimaryUserRequest_DoesNotActivateStructuredContractForIncidentalMarkerMention() {
        var input = """
            Please document what ix:continuation:v1 means in our prompt schema.
            enabled: true
            intent_anchor: Run forest-wide replication and LDAP diagnostics.
            follow_up: run now
            """;

        var result = ExtractPrimaryUserRequestMethod.Invoke(null, new object?[] { input });
        var text = Assert.IsType<string>(result);

        Assert.NotEqual("run now", text);
        Assert.Contains("Please document what ix:continuation:v1 means", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExpandContinuationUserRequest_IncludesLastIntent() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        session.RememberUserIntentForTesting("thread-001", "Please run forest-wide replication and LDAP diagnostics.");
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-001", "run now");

        Assert.Contains("forest-wide replication", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Follow-up:", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("run now", expanded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExpandContinuationUserRequest_ForceContinuationFollowUpBypassesShapeGate() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        session.RememberUserIntentForTesting("thread-force-follow-up", "Run forest-wide replication and LDAP diagnostics.");
        var expanded = session.ExpandContinuationUserRequestForTesting(
            "thread-force-follow-up",
            "keep going with the same diagnostics scope across all domain controllers and include AD2 evidence",
            forceContinuationFollowUp: true);

        Assert.Contains("Run forest-wide replication", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Follow-up:", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("include AD2 evidence", expanded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveFollowUpTurnClassification_DoesNotMarkCompactForContractWithoutExpansion() {
        var (continuationFollowUpTurn, compactFollowUpTurn) = ChatServiceSession.ResolveFollowUpTurnClassificationForTesting(
            continuationContractDetected: true,
            hasStructuredContinuationContext: true,
            userRequest: "Please run a full forest replication and LDAP diagnostics sweep across every domain controller and include a clear matrix.",
            routedUserRequest: "Please run a full forest replication and LDAP diagnostics sweep across every domain controller and include a clear matrix.");

        Assert.False(continuationFollowUpTurn);
        Assert.False(compactFollowUpTurn);
    }

    [Fact]
    public void ResolveFollowUpTurnClassification_DoesNotMarkCompactForLexicalCompactContractWithoutExpansion() {
        var (continuationFollowUpTurn, compactFollowUpTurn) = ChatServiceSession.ResolveFollowUpTurnClassificationForTesting(
            continuationContractDetected: true,
            hasStructuredContinuationContext: true,
            userRequest: "run now",
            routedUserRequest: "run now");

        Assert.False(continuationFollowUpTurn);
        Assert.False(compactFollowUpTurn);
    }

    [Theory]
    [InlineData("run now")]
    [InlineData("go ahead")]
    [InlineData("go ahead?")]
    [InlineData("開始")]
    public void ResolveFollowUpTurnClassification_DoesNotMarkCompactWithoutStructuredContext_ForShortFreshIntent(string userRequest) {
        var (continuationFollowUpTurn, compactFollowUpTurn) = ChatServiceSession.ResolveFollowUpTurnClassificationForTesting(
            continuationContractDetected: false,
            hasStructuredContinuationContext: false,
            userRequest: userRequest,
            routedUserRequest: userRequest);

        Assert.False(continuationFollowUpTurn);
        Assert.False(compactFollowUpTurn);
    }

    [Theory]
    [InlineData("go ahead")]
    [InlineData("go ahead?")]
    public void ResolveRoutingPreludeForTesting_DoesNotCreateStructuredContinuationContextForLiteralConfirmationWithoutPendingState(string userRequest) {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        var result = session.ResolveRoutingPreludeForTesting("thread-literal-confirmation-no-pending", userRequest);

        Assert.Equal(userRequest, result.UserRequest);
        Assert.Equal(userRequest, result.RoutedUserRequest);
        Assert.False(result.ContinuationExpandedFromContext);
        Assert.False(result.HasStructuredContinuationContext);
        Assert.False(result.ContinuationFollowUpTurn);
        Assert.False(result.CompactFollowUpTurn);
    }

    [Fact]
    public void ResolveFollowUpTurnClassification_MarksCompactWithStructuredContext_ForShortFollowUpShape() {
        var (continuationFollowUpTurn, compactFollowUpTurn) = ChatServiceSession.ResolveFollowUpTurnClassificationForTesting(
            continuationContractDetected: false,
            hasStructuredContinuationContext: true,
            userRequest: "run now",
            routedUserRequest: "run now");

        Assert.False(continuationFollowUpTurn);
        Assert.True(compactFollowUpTurn);
    }

    [Fact]
    public void ExpandContinuationUserRequest_DoesNotInjectIntentForPassiveCompactAckWithSymbolCue() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        session.RememberUserIntentForTesting("thread-passive-ack", "Please run forest-wide replication and LDAP diagnostics.");
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-passive-ack", "ok to dziala ;)");

        Assert.Equal("ok to dziala ;)", expanded);
    }

    [Fact]
    public void ExpandContinuationUserRequestForTesting_ThrowsWhenThreadIdIsNull() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        var ex = Assert.Throws<ArgumentNullException>(() => session.ExpandContinuationUserRequestForTesting(null!, "run now"));
        Assert.Equal("threadId", ex.ParamName);
    }

    [Fact]
    public void RememberUserIntentForTesting_ThrowsWhenUserRequestIsNull() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        var ex = Assert.Throws<ArgumentNullException>(() => session.RememberUserIntentForTesting("thread-001", null!));
        Assert.Equal("userRequest", ex.ParamName);
    }

    [Fact]
    public void RememberPendingActionsForTesting_ThrowsWhenAssistantReplyIsNull() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();

        var ex = Assert.Throws<ArgumentNullException>(() => session.RememberPendingActionsForTesting("thread-001", null!));
        Assert.Equal("assistantReply", ex.ParamName);
    }

    [Fact]
    public void ExpandContinuationUserRequest_ResolvesActCommandToPendingActionRequest() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        var assistantDraft = """
            Pick one:

            [Action]
            ix:action:v1
            id: act_001
            title: Run forest probe
            request: Run the forest-wide replication and LDAP diagnostics now.
            reply: /act act_001
            """;

        session.RememberPendingActionsForTesting("thread-001", assistantDraft);
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-001", "/act act_001");

        Assert.Contains("forest-wide replication", expanded, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ensures loose pending-action blocks (without ix:action marker envelope) can still be selected via /act.
    /// </summary>
    [Fact]
    public void ExpandContinuationUserRequest_ResolvesActCommandFromLoosePendingActionBlock() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        var assistantDraft = """
            id
            act_repl_now
            title
            Run fresh AD replication summary now
            request
            Execute ad_replication_summary for current forest/domain scope and return current health, failed edges, stale links, and top replication errors.
            reply
            /act act_repl_now
            """;

        session.RememberPendingActionsForTesting("thread-001", assistantDraft);
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-001", "/act act_repl_now");

        Assert.Contains("ad_replication_summary", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ix_action_selection", expanded, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("true", "\"mutating\":true")]
    [InlineData("false", "\"mutating\":false")]
    public void ExpandContinuationUserRequest_KeepsMutabilityOfLoosePendingActionBlock(string value, string expected) {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        session.RememberPendingActionsForTesting("thread-001", $"id: act_one\ntitle: 同期\nrequest: Pull changes on DC04.\nmutating: {value}\nreply: /act act_one");

        var expanded = session.ExpandContinuationUserRequestForTesting("thread-001", "/act act_one");

        Assert.Contains(expected, expanded, StringComparison.Ordinal);
        Assert.DoesNotContain("mutating: ", expanded, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("length", true)]
    [InlineData("content_filter", false)]
    public void AppendTurnCompletionNotice_BlamesTheContextOnlyWhenItRanOut(string reason, bool context) {
        var turn = new IntelligenceX.OpenAI.AppServer.Models.TurnInfo("t", null, "incomplete", [], [], new IntelligenceX.Json.JsonObject().Add("finish_reason", reason), null, null);

        var text = ChatServiceSession.AppendTurnCompletionNotice("Draft", turn);

        Assert.Equal(context, text.Contains("larger context", StringComparison.Ordinal));
        Assert.Equal(!context, text.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public void ExpandContinuationUserRequest_ResolvesMultiLinePendingActionRequest() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        var assistantDraft = """
            [Action]
            ix:action:v1
            id: act_001
            title: Run forest probe
            request: Run the forest-wide replication and LDAP diagnostics now.
            Also capture the top 5 errors from System log.
            reply: /act act_001
            """;

        session.RememberPendingActionsForTesting("thread-001", assistantDraft);
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-001", "/act act_001");

        Assert.Contains("forest-wide replication", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("top 5 errors", expanded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExpandContinuationUserRequest_ResolvesOrdinalSelectionToSecondPendingAction() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        var assistantDraft = """
            [Action]
            ix:action:v1
            id: act_001
            title: First
            request: Do first thing.
            reply: /act act_001

            [Action]
            ix:action:v1
            id: act_002
            title: Second
            request: Do second thing.
            reply: /act act_002
            """;

        session.RememberPendingActionsForTesting("thread-002", assistantDraft);
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-002", "2");

        Assert.Contains("second thing", expanded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExpandContinuationUserRequest_DoesNotResolveOrdinalWhenMessageIsNotASelection() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        var assistantDraft = """
            [Action]
            ix:action:v1
            id: act_001
            title: First
            request: Do first thing.
            reply: /act act_001

            [Action]
            ix:action:v1
            id: act_002
            title: Second
            request: Do second thing.
            reply: /act act_002
            """;

        session.RememberPendingActionsForTesting("thread-002", assistantDraft);
        var input = "2 servers are down";
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-002", input);

        Assert.Equal(input, expanded);
    }

    [Fact]
    public void ExpandContinuationUserRequest_DoesNotTreatIdentityAsIdField() {
        var session = ChatServiceTestSessionFactory.CreateIsolatedSession();
        var assistantDraft = """
            [Action]
            ix:action:v1
            identity: act_001
            title: Run forest probe
            request: Run the forest-wide replication and LDAP diagnostics now.
            reply: /act act_001
            """;

        session.RememberPendingActionsForTesting("thread-001", assistantDraft);
        var expanded = session.ExpandContinuationUserRequestForTesting("thread-001", "/act act_001");

        Assert.DoesNotContain("ix:action-selection:v1", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/act act_001", expanded);
    }

    [Fact]
    public void TryValidateChatRequestOptions_RejectsOutOfRangeTemperature() {
        var invokeArgs = new object?[] {
            new ChatRequestOptions { Temperature = 2.01d },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal("temperature must be between 0 and 2.", Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void TryValidateChatRequestOptions_AcceptsValidTemperature() {
        var invokeArgs = new object?[] {
            new ChatRequestOptions { Temperature = 1.5d },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.True(result);
        Assert.Null(invokeArgs[1]);
    }

    [Theory]
    [InlineData(0, "maxToolRounds must be between 1 and 256.")]
    [InlineData(257, "maxToolRounds must be between 1 and 256.")]
    public void TryValidateChatRequestOptions_RejectsOutOfRangeMaxToolRounds(int maxToolRounds, string expectedError) {
        var invokeArgs = new object?[] {
            new ChatRequestOptions { MaxToolRounds = maxToolRounds },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(expectedError, Assert.IsType<string>(invokeArgs[1]));
    }

    [Theory]
    [InlineData(-1, "turnTimeoutSeconds must be between 0 and 3600.")]
    [InlineData(3601, "turnTimeoutSeconds must be between 0 and 3600.")]
    public void TryValidateChatRequestOptions_RejectsOutOfRangeTurnTimeout(int turnTimeoutSeconds, string expectedError) {
        var invokeArgs = new object?[] {
            new ChatRequestOptions { TurnTimeoutSeconds = turnTimeoutSeconds },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(expectedError, Assert.IsType<string>(invokeArgs[1]));
    }

    [Theory]
    [InlineData(-1, "toolTimeoutSeconds must be between 0 and 3600.")]
    [InlineData(3601, "toolTimeoutSeconds must be between 0 and 3600.")]
    public void TryValidateChatRequestOptions_RejectsOutOfRangeToolTimeout(int toolTimeoutSeconds, string expectedError) {
        var invokeArgs = new object?[] {
            new ChatRequestOptions { ToolTimeoutSeconds = toolTimeoutSeconds },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(expectedError, Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void TryValidateChatRequestOptions_AcceptsBoundaryRoundsAndTimeouts() {
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                MaxToolRounds = 256,
                TurnTimeoutSeconds = 0,
                ToolTimeoutSeconds = 3600
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.True(result);
        Assert.Null(invokeArgs[1]);
    }

    [Fact]
    public void TryValidateChatRequestOptions_RejectsInvalidParallelToolMode() {
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                ParallelToolMode = "parallelize_everything"
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(
            "parallelToolMode must be one of: auto, force_serial, allow_parallel.",
            Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void BuildSessionLaneQueuedStatusMessage_FormatsQueuePositionSafely() {
        var message = ChatServiceSession.BuildSessionLaneQueuedStatusMessage(queuePosition: 0);

        Assert.Equal("Queued turn request (1 in session lane).", message);
    }

    [Fact]
    public void BuildSessionLaneQueuedHeartbeatStatusMessage_FormatsElapsedAndPositionSafely() {
        var message = ChatServiceSession.BuildSessionLaneQueuedHeartbeatStatusMessage(queuePosition: -3, elapsedSeconds: 0);

        Assert.Equal("Still queued in session lane (1 in session lane, waiting 1s).", message);
    }

    [Fact]
    public void BuildGlobalLaneWaitingHeartbeatStatusMessage_FormatsElapsedSafely() {
        var message = ChatServiceSession.BuildGlobalLaneWaitingHeartbeatStatusMessage(elapsedSeconds: 0);

        Assert.Equal("Still waiting for global execution lane (1s elapsed).", message);
    }

    [Fact]
    public void BuildGlobalLaneAcquiredStatusMessage_KeepsCompatibilityForShortWait() {
        var immediate = ChatServiceSession.BuildGlobalLaneAcquiredStatusMessage(waitedSeconds: 1);
        var delayed = ChatServiceSession.BuildGlobalLaneAcquiredStatusMessage(waitedSeconds: 3);

        Assert.Equal("Global execution lane acquired.", immediate);
        Assert.Equal("Global execution lane acquired after 3s wait.", delayed);
    }

    [Fact]
    public void ShouldClassifyTurnTimeoutCancellation_RequiresConfiguredTimeoutAndMarkedRunTimeout() {
        var classified = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 30,
            runTurnTimeoutCancellationMarked: true,
            runCancellationRequested: false,
            sessionCancellationRequested: false,
            exceptionCancellationToken: new CancellationToken(canceled: true));

        Assert.True(classified);
    }

    [Fact]
    public void ShouldClassifyTurnTimeoutCancellation_DoesNotClassifyClientOrSessionCancellation() {
        var clientCanceled = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 30,
            runTurnTimeoutCancellationMarked: true,
            runCancellationRequested: true,
            sessionCancellationRequested: false,
            exceptionCancellationToken: new CancellationToken(canceled: true));
        var sessionCanceled = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 30,
            runTurnTimeoutCancellationMarked: true,
            runCancellationRequested: false,
            sessionCancellationRequested: true,
            exceptionCancellationToken: new CancellationToken(canceled: true));

        Assert.False(clientCanceled);
        Assert.False(sessionCanceled);
    }

    [Fact]
    public void ShouldClassifyTurnTimeoutCancellation_DoesNotClassifyWhenRunTimeoutWasNotMarked() {
        var classified = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 30,
            runTurnTimeoutCancellationMarked: false,
            runCancellationRequested: false,
            sessionCancellationRequested: false,
            exceptionCancellationToken: new CancellationToken(canceled: true));

        Assert.False(classified);
    }

    [Fact]
    public void ShouldClassifyTurnTimeoutCancellation_DoesNotClassifyWhenExceptionTokenIsNotCanceled() {
        using var notCanceled = new CancellationTokenSource();
        var classified = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 30,
            runTurnTimeoutCancellationMarked: true,
            runCancellationRequested: false,
            sessionCancellationRequested: false,
            exceptionCancellationToken: notCanceled.Token);

        Assert.False(classified);
    }

    [Fact]
    public void ShouldClassifyTurnTimeoutCancellation_DoesNotClassifyWhenExceptionTokenIsDefault() {
        var classified = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 30,
            runTurnTimeoutCancellationMarked: true,
            runCancellationRequested: false,
            sessionCancellationRequested: false,
            exceptionCancellationToken: default);

        Assert.False(classified);
    }

    [Fact]
    public void ShouldClassifyTurnTimeoutCancellation_DoesNotClassifyWhenTimeoutIsDisabled() {
        var classified = ChatServiceSession.ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: 0,
            runTurnTimeoutCancellationMarked: true,
            runCancellationRequested: false,
            sessionCancellationRequested: false,
            exceptionCancellationToken: new CancellationToken(canceled: true));

        Assert.False(classified);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("force_serial")]
    [InlineData("serial")]
    [InlineData("allow_parallel")]
    [InlineData("allow-parallel")]
    [InlineData("on")]
    [InlineData("off")]
    public void TryValidateChatRequestOptions_AcceptsCanonicalAndAliasParallelToolModeValues(string parallelToolMode) {
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                ParallelToolMode = parallelToolMode
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.True(result);
        Assert.Null(invokeArgs[1]);
    }

    [Theory]
    [InlineData(-1, "maxCandidateTools must be between 0 and 256.")]
    [InlineData(257, "maxCandidateTools must be between 0 and 256.")]
    public void TryValidateChatRequestOptions_RejectsOutOfRangeMaxCandidateTools(int maxCandidateTools, string expectedError) {
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                MaxCandidateTools = maxCandidateTools
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(expectedError, Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void TryValidateChatRequestOptions_AcceptsBoundaryMaxCandidateTools() {
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                MaxCandidateTools = 256
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.True(result);
        Assert.Null(invokeArgs[1]);
    }

    [Fact]
    public void TryValidateChatRequestOptions_RejectsSelectorArraysExceedingEntryLimit() {
        var entries = new string[ChatRequestOptionLimits.MaxToolSelectors + 1];
        for (var i = 0; i < entries.Length; i++) {
            entries[i] = "dnsclientx_query";
        }

        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                EnabledTools = entries
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(
            $"enabledTools must include at most {ChatRequestOptionLimits.MaxToolSelectors} entries.",
            Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void TryValidateChatRequestOptions_RejectsSelectorEntriesExceedingLengthLimit() {
        var longEntry = new string('x', ChatRequestOptionLimits.MaxToolSelectorLength + 1);
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                DisabledPackIds = new[] { longEntry }
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(
            $"disabledPackIds entries must be at most {ChatRequestOptionLimits.MaxToolSelectorLength} characters.",
            Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void TryValidateChatRequestOptions_RejectsWhitespaceOnlySelectorEntriesExceedingLengthLimit() {
        var whitespaceEntry = new string(' ', ChatRequestOptionLimits.MaxToolSelectorLength + 1);
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                EnabledTools = new[] { whitespaceEntry }
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.False(result);
        Assert.Equal(
            $"enabledTools entries must be at most {ChatRequestOptionLimits.MaxToolSelectorLength} characters.",
            Assert.IsType<string>(invokeArgs[1]));
    }

    [Fact]
    public void TryValidateChatRequestOptions_AcceptsSelectorWhitespaceEntriesForExplicitEmptySemantics() {
        var invokeArgs = new object?[] {
            new ChatRequestOptions {
                EnabledTools = new[] { "  ", "\t" },
                EnabledPackIds = new[] { "" }
            },
            null
        };

        var result = Assert.IsType<bool>(TryValidateChatRequestOptionsMethod.Invoke(null, invokeArgs));
        Assert.True(result);
        Assert.Null(invokeArgs[1]);
    }
}
