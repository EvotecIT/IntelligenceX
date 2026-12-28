using Avalonia.Controls;
using Avalonia.Platform.Storage;
using DesktopForgeX;
using DesktopForgeX.Markdown;
using DesktopForgeX.Shell;
using DesktopForgeX.Tables;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>What IX adds to the menu of a table in an answer, next to copying it: saving the rows that are on screen.</summary>
internal static class AnswerTables {
    public static IEnumerable<AppCommand?> Commands(Control at, ChatDesk desk, MarkdownTable table) {
        var name = ChatExport.FileName(desk.Current?.Title ?? "");
        return [
            new AppCommand("Save as CSV…", () => _ = desk.SaveTableAsync(async () => (await CsvFile.SaveAsync(at, name, table.ToCsv()))?.Name)) { Icon = Icon.Named("download") },
            new AppCommand("Save as Excel…", () => _ = desk.SaveTableAsync(() => ExcelAsync(at, name, table))) { Icon = Icon.Named("table") }
        ];
    }

    private static async Task<string?> ExcelAsync(Control at, string name, MarkdownTable table) {
        if (TopLevel.GetTopLevel(at)?.StorageProvider is not { CanSave: true } storage) return null;
        var file = await storage.SaveFilePickerAsync(new() {
            Title = "Save table", SuggestedFileName = name, DefaultExtension = "xlsx", ShowOverwritePrompt = true, FileTypeChoices = [new("Excel workbook") { Patterns = ["*.xlsx"] }]
        });
        if (file?.TryGetLocalPath() is not { } path) return null;
        await ChatExport.SaveTableAsync(name, table.Headers, table.Rows, path);
        return file.Name;
    }
}
