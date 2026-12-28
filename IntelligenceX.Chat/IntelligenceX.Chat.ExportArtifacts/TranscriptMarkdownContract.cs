using System;
using System.Collections.Generic;
using System.IO;
using OfficeIMO.Markdown;
using OfficeIMO.MarkdownRenderer;
using OfficeIMO.MarkdownRenderer.IntelligenceX;

namespace IntelligenceX.Chat.ExportArtifacts;

/// <summary>
/// Shared transcript markdown preparation contract used by export and DOCX flows
/// against the published OfficeIMO markdown transcript-preparation APIs.
/// </summary>
public static class TranscriptMarkdownContract {
    private static readonly MarkdownInputNormalizationOptions BodyRepairs = CreateRepairs(separateOrderedListItems: true);
    private static readonly MarkdownInputNormalizationOptions ExportRepairs = CreateRepairs(separateOrderedListItems: false);

    /// <summary>
    /// Applies the shared transcript markdown body preparation contract.
    /// </summary>
    public static string PrepareMessageBody(string? markdown) {
        var value = markdown ?? string.Empty;
        if (value.Length == 0) {
            return string.Empty;
        }

        return MarkdownInputNormalizer.Normalize(value, BodyRepairs);
    }

    /// <summary>
    /// Prepares transcript markdown for markdown export by applying shared normalization, removing transport markers,
    /// and collapsing duplicate blank lines.
    /// </summary>
    public static string PrepareTranscriptMarkdownForExport(string? markdown) {
        var withoutMarkers = StripCachedEvidenceTransportMarkers(markdown);
        if (string.IsNullOrEmpty(withoutMarkers)) {
            return string.Empty;
        }

        return MarkdownDocument.Parse(MarkdownInputNormalizer.Normalize(withoutMarkers, ExportRepairs), CreateExportLoadOptions())
            .ToMarkdown(MarkdownSaveOptions.CreateOfficeIMOProfile())
            .TrimEnd();
    }

    /// <summary>
    /// Prepares transcript markdown for portable markdown export by applying shared normalization,
    /// removing transport markers, and preferring generic semantic visual fence languages.
    /// </summary>
    public static string PrepareTranscriptMarkdownForPortableExport(string? markdown) {
        return PrepareTranscriptMarkdownForExport(markdown);
    }

    private static MarkdownInputNormalizationOptions CreateRepairs(bool separateOrderedListItems) {
        var repairs = new MarkdownInputNormalizationOptions()
            .ApplyPreset(MarkdownInputNormalizationPreset.IntelligenceXTranscript);
        repairs.SeparateOrderedListItems = separateOrderedListItems;
        return repairs;
    }

    private static MarkdownLoadOptions CreateExportLoadOptions() {
        var options = MarkdownLoadOptions.CreateOfficeIMOProfile();
        options.DocumentTransforms.Add(new MarkdownJsonVisualCodeBlockTransform(MarkdownVisualFenceLanguageMode.GenericSemanticFence));
        options.ApplyPlugin(IntelligenceXMarkdownRenderer.TranscriptPlugin);
        return options;
    }

    private static string StripCachedEvidenceTransportMarkers(string? markdown) {
        var original = markdown ?? string.Empty;
        if (original.Length == 0) {
            return string.Empty;
        }

        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = original.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var output = new List<string>(lines.Length);

        for (var i = 0; i < lines.Length; i++) {
            var line = lines[i] ?? string.Empty;
            if (line.Trim().Equals("ix:cached-tool-evidence:v1", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            output.Add(line);
        }

        return string.Join(newline, output);
    }
}
