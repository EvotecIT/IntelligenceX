using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

public static partial class LedgerInbox {
    private const int TranscriptTailBytes = 512 * 1024;
    // A native attachment can combine 128 wakes from each of the two stores, plus other inbox content.
    // Allow room for complete JSON records and their escaping near a known checkpoint.
    private const int TranscriptCheckpointBytes = 16 * 1024 * 1024;

    private static string WakeReceiptTag(string attempt) => "[Ledger wake receipt " + attempt + "]";

    private static async Task ConfirmWakeTurnAsync(string machine, string coordination, string state, string session, JsonElement hook,
        CancellationToken token) {
        if (!Guid.TryParseExact(session, "D", out var id) || TranscriptPath(hook, session) is not { } path) return;
        await Task.WhenAll(ObserveStoreAsync(() => CoordinationClientSettings.Load(coordination), session, id, path, token),
            ObserveStoreAsync(() => LocalHostSettings(coordination, state, machine), session, id, path, token)).ConfigureAwait(false);
    }

    private static string? TranscriptPath(JsonElement hook, string session) =>
        Guid.TryParseExact(session, "D", out var id) && StringProperty(hook, "transcript_path") is { } path &&
        Path.IsPathFullyQualified(path) && string.Equals(Path.GetFileName(path), id.ToString("D") + ".jsonl", StringComparison.OrdinalIgnoreCase)
            ? path : null;

    private static long? TranscriptLength(string path) {
        try { return new FileInfo(path).Length; }
        catch (FileNotFoundException) { return 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task ObserveStoreAsync(Func<CoordinationClientSettings?> load, string session, Guid id, string path,
        CancellationToken token) {
        try {
            if (load() is not { } config) return;
            using var ledger = LedgerReadClient.ForCoordination(config);
            long? before = null;
            var transcriptLength = TranscriptLength(path);
            var retry = new List<(long? Checkpoint, CoordinationWake[] Wakes)>();
            for (var page = 0; page < 8; page++) {
                var pending = await ledger.QueuedClaudeWakesAsync(id, before, token).ConfigureAwait(false);
                foreach (var batch in pending.Items.Where(wake => wake.Delivery is not null).GroupBy(wake => wake.Delivery!.QueueTranscriptStartByte)) {
                    var remaining = await ObserveBatchAsync(ledger, session, path, batch.Key, batch.ToArray(), token).ConfigureAwait(false);
                    if (remaining.Length > 0) retry.Add((batch.Key, remaining));
                }
                if (pending.NextOrder is not { } next) break;
                before = next;
            }
            // Stop can precede the assistant write. Share this wait across all checkpoints so an
            // interrupted turn never delays the first inspection of another wake.
            for (var read = 0; read < 4 && retry.Count > 0; read++) {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                var latestLength = TranscriptLength(path);
                if (latestLength is not null && latestLength == transcriptLength) continue;
                transcriptLength = latestLength;
                var next = new List<(long? Checkpoint, CoordinationWake[] Wakes)>();
                foreach (var (checkpoint, wakes) in retry) {
                    var remaining = await ObserveBatchAsync(ledger, session, path, checkpoint, wakes, token).ConfigureAwait(false);
                    if (remaining.Length > 0) next.Add((checkpoint, remaining));
                }
                retry = next;
            }
        } catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidDataException or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException) {
            var reason = error is HttpRequestException http ? " (" + http.StatusCode + ")" : "";
            Console.Error.WriteLine("Ledger Claude wake confirmation deferred: " + error.GetType().Name + reason);
        }
    }

    private static async Task<CoordinationWake[]> ObserveBatchAsync(LedgerReadClient ledger, string session, string path, long? checkpoint,
        CoordinationWake[] wakes, CancellationToken token) {
        var tags = wakes.Select(wake => WakeReceiptTag(wake.Delivery!.AttemptId)).ToArray();
        var observed = await ReadWakeTurnsAsync(path, session, checkpoint, tags, token).ConfigureAwait(false);
        if (observed.Count == 0) return wakes;
        var remaining = new List<CoordinationWake>();
        for (var i = 0; i < wakes.Length; i++) {
            var wake = wakes[i];
            if (observed.TryGetValue(tags[i], out var native)) await ledger.WakeDeliveryAsync(wake.Id,
                new(wake.Delivery!.AttemptId, "observed", "claude-turn-" + native.ToString("D")), token).ConfigureAwait(false);
            else remaining.Add(wake);
        }
        return remaining.ToArray();
    }

    /// <summary>Reads limited native hook history. A prompt-hook attachment alone can be left by a cancelled input.</summary>
    private static async Task<Dictionary<string, Guid>> ReadWakeTurnsAsync(string path, string session, long? checkpoint,
        string[] tags, CancellationToken token) {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = file.Length;
        // Read the window at prompt submission, so later tool output cannot displace the receipt.
        var anchored = checkpoint is >= 0 && checkpoint <= size;
        var offset = anchored ? checkpoint!.Value : Math.Max(0, size - TranscriptTailBytes);
        var bytes = new byte[(int)Math.Min(size - offset, anchored ? TranscriptCheckpointBytes : TranscriptTailBytes)];
        var skipPartialStart = false;
        if (offset > 0) {
            file.Position = offset - 1;
            skipPartialStart = file.ReadByte() != '\n';
        }
        file.Position = offset;
        var length = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        var observed = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var context = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start < length && observed.Count < tags.Length;) {
            token.ThrowIfCancellationRequested();
            var newline = Array.IndexOf(bytes, (byte)'\n', start, length - start);
            if (newline < 0) break;
            var line = bytes.AsMemory(start, newline - start);
            start = newline + 1;
            if (skipPartialStart) { skipPartialStart = false; continue; }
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
                    foreach (var part in content.EnumerateArray()) {
                        if (part.ValueKind != JsonValueKind.String || part.GetString() is not { } text) continue;
                        foreach (var tag in tags)
                            if (!observed.ContainsKey(tag) && text.Contains(tag, StringComparison.Ordinal)) context.Add(tag);
                    }
                } else if (type == "assistant" && Guid.TryParseExact(StringProperty(row, "uuid"), "D", out var turn) &&
                    StringProperty(row, "requestId") is { Length: > 0 }) {
                    foreach (var tag in context) observed.TryAdd(tag, turn);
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
