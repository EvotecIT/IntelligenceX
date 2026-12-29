using System.Text.Json;
using System.Globalization;

namespace IntelligenceX.Ledger.Contracts;

public static partial class LedgerInbox {
    private const int TranscriptTailBytes = 512 * 1024;
    // A native attachment can combine 128 wakes from each of the two stores, plus other inbox content.
    // Allow room for complete JSON records and their escaping near a known checkpoint.
    private const int TranscriptCheckpointBytes = 16 * 1024 * 1024;
    private const int MaximumSharedTranscriptBytes = 2 * TranscriptCheckpointBytes;
    private const int MaximumReceiptPages = 8;

    private sealed record Attachment(long? Offset, string Tag, Func<string, CancellationToken, Task> Confirm);
    private static string InboxTag(string attempt) => "[Ledger inbox receipt " + attempt + "]";
    private static string WakeReceiptTag(string attempt) => "[Ledger wake receipt " + attempt + "]";
    private static string MessageReceiptTag(string attempt) => "[Ledger message receipt " + attempt + "]";

    private static async Task ConfirmWakeTurnAsync(string machine, string coordination, string state, string session, JsonElement hook,
        LedgerTransportLimits transport, CancellationToken token) {
        if (!Guid.TryParseExact(session, "D", out var id) || TranscriptPath(hook, session) is not { } path) return;
        Task Observe(Func<CoordinationClientSettings?> load, string store) {
            var prefix = Path.Combine(state, "claude-receipts", id.ToString("D") + "-" + store);
            return Task.WhenAll(ObserveStoreAsync(load, session, id, path, false, prefix + "-wakes.cursor", transport, token),
                ObserveStoreAsync(load, session, id, path, true, prefix + "-messages.cursor", transport, token),
                ObserveStoreAsync(load, session, id, path, null, prefix + "-inbox.cursor", transport, token));
        }
        await Task.WhenAll(Observe(() => CoordinationClientSettings.Load(coordination), "shared"),
            Observe(() => LocalHostSettings(coordination, state, machine), "local")).ConfigureAwait(false);
    }

