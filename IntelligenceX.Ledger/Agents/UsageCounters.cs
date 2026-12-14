using System.Globalization;
using System.Text.Json;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Project only native billing metadata. Provider totals are not interchangeable with subscription quota.</summary>
internal sealed class UsageCounters(string provider, string file) {
    private readonly string _file = file;
    internal readonly record struct Counts(long Input, long Output, long? Cached, long? Written, long? Reasoning) {
        internal long Total => Input + Output;
        internal bool Invalid => Cached > Input || Written > Input || Reasoning > Output;
    }
    internal sealed record Sample(string Key, string Session, DateTimeOffset At, string Provider, string Model, string? Effort, Counts Tokens);
    internal readonly Dictionary<string, Sample> Samples = new(StringComparer.Ordinal);
    internal int Missing;
    private DateTimeOffset _cutoff;
    internal void AdvanceWindow(DateTimeOffset cutoff) {
        if (_cutoff == cutoff) return;
        _cutoff = cutoff;
        foreach (var key in Samples.Where(pair => pair.Value.At < cutoff).Select(pair => pair.Key).ToArray())
            Samples.Remove(key);
    }
    private string _session = file;
    private string _model = "unknown";
    private string? _effort;
    private DateTimeOffset? _started;
    private Counts _previous;

    private static JsonElement Get(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement item, string key) => Get(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? Number(JsonElement item, string key) => Get(item, key) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt64(out var n) && n is >= 0 and <= 1_000_000_000_000 ? n : null;
    internal static bool Model(string? value) => value is { Length: > 0 and <= 80 } &&
        (value == "unknown" || value.StartsWith("gpt-", StringComparison.Ordinal) || value.StartsWith("claude-", StringComparison.Ordinal)
        || value.StartsWith("codex-", StringComparison.Ordinal) || value.StartsWith("o", StringComparison.Ordinal) && value.Length > 1 && char.IsAsciiDigit(value[1]))
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    internal static string? Effort(string? value) => value is "none" or "minimal" or "ultrahigh" ||
        Coordination.CoordinationValidation.Effort(value) ? value : null;

    internal void Read(JsonElement root) {
        var type = Text(root, "type");
        if (!DateTimeOffset.TryParse(Text(root, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return;
        // A cold scan can take minutes. Keep records appended during the scan for the next snapshot.
        // Reject implausible timestamps before they can change the Codex baseline.
        if (at > DateTimeOffset.UtcNow.AddSeconds(10)) { Missing++; return; }
        var body = Get(root, "payload");
        if (provider == "codex") {
            if (type == "session_meta" && _started is null) {
                _started = at;
                var meta = Get(body, "meta");
                _session = new[] { Text(body, "id"), Text(meta, "id"), Text(meta, "conversation_id"),
                    Text(body, "session_id"), Text(body, "sessionId"), Text(body, "thread_id"), Text(body, "threadId") }
                    .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) ?? _file;
            }
            if (type == "turn_context") {
                _model = Model(Text(body, "model")) ? Text(body, "model")! : "unknown";
                _effort = Effort(Text(body, "effort") ?? Text(body, "reasoning_effort"));
            }
            if (type != "event_msg" || Text(body, "type") != "token_count") return;
            var usage = Get(Get(body, "info"), "total_token_usage");
            if (usage.ValueKind == JsonValueKind.Undefined) return; // A rate-limit update can carry no usage.
            if (Number(usage, "input_tokens") is not long input || Number(usage, "output_tokens") is not long output) { Missing++; return; }
            var current = new Counts(input, output, Number(usage, "cached_input_tokens"), Number(usage, "cache_write_input_tokens"),
                Number(usage, "reasoning_output_tokens"));
            var old = _previous;
            // Never lower the cumulative baseline after an out-of-order record.
            if (input < old.Input || output < old.Output || current.Invalid) { Missing++; return; }
            if (current.Total == old.Total) return;
            if (at < _started || at < _cutoff) {
                _previous = current; // Replay and expired history establish the first in-window delta.
                return;
            }
            static long? Delta(long? n, long? before, bool first) => first ? n : n >= before ? n - before : null;
            var delta = new Counts(input - old.Input, output - old.Output, Delta(current.Cached, old.Cached, old.Total == 0),
                Delta(current.Written, old.Written, old.Total == 0), Delta(current.Reasoning, old.Reasoning, old.Total == 0));
            if (delta.Invalid) { Missing++; return; }
            _previous = current;
            Add($"codex/{_session}/{input}/{output}", at, delta);
        } else if (type == "assistant") {
            var message = Get(root, "message");
            var usage = Get(message, "usage");
            var id = Text(message, "id") ?? Text(root, "requestId");
            if (id is null || Number(usage, "input_tokens") is not long input || Number(usage, "output_tokens") is not long output) { Missing++; return; }
            _session = Text(root, "sessionId") ?? _file;
            _model = Model(Text(message, "model")) ? Text(message, "model")! : "unknown";
            _effort = Effort(Text(root, "perTurnEffort")) ?? Effort(Text(root, "effort"));
            var read = Number(usage, "cache_read_input_tokens");
            var write = Number(usage, "cache_creation_input_tokens");
            Add("claude/" + id, at, new(input + (read ?? 0) + (write ?? 0), output, read, write,
                Number(usage, "reasoning_tokens") ?? Number(Get(usage, "output_tokens_details"), "reasoning_tokens")));
        }
    }

    private void Add(string key, DateTimeOffset at, Counts tokens) {
        if (at < _cutoff) return;
        if (tokens.Total == 0 || tokens.Invalid) {
            Missing++;
            return;
        }
        // Claude can repeat a message across content blocks. Keep its most complete observation.
        if (!Samples.TryGetValue(key, out var existing) || tokens.Total >= existing.Tokens.Total)
            Samples[key] = new(key, _session, at, provider, _model, _effort, tokens);
    }
}
