using System.Text;
using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

public static partial class LedgerInbox {
    private const int TranscriptTailBytes = 512 * 1024;

    private static string WakeReceiptTag(string attempt) => "[Ledger wake receipt " + attempt + "]";

    private static async Task ConfirmWakeTurnAsync(string machine, string coordination, string state, string session, JsonElement hook,
        CancellationToken token) {
        if (!Guid.TryParseExact(session, "D", out var id) || StringProperty(hook, "transcript_path") is not { } path ||
            !Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFileName(path), id.ToString("D") + ".jsonl", StringComparison.OrdinalIgnoreCase)) return;
        await Task.WhenAll(ObserveStoreAsync(() => CoordinationClientSettings.Load(coordination), session, id, path, token),
            ObserveStoreAsync(() => LocalHostSettings(coordination, state, machine), session, id, path, token)).ConfigureAwait(false);
    }

    private static async Task ObserveStoreAsync(Func<CoordinationClientSettings?> load, string session, Guid id, string path,
        CancellationToken token) {
        try {
            if (load() is not { } config) return;
            using var ledger = LedgerReadClient.ForCoordination(config);
            var pending = await ledger.QueuedClaudeWakesAsync(id, 0, token).ConfigureAwait(false);
            if (pending.Items.Length == 0) return;
            var observed = await ReadWakeTurnsAsync(path, session, token).ConfigureAwait(false);
            // Claude can dispatch the asynchronous Stop hook before it flushes the assistant record.
            var tags = pending.Items.Select(wake => WakeReceiptTag(wake.Delivery!.AttemptId)).ToArray();
            for (var read = 0; read < 4 && !observed.Any(row => tags.Any(tag => row.Context.Contains(tag, StringComparison.Ordinal))); read++) {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                observed = await ReadWakeTurnsAsync(path, session, token).ConfigureAwait(false);
            }
            for (var page = 0; page < 8; page++) {
                foreach (var wake in pending.Items) {
                    if (wake.Delivery is not { } delivery) continue;
                    var tag = WakeReceiptTag(delivery.AttemptId);
                    var turn = observed.FirstOrDefault(row => row.Context.Contains(tag, StringComparison.Ordinal));
                    if (turn.Turn is { } native) await ledger.WakeDeliveryAsync(wake.Id,
                        new(delivery.AttemptId, "observed", "claude-turn-" + native.ToString("D")), token).ConfigureAwait(false);
                }
                if (pending.NextOrder is not { } next) break;
                pending = await ledger.QueuedClaudeWakesAsync(id, next, token).ConfigureAwait(false);
            }
        } catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidDataException or
            CoordinationCommandRejectedException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
    }

    /// <summary>Reads limited native hook history. A prompt-hook attachment alone can be left by a cancelled input.</summary>
    private static async Task<List<(string Context, Guid? Turn)>> ReadWakeTurnsAsync(string path, string session, CancellationToken token) {
        var observed = new List<(string, Guid?)>();
        var context = new List<string>();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(file.Length, TranscriptTailBytes)];
        var offset = Math.Max(0, file.Length - bytes.Length);
        file.Position = offset;
        var length = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        var lines = Encoding.UTF8.GetString(bytes, 0, length).Split('\n');
        foreach (var line in lines.Skip(offset == 0 ? 0 : 1).SkipLast(1)) {
            token.ThrowIfCancellationRequested();
            try {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                if (!string.Equals(StringProperty(row, "sessionId"), session, StringComparison.OrdinalIgnoreCase)) continue;
                var type = StringProperty(row, "type");
                if (type == "user") context.Clear();
                else if (type == "attachment" && row.TryGetProperty("attachment", out var attachment) &&
                    StringProperty(attachment, "type") == "hook_additional_context" &&
                    StringProperty(attachment, "hookEvent") == "UserPromptSubmit" &&
                    attachment.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array) {
                    foreach (var part in content.EnumerateArray())
                        if (part.ValueKind == JsonValueKind.String && part.GetString() is { } text) context.Add(text);
                } else if (type == "assistant" && Guid.TryParseExact(StringProperty(row, "uuid"), "D", out var turn) &&
                    StringProperty(row, "requestId") is { Length: > 0 }) {
                    foreach (var part in context) observed.Add((part, turn));
                    context.Clear();
                }
            } catch (JsonException) { context.Clear(); }
        }
        return observed;
    }

    private static string? StringProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
