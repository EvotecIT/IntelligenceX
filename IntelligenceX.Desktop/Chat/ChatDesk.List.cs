using System.Collections.ObjectModel;

namespace IntelligenceX.Desktop.Chat;

/// <summary>The list of chats: finding, naming, pinning, deleting and saving them somewhere else.</summary>
internal sealed partial class ChatDesk {
    private string _search = "";

    /// <summary>The chats to list: pinned ones first, then the latest. A search leaves only those that match.</summary>
    public ObservableCollection<Conversation> Found { get; } = [];
    public string Search { get => _search; set { if (_search == value) return; _search = value ?? ""; Arrange(); Notify(nameof(Search)); Notify(nameof(FindsNothing)); Notify(nameof(IsSearching)); } }
    public bool IsSearching => _search.Trim().Length > 0;
    public bool FindsNothing => IsSearching && Found.Count == 0;

    /// <summary>Changes only what moved, so the list keeps its place on screen.</summary>
    private void Arrange() {
        var words = _search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var target = Chats.Where(chat => chat.Matches(words)).OrderByDescending(chat => chat.IsPinned).ThenByDescending(chat => chat.AtUtc).ToArray();
        var wanted = target.ToHashSet();
        for (var index = Found.Count - 1; index >= 0; index--) if (!wanted.Contains(Found[index])) Found.RemoveAt(index);
        for (var index = 0; index < target.Length; index++) {
            if (index < Found.Count && Found[index] == target[index]) continue;
            if (Found.IndexOf(target[index]) is >= 0 and var from) Found.Move(from, index);
            else Found.Insert(index, target[index]);
        }
    }

    public void Rename(Conversation chat, string title) {
        if (title.Trim().Length == 0 || !Chats.Contains(chat)) return;
        chat.Rename(title.Trim());
        Listed(chat);
    }

    public void Pin(Conversation chat, bool pinned) { if (Chats.Contains(chat)) { chat.Pin(pinned); Listed(chat); } }

    private void Listed(Conversation chat) { Arrange(); Notify(); _ = SaveAsync(chat); }

    /// <summary>A chat that is being answered stays until its answer is there or stopped.</summary>
    public bool CanDelete(Conversation chat) => chat != _running;

    public async Task DeleteAsync(Conversation chat) {
        if (!CanDelete(chat) || !Chats.Remove(chat)) return;
        Arrange();
        if (Current == chat) Open(null); else Notify();
        await _store.DeleteAsync(chat.Id);
    }

    /// <summary>Saves a table from an answer and says how that went. <paramref name="save"/> gives the file's name, or null when it was called off.</summary>
    public async Task SaveTableAsync(Func<Task<string?>> save) {
        try { if (await save() is { } file) Say("Saved the table to " + file + "."); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Table not saved: " + error); Say("The table couldn't be saved there. " + error.Message); }
    }

    /// <summary>Writes the chat as it is now to a file someone picked: Word for .docx, Markdown for anything else.</summary>
    public async Task ExportAsync(Conversation chat, string path) {
        try { await ChatExport.SaveAsync(chat.Save(), path); Say("Saved “" + chat.Title + "” to " + Path.GetFileName(path) + "."); }
        catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Chat not exported: " + error); Say("The chat couldn't be saved there. " + error.Message); }
    }
}
