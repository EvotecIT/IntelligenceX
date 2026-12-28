using OfficeIMO.MarkdownRenderer;
using OfficeIMO.MarkdownRenderer.IntelligenceX;

namespace IntelligenceX.Chat.App.Rendering;

/// <summary>
/// Creates the renderer options shared by the web and native transcript views.
/// </summary>
internal static class TranscriptRendererOptions {
    public static MarkdownRendererOptions Create() {
        var options = IntelligenceXMarkdownRenderer.CreateTranscript(IntelligenceXTranscriptVariant.DesktopShell);

        // OfficeIMO 4.1.0 also applies this repair when the list already starts on its own line, which moves the
        // first nested item under "Label:" up to the parent list. TranscriptMarkdownNormalizer splits "Label:- item".
        options.NormalizeColonListBoundaries = false;
        options.ReaderOptions.InputNormalization.NormalizeColonListBoundaries = false;
        return options;
    }
}
