using System.Collections.Generic;
using OfficeIMO.Word.Markdown;

namespace IntelligenceX.Chat.ExportArtifacts;

internal static class OfficeImoWordMarkdownRuntimeContract {
    public static MarkdownWordExportOptions CreateTranscriptMarkdownToWordOptions(
        IReadOnlyList<string>? allowedImageDirectories,
        int? docxVisualMaxWidthPx) {
        return MarkdownWordExportOptions.CreateIntelligenceXTranscript(
            allowedImageDirectories,
            docxVisualMaxWidthPx is int width ? OfficeIMO.OfficeLength.Pixels(width) : null);
    }

    public static string DescribeWordMarkdownContract() {
        var assembly = typeof(MarkdownWordExportOptions).Assembly;
        var version = assembly.GetName().Version?.ToString() ?? "unknown";
        var path = string.IsNullOrWhiteSpace(assembly.Location) ? "(dynamic)" : System.IO.Path.GetFullPath(assembly.Location);
        return $"OfficeIMO.Word.Markdown expected>=2.0.1 feature=typed transcript markdown-to-word conversion loaded={version} status=ok path={path}";
    }
}
