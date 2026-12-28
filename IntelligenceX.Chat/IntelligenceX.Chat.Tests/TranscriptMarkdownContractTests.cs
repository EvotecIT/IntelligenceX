using System;
using IntelligenceX.Chat.ExportArtifacts;
using Xunit;

namespace IntelligenceX.Chat.Tests;

/// <summary>
/// Verifies the shared transcript markdown contract used across render and export paths.
/// </summary>
public sealed class TranscriptMarkdownContractTests {
    /// <summary>
    /// Ensures export preparation removes cached-evidence transport markers while preserving content
    /// and collapsing the blank-line gap they leave behind.
    /// </summary>
    [Fact]
    public void PrepareTranscriptMarkdownForExport_RemovesCachedEvidenceMarkers() {
        const string markdown = """
            # Transcript

            [Cached evidence fallback]
            ix:cached-tool-evidence:v1


            ### Result
            """;

        var normalized = TranscriptMarkdownContract.PrepareTranscriptMarkdownForExport(markdown)
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.DoesNotContain("ix:cached-tool-evidence:v1", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cached evidence fallback", normalized, StringComparison.Ordinal);
        Assert.Contains("### Result", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n\n", normalized, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ensures transcript export uses generic semantic visual fence languages.
    /// </summary>
    [Fact]
    public void PrepareTranscriptMarkdownForExport_UsesGenericVisualFenceLanguages() {
        const string markdown = """
            ix:cached-tool-evidence:v1

            ```json
            {"type":"bar","data":{"labels":["A"],"datasets":[{"label":"Count","data":[1]}]}}
            ```

            ```json
            {"nodes":[{"id":"A","label":"Forest: ad.evotec.xyz"}],"edges":[{"source":"A","target":"B","label":"contains"}]}
            ```

            ```json
            {"kind":"ix_tool_dataview_v1","rows":[["Server","Fails"],["AD0","0"]]}
            ```
            """;

        var normalized = TranscriptMarkdownContract.PrepareTranscriptMarkdownForExport(markdown)
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.DoesNotContain("ix:cached-tool-evidence:v1", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("```chart", normalized, StringComparison.Ordinal);
        Assert.Contains("```network", normalized, StringComparison.Ordinal);
        Assert.Contains("```dataview", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("```ix-chart", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("```ix-network", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("```ix-dataview", normalized, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ensures a chart keeps the rest of its opening line, which says what it is.
    /// </summary>
    [Fact]
    public void PrepareTranscriptMarkdown_KeepsDrawnVisualsAsTheyAre() {
        const string chart = "```chartforgex chart v1\ntitle \"Failed logons\"\nlabels \"Mon\" \"Tue\"\nseries \"DC01\" type bar values 12 30\n```";
        const string network = "```mermaid\nflowchart LR\n  dc1[\"DC01\"] -->|replicates to| dc2[\"DC02\"]\n```";

        foreach (var prepared in new[] {
                     TranscriptMarkdownContract.PrepareMessageBody(chart + "\n\n" + network),
                     TranscriptMarkdownContract.PrepareTranscriptMarkdownForExport(chart + "\n\n" + network)
                 }) {
            var normalized = prepared.Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Contains(chart, normalized, StringComparison.Ordinal);
            Assert.Contains(network, normalized, StringComparison.Ordinal);
        }
    }
}
