using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IntelligenceX.Chat.App;
using System.Xml.Linq;
using OfficeIMO.MarkdownRenderer;
using Xunit;

namespace IntelligenceX.Chat.App.Tests;

/// <summary>
/// Guards the explicit OfficeIMO markdown runtime contract used by package mode, diagnostics, and transcript preprocessing.
/// </summary>
public sealed class OfficeImoMarkdownRuntimeContractTests {
    /// <summary>
    /// Verifies renderer diagnostics advertise the current minimum supported package version.
    /// </summary>
    [Fact]
    public void DescribeMarkdownRendererContract_ReportsMinimumPublishedVersion() {
        var description = InvokeContractMethod("DescribeMarkdownRendererContract");

        Assert.Contains("OfficeIMO.MarkdownRenderer", description, StringComparison.Ordinal);
        Assert.Contains("expected>=0.2.30", description, StringComparison.Ordinal);
        Assert.Contains("status=", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies markdown diagnostics advertise the preset-capable package floor.
    /// </summary>
    [Fact]
    public void DescribeMarkdownContract_ReportsNormalizationPresetMinimumVersion() {
        var description = InvokeContractMethod("DescribeMarkdownContract");

        Assert.Contains("OfficeIMO.Markdown", description, StringComparison.Ordinal);
        Assert.Contains("expected>=0.6.30", description, StringComparison.Ordinal);
        Assert.Contains("status=", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies DOCX runtime diagnostics advertise the current minimum supported package version.
    /// </summary>
    [Fact]
    public void DescribeWordMarkdownContract_ReportsMinimumPublishedVersion() {
        var description = InvokeContractMethod("DescribeWordMarkdownContract");

        Assert.Contains("OfficeIMO.Word.Markdown", description, StringComparison.Ordinal);
        Assert.Contains("expected>=1.0.13", description, StringComparison.Ordinal);
        Assert.Contains("status=", description, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies the central runtime contract creates the same chat-safe renderer defaults used by the app shell.
    /// </summary>
    [Fact]
    public void CreateTranscriptRendererOptions_EnablesExpectedVisualDefaults() {
        var contractType = typeof(OfficeImoMarkdownRuntimeContract);
        var method = contractType!.GetMethod(
            "CreateTranscriptRendererOptions",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        var options = Assert.IsType<MarkdownRendererOptions>(method!.Invoke(null, null));

        Assert.True(options.Mermaid.Enabled);
        Assert.True(options.Chart.Enabled);
        Assert.True(options.Network.Enabled);
        Assert.False(options.Math.Enabled);
        Assert.False(options.EnableCodeCopyButtons);
        Assert.False(options.EnableTableCopyButtons);
    }

    /// <summary>
    /// Verifies a list nested under a "Label:" item keeps all of its items.
    /// </summary>
    [Fact]
    public void CreateTranscriptRendererOptions_KeepsListNestedUnderColonLabel() {
        const string markdown = "- Affected hosts:\n  - `AD1`\n  - `AD2`\n- Next step";

        var html = MarkdownRenderer.RenderBodyHtml(markdown, OfficeImoMarkdownRuntimeContract.CreateTranscriptRendererOptions());

        Assert.Contains("Affected hosts:<ul>", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies package mode uses one public three-part OfficeIMO release across its direct dependencies.
    /// </summary>
    [Fact]
    public void DirectoryBuildProps_UsesOnePublicOfficeImoRelease() {
        var propsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Directory.Build.props"));
        var props = LoadMsBuildProperties(propsPath);

        var versions = new[] {
            props["OfficeImoMarkdownNuGetVersion"],
            props["OfficeImoMarkdownRendererNuGetVersion"],
            props["OfficeImoMarkdownRendererIntelligenceXNuGetVersion"],
            props["OfficeImoExcelNuGetVersion"],
            props["OfficeImoWordMarkdownNuGetVersion"]
        };
        foreach (var version in versions) {
            Assert.Matches(@"^\d+\.\d+\.\d+$", version);
            Assert.Equal(versions[0], version);
        }
    }

    /// <summary>
    /// Verifies cached-evidence transport markers are stripped and legacy network payloads are upgraded through the shared transcript adapter path.
    /// </summary>
    [Fact]
    public void ApplyTranscriptMarkdownPreProcessors_StripsCachedEvidenceMarkerAndUpgradesNetworkPayload() {
        const string markdown = """
ix:cached-tool-evidence:v1

```json
{
  "nodes": [
    { "id": "forest_ad.evotec.xyz", "label": "Forest: ad.evotec.xyz" }
  ],
  "edges": [
    { "source": "forest_ad.evotec.xyz", "target": "domain_ad.evotec.xyz", "label": "contains" }
  ]
}
```
""";

        var normalized = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);
        normalized = normalized.Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.DoesNotContain("cached-tool-evidence", normalized, System.StringComparison.Ordinal);
        Assert.Contains("```network", normalized, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies cached-evidence visual upgrades are scoped to recognized IX payloads and leave ordinary JSON examples untouched.
    /// </summary>
    [Fact]
    public void ApplyTranscriptMarkdownPreProcessors_UpgradesCachedEvidenceChartAndDataViewPayloadsOnly() {
        const string markdown = """
ix:cached-tool-evidence:v1

```json
{ "type": "bar", "data": { "labels": [ "A" ], "datasets": [ { "label": "Count", "data": [ 1 ] } ] } }
```

```json
{ "kind": "ix_tool_dataview_v1", "rows": [ [ "Server", "Fails" ], [ "AD0", "0" ] ] }
```

Standalone example:

```json
{ "hello": "world" }
```
""";

        var normalized = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);
        normalized = normalized.Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("```chart", normalized, System.StringComparison.Ordinal);
        Assert.Contains("```dataview", normalized, System.StringComparison.Ordinal);
        Assert.Contains("```json", normalized, System.StringComparison.Ordinal);
        Assert.Contains("\"hello\": \"world\"", normalized, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies legacy cached-evidence tool slug bullet headings are normalized through the shared OfficeIMO transcript adapter.
    /// </summary>
    [Fact]
    public void ApplyTranscriptMarkdownPreProcessors_PromotesLegacyToolHeadingBullets() {
        const string markdown = """
[Cached evidence fallback]

Recent evidence:
- eventlog_top_events: ### Top 30 recent events (preview)
""";

        var normalized = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);

        Assert.Contains("Top 30 recent events", normalized, System.StringComparison.Ordinal);
        Assert.DoesNotContain("eventlog_top_events:", normalized, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies duplicate legacy tool slug headings are removed through the shared OfficeIMO transcript adapter.
    /// </summary>
    [Fact]
    public void ApplyTranscriptMarkdownPreProcessors_RemovesDuplicateLegacyToolSlugHeading() {
        const string markdown = """
[Cached evidence fallback]

#### ad_environment_discover
### Active Directory: Environment Discovery
""";

        var normalized = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);

        Assert.DoesNotContain("#### ad_environment_discover", normalized, System.StringComparison.Ordinal);
        Assert.Contains("### Active Directory: Environment Discovery", normalized, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies plain legacy JSON network payloads upgrade through the shared OfficeIMO transcript adapter even without a transport marker.
    /// </summary>
    [Fact]
    public void ApplyTranscriptMarkdownPreProcessors_UpgradesPlainLegacyJsonNetworkFenceWithoutTransportMarker() {
        const string markdown = """
```json
{"nodes":[{"id":"A","label":"Forest: ad.evotec.xyz"}],"edges":[{"source":"forest_ad.evotec.xyz","target":"domain_ad.evotec.xyz","label":"contains"}]}
```
""";

        var normalized = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);

        Assert.Contains("```network", normalized, System.StringComparison.Ordinal);
        Assert.DoesNotContain("```json", normalized, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies the explicit runtime transcript contract stays generic-first for current transcript preparation.
    /// </summary>
    [Fact]
    public void ApplyTranscriptMarkdownPreProcessors_RemainsGenericFirst_ForCurrentTranscriptPreparation() {
        const string markdown = """
```json
{"type":"bar","data":{"labels":["A"],"datasets":[{"label":"Count","data":[1]}]}}
```
""";

        var normalized = OfficeImoMarkdownRuntimeContract.ApplyTranscriptMarkdownPreProcessors(markdown);

        Assert.Contains("```chart", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("```ix-chart", normalized, StringComparison.Ordinal);
    }

    private static string InvokeContractMethod(string methodName) {
        var contractType = typeof(OfficeImoMarkdownRuntimeContract);
        var method = contractType!.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return (string)(method!.Invoke(null, null) ?? string.Empty);
    }

    private static IReadOnlyDictionary<string, string> LoadMsBuildProperties(string propsPath) {
        using var stream = File.OpenRead(propsPath);
        var document = XDocument.Load(stream);
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var propertyGroup in document.Root?.Elements() ?? []) {
            if (!string.Equals(propertyGroup.Name.LocalName, "PropertyGroup", StringComparison.Ordinal)) {
                continue;
            }

            foreach (var property in propertyGroup.Elements()) {
                properties[property.Name.LocalName] = (property.Value ?? string.Empty).Trim();
            }
        }

        return properties;
    }
}