    // A hook is a new process on each Stop. Only the numeric scan position survives it, never message text.
    private static long? ReadReceiptCursor(string path) {
        try {
            if (new FileInfo(path) is { Exists: true, Length: > 0 and <= 19 } &&
                long.TryParse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0)
                return value;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static void SaveReceiptCursor(string path, long? before) {
        if (before == null) {
            File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try {
            File.WriteAllText(temporary, before.Value.ToString(CultureInfo.InvariantCulture));
            File.Move(temporary, path, overwrite: true);
        } finally { File.Delete(temporary); }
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
        bool? messages, string cursorPath, LedgerTransportLimits transport, CancellationToken token) {
        try {
            if (load() is not { } config) return;
            using var ledger = LedgerReadClient.ForCoordination(config, transport);
            long? before = null;
            var resume = ReadReceiptCursor(cursorPath);
            var transcriptLength = TranscriptLength(path);
            var attachments = new List<Attachment>();
            for (var page = 0; page < MaximumReceiptPages; page++) {
                if (messages is null) {
                    var pickups = await ledger.InboxPickupsAsync(id, before, token).ConfigureAwait(false);
                    foreach (var item in pickups.Items) {
                        attachments.Add(new(item.Offset, InboxTag(item.AttemptId), (turn, ct) => item.Question == 0
                            ? ledger.ResultReceiptAsync(item.RequestId, new(item.Generation, new(item.AttemptId, "submitted", turn)), ct)
                            : ledger.QuestionDeliveryAsync(item.RequestId, item.Question, new("question", item.AttemptId, "submitted", turn), ct)));
                    }
                    before = pickups.Before;
                } else {
                    var pending = messages.Value ? await ledger.PendingClaudeMessagesAsync(id, before, token).ConfigureAwait(false)
                        : await ledger.QueuedClaudeWakesAsync(id, before, token).ConfigureAwait(false);
                    foreach (var wake in pending.Items.Where(wake => wake.Delivery is not null && wake.MatchesSession(session) &&
                        wake.Provider == "claude" && (wake.Message != null) == messages)) {
                        var delivery = wake.Delivery!;
                        var tag = messages.Value ? MessageReceiptTag(delivery.AttemptId) : WakeReceiptTag(delivery.AttemptId);
                        attachments.Add(new(delivery.QueueTranscriptStartByte, tag, (turn, ct) => wake.Message is null
                            ? ledger.WakeDeliveryAsync(wake.Id, new(delivery.AttemptId, "observed", turn), ct)
                            : ledger.ThreadMessageDeliveryAsync(wake.Id, new(delivery.AttemptId, "observed", turn), ct)));
                    }
                    before = pending.NextOrder;
                }
                if (before == null) break;
                // Always inspect the newest page. The remaining pages advance through older
                // unmatched attempts even when newer receipts keep arriving between Stops.
                if (page == 0 && resume is { } saved) before = Math.Min(before.Value, saved);
            }
            var retry = await ObserveBatchesAsync(session, path, attachments, token).ConfigureAwait(false);
            if (before != resume) SaveReceiptCursor(cursorPath, before);
            // Stop can precede the assistant write. Share this wait across all checkpoints so an
            // interrupted turn never delays the first inspection of another wake.
            for (var read = 0; read < 4 && retry.Count > 0; read++) {
                await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                var latestLength = TranscriptLength(path);
                if (latestLength is not null && latestLength == transcriptLength) continue;
                transcriptLength = latestLength;
                retry = await ObserveBatchesAsync(session, path, retry, token).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) { }
        catch (HttpRequestException error) when (messages != false && error.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException or InvalidDataException or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException) {
            var reason = error is HttpRequestException http ? " (" + http.StatusCode + ")" : "";
            Console.Error.WriteLine("Ledger Claude wake confirmation deferred: " + error.GetType().Name + reason);
        }
    }

    private sealed record TranscriptWindow(long Offset, long End, Attachment[] Attachments) {
        // The byte before the checkpoint tells us whether it starts in a partially written record.
        public long ReadStart => Math.Max(0, Offset - 1);

        public static TranscriptWindow ForCheckpoint(long? checkpoint, long size, Attachment[] attachments) {
            var anchored = checkpoint is >= 0 && checkpoint <= size;
            var offset = anchored ? checkpoint.GetValueOrDefault() : Math.Max(0, size - TranscriptTailBytes);
            return new(offset, offset + Math.Min(size - offset, anchored ? TranscriptCheckpointBytes : TranscriptTailBytes), attachments);
        }
    }

    private static async Task<List<Attachment>> ObserveBatchesAsync(string session, string path,
        List<Attachment> pending, CancellationToken token) {
        if (pending.Count == 0) return pending;
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return pending; } // Stop can precede transcript creation.
        await using var file = stream;
        var size = file.Length;
        var windows = pending.GroupBy(item => item.Offset)
            .Select(batch => TranscriptWindow.ForCheckpoint(batch.Key, size, batch.ToArray())).ToArray();
        var remaining = new List<Attachment>();
        for (var index = 0; index < windows.Length;) {
            var start = windows[index].ReadStart;
            var end = windows[index].End;
            var limit = index + 1;
            // Share the physical read for overlapping windows while preserving each attempt's own boundaries.
            while (limit < windows.Length) {
                var next = windows[limit];
                var combinedStart = Math.Min(start, next.ReadStart);
                var combinedEnd = Math.Max(end, next.End);
                if (next.ReadStart > end || next.End < start || combinedEnd - combinedStart > MaximumSharedTranscriptBytes) break;
                (start, end) = (combinedStart, combinedEnd);
                limit++;
            }
            var bytes = new byte[(int)(end - start)];
            file.Position = start;
            var length = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
            for (; index < limit; index++) {
                var window = windows[index];
                var first = (int)(window.Offset - start);
                if (first >= length) { remaining.AddRange(window.Attachments); continue; }
                var count = Math.Min(length - first, (int)(window.End - window.Offset));
                var skipPartialStart = window.Offset > 0 && bytes[first - 1] != '\n';
                var tags = window.Attachments.Select(item => item.Tag).ToArray();
                var observed = ReadWakeTurns(bytes.AsMemory(first, count), session, tags, skipPartialStart, token);
                foreach (var item in window.Attachments) {
                    if (!observed.TryGetValue(item.Tag, out var native)) { remaining.Add(item); continue; }
                    try { await item.Confirm("claude-turn-" + native.ToString("D"), token).ConfigureAwait(false); }
                    catch (CoordinationCommandRejectedException) { /* Another Stop or recovery already settled this attempt. */ }
                }
            }
        }
        return remaining;
    }

    /// <summary>Matches complete native records. A prompt-hook attachment alone can be left by a cancelled input.</summary>
    private static Dictionary<string, Guid> ReadWakeTurns(ReadOnlyMemory<byte> bytes, string session, string[] tags,
        bool skipPartialStart, CancellationToken token) {
        var observed = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var context = new HashSet<string>(StringComparer.Ordinal);
        while (!bytes.IsEmpty && observed.Count < tags.Length) {
            token.ThrowIfCancellationRequested();
            var newline = bytes.Span.IndexOf((byte)'\n');
            if (newline < 0) break;
            var line = bytes[..newline];
            bytes = bytes[(newline + 1)..];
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
                } else if (type == "assistant" && (!row.TryGetProperty("isApiErrorMessage", out var error) || error.ValueKind != JsonValueKind.True) &&
                    Guid.TryParseExact(StringProperty(row, "uuid"), "D", out var turn) && turn != Guid.Empty &&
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
