using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DesktopForgeX;
using DesktopForgeX.Controls;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop.Views;

/// <summary>What can be done with one chat, from the sidebar and from the top of the open chat.</summary>
internal static class ChatMenu {
    public static void Show(Control at, ChatDesk desk, Conversation chat) {
        var rows = new StackPanel { Width = 200 };
        var menu = new Flyout { Content = rows, Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Row(string icon, string text, Action run, bool enabled = true) {
            var button = new Button {
                Classes = { "row", "starter" }, Padding = new(8, 7), IsEnabled = enabled,
                Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, Children = { new IconView { Kind = Icon.Parse(icon), Size = 15 }, new TextBlock { Text = text, FontSize = 13 } } }
            };
            // The next flyout opens at the same place, so this one has to be gone first.
            button.Click += (_, _) => { menu.Hide(); Dispatcher.UIThread.Post(run); };
            rows.Children.Add(button);
        }
        Row("edit", "Rename", () => Rename(at, desk, chat));
        Row("star", chat.IsPinned ? "Unpin" : "Pin to the top", () => desk.Pin(chat, !chat.IsPinned));
        Row("download", "Save as a file", () => _ = ExportAsync(at, desk, chat), chat.Turns.Count > 0);
        Row("trash", "Delete", () => Delete(at, desk, chat), desk.CanDelete(chat));
        menu.ShowAt(at);
    }

    public static void Rename(Control at, ChatDesk desk, Conversation chat) {
        var name = new TextBox { Text = chat.Title, MinWidth = 240, MaxLength = 200 };
        Avalonia.Automation.AutomationProperties.SetName(name, "Chat name");
        var save = new Button { Classes = { "primary" }, Content = "Rename" };
        var flyout = new Flyout { Content = new StackPanel { Spacing = 12, Margin = new(4), Children = { name, save } }, Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Done() { flyout.Hide(); desk.Rename(chat, name.Text ?? ""); }
        save.Click += (_, _) => Done();
        name.KeyDown += (_, key) => { if (key.Key is Key.Enter) { key.Handled = true; Done(); } };
        flyout.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        flyout.ShowAt(at);
    }

    public static void Delete(Control at, ChatDesk desk, Conversation chat) {
        if (!desk.CanDelete(chat)) return;
        var delete = new Button { Classes = { "danger" }, Content = "Delete" };
        var flyout = new Flyout {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            Content = new StackPanel { Spacing = 12, Margin = new(4), MaxWidth = 260, Children = { new TextBlock { Text = "Delete “" + chat.Title + "”? You can't undo this.", TextWrapping = TextWrapping.Wrap }, delete } }
        };
        delete.Click += (_, _) => { flyout.Hide(); _ = desk.DeleteAsync(chat); };
        flyout.ShowAt(at);
    }

    private static async Task ExportAsync(Control at, ChatDesk desk, Conversation chat) {
        if (TopLevel.GetTopLevel(at)?.StorageProvider is not { CanSave: true } storage) return;
        try {
            var file = await storage.SaveFilePickerAsync(new() {
                Title = "Save chat", SuggestedFileName = ChatExport.FileName(chat.Title), DefaultExtension = "docx", ShowOverwritePrompt = true,
                FileTypeChoices = [new("Word document") { Patterns = ["*.docx"] }, new("Markdown") { Patterns = ["*.md"] }]
            });
            if (file?.TryGetLocalPath() is { } path) await desk.ExportAsync(chat, path);
        } catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Save dialog failed: " + error); }
    }
}
