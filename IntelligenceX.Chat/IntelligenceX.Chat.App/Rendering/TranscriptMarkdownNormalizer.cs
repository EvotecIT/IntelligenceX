using System;
using System.Text;
using System.Text.RegularExpressions;
using OfficeIMO.Markdown;

namespace IntelligenceX.Chat.App.Rendering;

/// <summary>
/// Normalizes common LLM markdown artifacts before UI rendering.
/// </summary>
internal static class TranscriptMarkdownNormalizer {
    private static readonly MarkdownInputNormalizationOptions TranscriptInputNormalizationOptions = new MarkdownInputNormalizationOptions().ApplyPreset(MarkdownInputNormalizationPreset.IntelligenceXTranscript);
    private static readonly Regex CodeRegex = new(
        @"^[ \t]{0,3}(?<fence>(?<mark>`){3,}(?=[^`\n]*$)|(?<mark>~){3,})[^\n]*(?:\n(?![ \t]{0,3}\k<fence>\k<mark>*[ \t\r]*$)[^\n]*)*(?:\n[^\n]*)?"
        + @"|(?<!`)(?<ticks>`+)(?!`)(?:(?!\n[ \t\r]*\n)[\s\S])*?(?<!`)\k<ticks>(?!`)"
        + @"|(?<unclosed>`+(?:(?!\n[ \t\r]*\n)[\s\S])*)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.Multiline);

    // "Findings:- item" on one line. A list that already starts on its own line keeps its indentation.
    private static readonly Regex ColonListRegex = new(
        @":[ \t]*(?<marker>[-+*])[ \t]+(?=\*\*|\[|\p{L}|\p{N}|\z)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string NormalizeForRendering(string? text) {
        var normalized = text ?? string.Empty;
        if (normalized.Length == 0) {
            return string.Empty;
        }

        return RepairAroundCode(normalized, isPartial: false);
    }

    /// <summary>
    /// Lightweight sanitizer for partial streaming text before render.
    /// </summary>
    public static string NormalizeForStreamingPreview(string? text) {
        var normalized = text ?? string.Empty;
        if (normalized.Length == 0) {
            return string.Empty;
        }

        return RepairAroundCode(normalized, isPartial: true);
    }

    public static bool TryRepairLegacyTranscript(string? text, out string normalized) {
        normalized = text ?? string.Empty;
        if (normalized.Length == 0) {
            return false;
        }

        var repaired = NormalizeForRendering(normalized);
        if (repaired == normalized) {
            return false;
        }

        normalized = repaired;
        return true;
    }

    // Escaped line breaks are only decoded in prose: in a Mermaid label or a JSON payload "\n" is content.
    // The shared repairs skip closed code themselves; an inline code span that never closes is kept out here.
    private static string RepairAroundCode(string text, bool isPartial) {
        var output = new StringBuilder(text.Length);
        var pending = new StringBuilder(text.Length);
        var position = 0;

        foreach (Match code in CodeRegex.Matches(text)) {
            pending.Append(RepairProseLineBreaks(text[position..code.Index]));
            if (code.Groups["unclosed"].Success) {
                output.Append(Repair(pending.ToString(), isPartial));
                pending.Clear();
                output.Append(code.Value);
            } else {
                pending.Append(code.Value);
            }

            position = code.Index + code.Length;
        }

        pending.Append(RepairProseLineBreaks(text[position..]));
        return output.Append(Repair(pending.ToString(), isPartial)).ToString();
    }

    private static string RepairProseLineBreaks(string prose) {
        var decoded = prose.Replace("\\r\\n", "\n", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal);
        return ColonListRegex.Replace(decoded, ":\n${marker} ");
    }

    private static string Repair(string text, bool isPartial) =>
        MarkdownInputNormalizer.Normalize(text, TranscriptInputNormalizationOptions, isPartial);
}
