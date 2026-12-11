using IntelligenceX.Chat.App;
using Xunit;

namespace IntelligenceX.Chat.App.Tests;

/// <summary>
/// Covers reasoning effort normalization for local provider profiles.
/// </summary>
public sealed class MainWindowLocalProviderReasoningEffortTests {
    /// <summary>Compatible bridges keep provider-default reasoning even on a saved profile.</summary>
    [Theory]
    [InlineData("https://anthropic.example.org/v1", false)]
    [InlineData("https://gemini.example.org/v1", false)]
    [InlineData("https://manual.example.org/v1", true)]
    public void CompatibleBridgeSupport(string url, bool expected) {
        Assert.Equal(expected, MainWindow.SupportsLocalProviderReasoningControls("compatible-http", url));
    }

    /// <summary>
    /// Ensures current Codex effort levels survive normalization and unknown values clear the override.
    /// </summary>
    [Theory]
    [InlineData("xhigh", "xhigh")]
    [InlineData("X-High", "xhigh")]
    [InlineData("max", "max")]
    [InlineData(" Ultra ", "ultra")]
    [InlineData(" Persistent ", "persistent")]
    [InlineData("extreme", "")]
    public void NormalizeLocalProviderReasoningEffort_KeepsSupportedLevels(string input, string expected) {
        Assert.Equal(expected, MainWindow.NormalizeLocalProviderReasoningEffort(input));
    }
}
