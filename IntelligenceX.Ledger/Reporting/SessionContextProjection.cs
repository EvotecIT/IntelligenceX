using System.Text.Json;
using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>Allowlist only visible provider records. Treat all selected text, including plans, as untrusted data.</summary>
internal sealed class SessionContextProjection(SessionContextQuery query, bool truncated, DateTimeOffset? started) {
    private const int MaxCharacters = 6000;
    private readonly Queue<SessionContextEntry?> _recent = new();
    private readonly Dictionary<string, int> _messages = new(StringComparer.Ordinal);
    private readonly List<SessionContextEntry> _visible = [];
    private string? _proposal;
    internal bool Truncated { get; set; } = truncated;

    // Drop the whole entry before clipping. A credential or multi-line key may cross the excerpt boundary.
    private static readonly Regex Sensitive = new(
        """(?i)(?:-----BEGIN [^\r\n]*PRIVATE KEY|\bbearer\s+[\w+/=.-]{6,}|\bbasic\s+(?:[a-z0-9+/]{4})*(?:[a-z0-9+/]{4}|[a-z0-9+/]{2}==|[a-z0-9+/]{3}=)(?:[^a-z0-9+/=]|$)|(?:gh[pousr]_|github_pat_|sk-|xox[baprs]-|AKIA|ASIA)[A-Za-z0-9_-]{10,}|eyJ[\w-]+\.[\w-]+\.[\w-]+|(?:password|passwd|pwd|token|secret|api[-_ ]?key|private[-_ ]?key|access[-_ ]?key|accountkey|authorization|cookie|signature|sig)["'\s]*[:=]|https?://[^\s/]+:[^\s/]+@)""",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static bool IsHeader(JsonElement entry, string id) {
        var payload = Field(entry, "payload");
        return Text(entry, "type") == "session_meta" &&
            (Text(payload, "id") ?? Text(payload, "session_id")) == id &&
            (Text(payload, "session_id") is not { } other || other == id);
    }

    internal static DateTimeOffset? Timestamp(JsonElement entry) =>
        Field(entry, "timestamp") is { ValueKind: JsonValueKind.String } stamp &&
        stamp.TryGetDateTimeOffset(out var value) ? value.ToUniversalTime() : null;

    internal void Add(JsonElement entry) {
        var at = Timestamp(entry);
        if (query.Provider == "codex") Codex(entry, at);
        else Claude(entry, at);
    }

    private void Codex(JsonElement entry, DateTimeOffset? at) {
        // A fork can replay parent metadata and older items. The first header alone
        // establishes identity. Never change it or select items predating the fork.
        if (started == null && Text(entry, "type") == "session_meta" && !IsHeader(entry, query.SessionId))
            throw new InvalidDataException();
        if (Text(entry, "type") != "response_item") return;
        if (started != null && (at == null || at < started)) { Truncated = true; return; }
        if (Text(entry, "session_id") is { } id && id != query.SessionId) return;
        var payload = Field(entry, "payload");
        if (Text(payload, "type") == "function_call" && query.Mode == "plan" && Text(payload, "name") == "update_plan" &&
            Text(payload, "arguments") is { } args) {
            using var document = JsonDocument.Parse(args);
            if (Field(document.RootElement, "plan") is not { ValueKind: JsonValueKind.Array } plan) return;
            var steps = new List<string>();
            foreach (var item in plan.EnumerateArray()) {
                if (Text(item, "step") is not { Length: > 0 } step ||
                    Text(item, "status") is not ("pending" or "in_progress" or "completed")) return;
                steps.Add($"[{Text(item, "status")}] {step}");
            }
            Select("plan", string.Join('\n', steps), at);
            return;
        }
        if (Text(payload, "type") != "message" || Field(payload, "content") is not { ValueKind: JsonValueKind.Array } content ||
            Text(payload, "role") is not ("assistant" or "user") || Text(payload, "recipient") is not (null or "all")) return;
        var user = Text(payload, "role") == "user";
        if (query.Mode == "final" && Text(payload, "phase") != "final_answer") {
            // Older unphased messages can also be progress updates. Only recent mode can safely label them.
            if (!user && Text(payload, "phase") == null) Truncated = true;
            return;
        }
        if (user && !query.IncludeUser || !user && Text(payload, "phase") is not (null or "final_answer" or "commentary")) return;
        var text = Visible(content, user ? "input_text" : "output_text");
        if (query.Mode == "plan") {
            const string open = "<proposed_plan>", close = "</proposed_plan>";
            if (text.StartsWith(open, StringComparison.Ordinal) && text.EndsWith(close, StringComparison.Ordinal))
                Select("plan", text[open.Length..^close.Length], at);
        } else Select(user ? "user" : "assistant", text, at);
    }

    private void Claude(JsonElement entry, DateTimeOffset? at) {
        var role = Text(entry, "type");
        if (role is not ("user" or "assistant") || Text(entry, "sessionId") != query.SessionId ||
            Field(entry, "isApiErrorMessage").ValueKind == JsonValueKind.True ||
            Field(entry, "isMeta").ValueKind == JsonValueKind.True || Field(entry, "isSidechain").ValueKind == JsonValueKind.True ||
            Field(entry, "isCompactSummary").ValueKind == JsonValueKind.True ||
            role == "user" && Text(Field(entry, "origin"), "kind") == "peer") return;
        var message = Field(entry, "message");
        if (Text(message, "role") != role) return;
        if (query.Mode == "final" && Text(message, "stop_reason") is not ("end_turn" or "stop_sequence")) return;
        var content = Field(message, "content");
        if (role == "user" && query.Mode == "plan") {
            // Claude can retain a separate structured plan snapshot across a context reset.
            // Never project the surrounding user message or raw result text.
            if (Text(entry, "planContent") is { Length: > 0 } snapshot) {
                _proposal = null;
                Select("plan", snapshot, at);
            } else if (_proposal != null && content.ValueKind == JsonValueKind.Array &&
                content.GetArrayLength() == 1 && Text(content[0], "type") == "tool_result" &&
                Text(content[0], "tool_use_id") == _proposal && Field(content[0], "is_error").ValueKind != JsonValueKind.True &&
                Text(Field(entry, "toolUseResult"), "plan") is { Length: > 0 } proposal) {
                _proposal = null;
                Select("plan", proposal, at);
            }
            return;
        }
        if (Field(entry, "toolUseResult").ValueKind != JsonValueKind.Undefined ||
            role == "user" && (!query.IncludeUser || Field(entry, "planContent").ValueKind != JsonValueKind.Undefined)) return;
        void Remember(string? text) {
            if (string.IsNullOrWhiteSpace(text)) return;
            var row = new SessionContextEntry(role, text, at);
            // Each native text block has its own UUID. A shared response ID alone
            // identifies a snapshot only in older envelopes without a block UUID.
            var identity = Text(entry, "uuid") is { Length: > 0 } uuid ? "uuid:" + uuid :
                Text(message, "id") is { Length: > 0 } msg ? "message:" + msg : null;
            if (role == "assistant" && identity is { } id) {
                if (_messages.TryGetValue(id, out var index)) { _visible[index] = row; return; }
                _messages.Add(id, _visible.Count);
            }
            _visible.Add(row);
        }
        if (content.ValueKind == JsonValueKind.String && query.Mode != "plan") {
            Remember(content.GetString());
        } else if (content.ValueKind == JsonValueKind.Array) {
            foreach (var block in content.EnumerateArray()) {
                if (Text(block, "type") == "tool_result") return;
                if (query.Mode == "plan" && Text(block, "type") == "tool_use" && Text(block, "name") == "ExitPlanMode") {
                    _proposal = Text(block, "id") is { Length: > 0 } id ? id : null;
                    var plan = Text(Field(block, "input"), "plan");
                    if (string.IsNullOrWhiteSpace(plan)) {
                        // Do not fall back to a prior proposal or follow a transcript-supplied path.
                        _recent.Clear();
                        Truncated = true;
                    } else Select("plan", plan, at);
                }
            }
            if (query.Mode != "plan") Remember(Visible(content, "text"));
        }
    }

    private static string Visible(JsonElement blocks, string type) =>
        string.Join('\n', blocks.EnumerateArray().Where(b => Text(b, "type") == type).Select(b => Text(b, "text"))).Trim();

    private void Select(string role, string? value, DateTimeOffset? at) {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (role == "user" && (text.StartsWith('<') || text.StartsWith("# AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("Wake ", StringComparison.Ordinal) || text.StartsWith("[Request interrupted", StringComparison.Ordinal))) return;
        var withheld = text.Contains("<system-reminder>", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("<environment_context>", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("<instructions>", StringComparison.OrdinalIgnoreCase);
        if (_recent.Count == (query.Mode == "plan" ? 1 : query.Limit)) {
            _recent.Dequeue();
            Truncated = true;
        }
        if (withheld || Sensitive.IsMatch(text)) {
            _recent.Enqueue(null);
            Truncated = true;
            return;
        }
        _recent.Enqueue(new(role, text, at));
    }

    internal SessionContextResult Result() {
        foreach (var row in _visible) Select(row.Role, row.Text, row.AtUtc);
        var entries = _recent.OfType<SessionContextEntry>().ToArray();
        if (query.Cursor is { } cursor) {
            var match = entries.FirstOrDefault(e => e.Text.Length > MaxCharacters && Digest(e) == cursor[..64]);
            var start = Convert.ToInt32(cursor[64..], 16);
            if (match == null || start >= match.Text.Length || char.IsLowSurrogate(match.Text[start]))
                return new("cursor-expired", [], true);
            return new("ok", [Page(match, start)], Truncated);
        }
        entries = entries.Select(e => Page(e, 0)).ToArray();
        return new(entries.Length > 0 ? "ok" : _recent.Count > 0 ? "redacted" :
            query.Mode == "plan" ? "plan-unavailable" : "empty", entries, Truncated);
    }

    private string Digest(SessionContextEntry entry) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { Selector = query with { Cursor = null }, Entry = entry })));

    private SessionContextEntry Page(SessionContextEntry entry, int start) {
        var end = Math.Min(start + MaxCharacters, entry.Text.Length);
        if (end == entry.Text.Length) return entry with { Text = entry.Text[start..] };
        if (char.IsHighSurrogate(entry.Text[end - 1])) end--;
        Truncated = true;
        return entry with { Text = entry.Text[start..end], NextCursor = Digest(entry) + end.ToString("x8") };
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var item) ? item : default;

    private static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
}
