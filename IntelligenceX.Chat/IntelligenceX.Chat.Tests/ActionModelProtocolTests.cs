using IntelligenceX.Chat.Client;
using Xunit;

namespace IntelligenceX.Chat.Tests;

/// <summary>
/// Tests for assistant action protocol extraction and visible-text normalization.
/// </summary>
public sealed class ActionModelProtocolTests {
    /// <summary>
    /// Ensures pending action protocol blocks are removed from visible text and converted to a concise action summary.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_StripsProtocolAndKeepsVisibleText() {
        const string text = """
                            I can retry this with safer defaults.

                            [Action]
                            ix:action:v1
                            id: act_ad0_sys_top5_bare
                            title: Retry AD0 System top 5 with bare defaults
                            request: Query AD0 System log for top 5 events using default output schema, then summarize key fields.
                            reply: /act act_ad0_sys_top5_bare
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.True(normalized);
        Assert.Single(actions);
        Assert.DoesNotContain("ix:action:v1", cleaned);
        Assert.DoesNotContain("[Action]", cleaned);
        Assert.Equal("act_ad0_sys_top5_bare", actions[0].Id);

        var visible = ActionModelProtocol.MergeVisibleTextWithPendingActions(cleaned, actions);
        Assert.Equal("I can retry this with safer defaults.", visible);
    }

    /// <summary>Verifies that the tools an action needs are read in both forms of the block and stay out of its request.</summary>
    [Theory]
    [InlineData("tools: ad_reset, `ad_unlock`\n", "ad_reset|ad_unlock")]
    [InlineData("tools:\n", "")]
    [InlineData("", "")]
    public void TryStripAndExtractPendingActions_ReadsTheToolsAnActionNeeds(string field, string expected) {
        var body = "id: act_sync\ntitle: Replicate now\nrequest: Pull changes on DC04.\nmutating: true\n" + field + "reply: /act act_sync";
        foreach (var text in new[] { "[Action]\nix:action:v1\n" + body, body }) {
            Assert.True(ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out _));
            var action = Assert.Single(actions);
            Assert.Equal(expected, string.Join('|', action.Tools));
            Assert.Equal(("Pull changes on DC04.", true), (action.Request, action.Mutating));
        }
    }

    /// <summary>Verifies that the optional mutating field is read, and that it stays unknown when the model left it out.</summary>
    [Theory]
    [InlineData("mutating: true\n", true)]
    [InlineData("mutating: false\n", false)]
    [InlineData("", null)]
    public void TryStripAndExtractPendingActions_ReadsWhetherTheActionChangesSomething(string field, bool? expected) {
        var text = "[Action]\nix:action:v1\nid: act_sync\ntitle: Replicate now\nrequest: Pull changes on DC04.\n" + field + "reply: /act act_sync";

        Assert.True(ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out _));

        var action = Assert.Single(actions);
        Assert.Equal(expected, action.Mutating);
        Assert.Equal("Pull changes on DC04.", action.Request);
        Assert.Equal("/act act_sync", action.Reply);
    }

    /// <summary>
    /// Ensures loose action blocks without the [Action]/marker envelope are still stripped and captured.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_StripsLooseActionBlockWithoutEnvelope() {
        const string text = """
                            id
                            act_repl_now
                            title
                            Run fresh AD replication summary now
                            request
                            Execute ad_replication_summary for current forest/domain scope and return current health, failed edges, stale links, and top replication errors.
                            reply
                            /act act_repl_now
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.True(normalized);
        Assert.Single(actions);
        Assert.Equal("act_repl_now", actions[0].Id);
        Assert.Equal(string.Empty, cleaned);

