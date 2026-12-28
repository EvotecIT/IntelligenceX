using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IntelligenceX.Chat.Abstractions.Storage;

namespace IntelligenceX.Desktop.Chat;

/// <summary>Keeps each chat in a file of its own, readable by this user only. Without a folder nothing is kept.</summary>
internal sealed class ChatStore(string? folder, long limit = 16 * 1024 * 1024) {
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly SemaphoreSlim _one = new(1, 1);

    public Task<IReadOnlyList<SavedChat>> LoadAsync() => Task.Run<IReadOnlyList<SavedChat>>(() => {
        if (folder is null || !Directory.Exists(folder)) return [];
        var chats = new List<SavedChat>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json")) {
            try {
                if (ChatJsonFileStore.Read(path, limit).Json is { } json && JsonSerializer.Deserialize<SavedChat>(json, Json) is { Id.Length: > 0 } chat && (chat.Turns is { Length: > 0 } || chat.Waiting is { Length: > 0 })
                    && Path.GetFileNameWithoutExtension(path) == chat.Id) chats.Add(chat);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { DeskLog.Write("Chat not read: " + error.Message); }
        }
        return chats.OrderByDescending(chat => chat.AtUtc).ToArray();
    });

    /// <summary>False when the chat could not be written. One that is too long to be read again leaves the last good copy alone.</summary>
    public Task<bool> SaveAsync(SavedChat chat) => ChangeAsync(chat.Id, path => {
        var json = JsonSerializer.Serialize(chat, Json);
        if (Encoding.UTF8.GetByteCount(json) > limit) throw new IOException("The chat is longer than " + limit + " bytes.");
        ChatJsonFileStore.Write(path, json, hardenExistingDirectory: true);
    });

    public Task DeleteAsync(string id) => ChangeAsync(id, ChatJsonFileStore.Delete);

    /// <summary>Ends when everything asked for so far is on disk.</summary>
    public async Task SettleAsync() { await _one.WaitAsync().ConfigureAwait(false); _one.Release(); }

    private async Task<bool> ChangeAsync(string id, Action<string> change) {
        if (folder is null) return true;
        await _one.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(() => change(Path.Combine(folder, id + ".json"))).ConfigureAwait(false); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { DeskLog.Write("Chat not saved: " + error.Message); return false; }
        finally { _one.Release(); }
    }
}
