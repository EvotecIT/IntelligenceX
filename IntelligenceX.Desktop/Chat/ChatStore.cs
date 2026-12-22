using System.Text.Json;
using System.Text.Json.Serialization;
using IntelligenceX.Chat.Abstractions.Storage;

namespace IntelligenceX.Desktop.Chat;

/// <summary>Keeps each chat in a file of its own, readable by this user only. Without a folder nothing is kept.</summary>
internal sealed class ChatStore(string? folder) {
    private const long Limit = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly SemaphoreSlim _one = new(1, 1);

    public Task<IReadOnlyList<SavedChat>> LoadAsync() => Task.Run<IReadOnlyList<SavedChat>>(() => {
        if (folder is null || !Directory.Exists(folder)) return [];
        var chats = new List<SavedChat>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json")) {
            try {
                if (ChatJsonFileStore.Read(path, Limit).Json is { } json && JsonSerializer.Deserialize<SavedChat>(json, Json) is { Id.Length: > 0, Turns.Length: > 0 } chat
                    && Path.GetFileNameWithoutExtension(path) == chat.Id) chats.Add(chat);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { DeskLog.Write("Chat not read: " + error.Message); }
        }
        return chats.OrderByDescending(chat => chat.AtUtc).ToArray();
    });

    public Task SaveAsync(SavedChat chat) => ChangeAsync(chat.Id, path => ChatJsonFileStore.Write(path, JsonSerializer.Serialize(chat, Json), hardenExistingDirectory: true));

    public Task DeleteAsync(string id) => ChangeAsync(id, ChatJsonFileStore.Delete);

    private async Task ChangeAsync(string id, Action<string> change) {
        if (folder is null) return;
        await _one.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(() => change(Path.Combine(folder, id + ".json"))).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { DeskLog.Write("Chat not saved: " + error.Message); }
        finally { _one.Release(); }
    }
}