        var visible = ActionModelProtocol.MergeVisibleTextWithPendingActions(cleaned, actions);
        Assert.Contains("Run fresh AD replication summary now", visible, StringComparison.Ordinal);
        Assert.Contains("/act act_repl_now", visible, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ensures a loose action block still says whether it changes something, and that other values stay unknown.
    /// </summary>
    [Theory]
    [InlineData("mutating: true\n", true)]
    [InlineData("mutating\nfalse\n", false)]
    [InlineData("mutating: maybe\n", null)]
    [InlineData("", null)]
    public void TryStripAndExtractPendingActions_KeepsMutabilityOfLooseBlock(string line, bool? expected) {
        Assert.True(ActionModelProtocol.TryStripAndExtractPendingActions("id: one\ntitle: Sync\nrequest: Pull changes.\n" + line + "reply: /act one", out var actions, out _));

        var action = Assert.Single(actions);
        Assert.Equal(("Pull changes.", expected), (action.Request, action.Mutating));
    }

    /// <summary>
    /// Ensures malformed action blocks are still stripped from visible text without exposing invalid follow-up actions.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_StripsMalformedBlocksWithoutCreatingActions() {
        const string text = """
                            We can try a recovery step.

                            [Action]
                            ix:action:v1
                            id: act_missing_reply
                            title: Retry with defaults
                            request: Retry now.

                            Done.
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.True(normalized);
        Assert.Empty(actions);
        Assert.DoesNotContain("ix:action:v1", cleaned);
        Assert.DoesNotContain("[Action]", cleaned);
        Assert.Contains("We can try a recovery step.", cleaned);
        Assert.Contains("Done.", cleaned);
    }

    /// <summary>
    /// Ensures fenced code boundary lines are preserved even when a malformed action marker was seen.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_KeepsFenceBoundariesWhenNoActionsExtracted() {
        const string text = """
                            Keep this code snippet:

                            ```json
                            { "status": "ok" }
                            ```

                            [Action]
                            ix:action:v1
                            id: act_invalid
                            title: Invalid action
                            request: Missing reply on purpose

                            Done.
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.True(normalized);
        Assert.Empty(actions);
        Assert.Contains("```json", cleaned);
        Assert.Contains("{ \"status\": \"ok\" }", cleaned);
        Assert.Contains("```", cleaned);
        Assert.DoesNotContain("ix:action:v1", cleaned);
        Assert.DoesNotContain("[Action]", cleaned);
        Assert.Contains("Done.", cleaned);
    }

    /// <summary>
    /// Ensures action markers inside fenced code blocks are treated as content and not parsed as executable actions.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_IgnoresProtocolInsideCodeFence() {
        const string text = """
                            Keep this snippet as-is:

                            ```text
                            [Action]
                            ix:action:v1
                            id: act_001
                            title: Demo action
                            request: Demo request
                            reply: /act act_001
                            ```
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.False(normalized);
        Assert.Empty(actions);
        Assert.Contains("```text", cleaned);
        Assert.Contains("ix:action:v1", cleaned);
        Assert.Contains("[Action]", cleaned);
    }

    /// <summary>
    /// Ensures overly large assistant payloads short-circuit parsing to keep extraction bounded.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_SkipsParsingWhenInputExceedsBound() {
        var oversized = new string('a', 70000);
        var text = oversized + """

                               [Action]
                               ix:action:v1
                               id: act_oversized
                               title: Oversized parse
                               request: Retry with defaults
                               reply: /act act_oversized
                               """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.False(normalized);
        Assert.Empty(actions);
        Assert.Equal(text.Trim(), cleaned);
        Assert.Contains("ix:action:v1", cleaned);
    }

    /// <summary>
    /// Ensures domain-intent protocol blocks are stripped even when no action cards are present.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_StripsDomainIntentProtocolWithoutActions() {
        const string text = """
                            We need one quick scope selection.

                            [DomainIntent]
                            ix:domain-intent-choice:v1
                            choice: 1|2
                            option_1: ad_domain
                            option_2: public_domain

                            selection_map:
                            1: ad_domain
                            2: public_domain

                            [DomainIntent]
                            ix:domain-intent:v1
                            family: ad_domain|public_domain
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.True(normalized);
        Assert.Empty(actions);
        Assert.DoesNotContain("[DomainIntent]", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ix:domain-intent", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("We need one quick scope selection.", cleaned);
    }

    /// <summary>
    /// Ensures domain-intent protocol is removed while still preserving actionable card extraction.
    /// </summary>
    [Fact]
    public void TryStripAndExtractPendingActions_StripsDomainIntentProtocolAndKeepsActionExtraction() {
        const string text = """
                            Scope is ambiguous; choose one.

                            [DomainIntent]
                            ix:domain-intent-choice:v1
                            choice: 1|2
                            option_1: ad_domain
                            option_2: public_domain

                            [Action]
                            ix:action:v1
                            id: act_domain_scope_ad
                            title: ad_domain
                            request: {"ix_domain_scope":{"family":"ad_domain"}}
                            reply: /act act_domain_scope_ad
                            """;

        var normalized = ActionModelProtocol.TryStripAndExtractPendingActions(text, out var actions, out var cleaned);

        Assert.True(normalized);
        Assert.Single(actions);
        Assert.Equal("act_domain_scope_ad", actions[0].Id);
        Assert.DoesNotContain("[DomainIntent]", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ix:domain-intent", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[Action]", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ix:action:v1", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Scope is ambiguous; choose one.", cleaned);
    }
}
