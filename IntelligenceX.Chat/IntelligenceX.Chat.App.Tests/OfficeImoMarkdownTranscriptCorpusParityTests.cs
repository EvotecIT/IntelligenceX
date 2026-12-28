using System;
using System.IO;
using IntelligenceX.Chat.App;
using IntelligenceX.Chat.ExportArtifacts;
using OfficeIMO.Markdown;
using OfficeIMO.MarkdownRenderer;
using Xunit;

namespace IntelligenceX.Chat.App.Tests;

/// <summary>
/// Verifies the IX runtime/render and export seams stay aligned with the explicit OfficeIMO corpus fixtures.
/// </summary>
public sealed class OfficeImoMarkdownTranscriptCorpusParityTests {
    /// <summary>
    /// Verifies transcript pre-processing matches the explicit OfficeIMO transcript preset
    /// for the mixed visual transcript corpus.
    /// </summary>
    [Fact]
    public void IxCompatibilityTranscriptVisualPack_PreProcessorsUpgradeVisualFences() {
        string markdown = LoadOfficeImoCorpusFixture("ix-compat-transcript-visual-pack.md");

        var actual = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);

        Assert.Contains("```chart", actual, StringComparison.Ordinal);
        Assert.Contains("```mermaid", actual, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"Broken\"", actual, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies transcript rendering matches the explicit OfficeIMO transcript preset
    /// for the mixed visual transcript corpus.
    /// </summary>
    [Fact]
    public void IxCompatibilityTranscriptVisualPack_RendersVisuals() {
        string markdown = LoadOfficeImoCorpusFixture("ix-compat-transcript-visual-pack.md");
        var actual = MarkdownRenderer.RenderBodyHtml(markdown, OfficeImoMarkdownRuntimeContract.CreateTranscriptRendererOptions());

        Assert.Contains("data-omd-fence-language=\"chart\"", actual, StringComparison.Ordinal);
        Assert.Contains("class=\"mermaid\"", actual, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies transcript rendering matches the explicit OfficeIMO transcript preset
    /// for the chart-heavy transcript corpus.
    /// </summary>
    [Fact]
    public void IxCompatibilityTranscriptChartSuite_RendersVisuals() {
        string markdown = LoadOfficeImoCorpusFixture("ix-compat-transcript-chart-suite.md");
        var actual = MarkdownRenderer.RenderBodyHtml(markdown, OfficeImoMarkdownRuntimeContract.CreateTranscriptRendererOptions());

        Assert.Contains("data-omd-fence-language=\"chart\"", actual, StringComparison.Ordinal);
        Assert.Contains("class=\"mermaid\"", actual, StringComparison.Ordinal);
        Assert.Contains("omd-visual omd-chart", actual, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies portable markdown export stays aligned with the explicit OfficeIMO generic semantic-fence preparation.
    /// </summary>
    [Fact]
    public void SourceDerivedCachedEvidenceVisualCorpus_PortableExportUsesGenericFences() {
        string markdown = LoadOfficeImoCorpusFixture("ix-source-derived-cached-evidence-visuals.md");
        var actual = TranscriptMarkdownContract.PrepareTranscriptMarkdownForPortableExport(markdown);

        Assert.Contains("```chart", actual, StringComparison.Ordinal);
        Assert.Contains("```dataview", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("```ix-chart", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("```ix-dataview", actual, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"Count\"", actual, StringComparison.Ordinal);
    }

    private static string LoadOfficeImoCorpusFixture(string name) {
        var path = Path.Combine(GetAppTestsProjectRoot(), "Fixtures", "Compatibility", name);
        return File.ReadAllText(path);
    }

    private static string GetAppTestsProjectRoot() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null) {
            string candidate = Path.Combine(dir.FullName, "IntelligenceX.Chat.App.Tests.csproj");
            if (File.Exists(candidate)) {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate IntelligenceX.Chat.App.Tests project root from test runtime base directory.");
    }
}
