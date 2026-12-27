using System.Text.Json.Serialization;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Limits for asks between agents. Every value is read by the service and the machine agent services at use,
/// so changing one needs no rebuild. Minutes are elapsed wall-clock time.</summary>
public sealed record AskPolicy {
    /// <summary>Routing key used when an ask names no provider; it selects an entry of <see cref="CoordinationPolicy.Routing"/>.</summary>
    public string DefaultKind { get; set; } = "engine";
    /// <summary>How long a question may wait for an answer before the helper is told to continue without one.</summary>
    public double QuestionWaitMinutes { get; set; } = 1440;
    /// <summary>Questions one request may raise before the helper must finish with what it has.</summary>
    public int MaximumQuestions { get; set; } = 8;
    /// <summary>How long a queued ask may wait for a machine before the requester is told.</summary>
    public double AdmissionMinutes { get; set; } = 15;
    /// <summary>How long one helper turn may show no activity before it is treated as stuck and interrupted. A turn that
    /// keeps working (messages, commands, tool calls) has no overall limit.</summary>
    public double TurnMinutes { get; set; } = 60;
    /// <summary>How many times an interrupted or failed helper turn is resumed in the same session before the request fails.</summary>
    public int ResumeAttempts { get; set; } = 1;
    /// <summary>How long a delivering host follows a woken session's turn to record its token use.</summary>
    public double WakeUsageMinutes { get; set; } = 30;
    /// <summary>Codex model and reasoning effort for helper threads. Null uses the machine's Codex default.</summary>
    public string? CodexModel { get; set; }
    public string? CodexEffort { get; set; }
    /// <summary>
    /// Model and reasoning effort for helpers by kind of work and provider: <c>models[kind][provider]</c>. The kind is the
    /// ask's routing kind, or "review" and "visual" for those outputs. An ask's own model and effort win; a missing entry or
    /// value falls back to <see cref="CodexModel"/>/<see cref="CodexEffort"/> for Codex and the machine's CLI default.
    /// Edit one value with a policy path such as <c>ask.models.review.claude.model</c>.
    /// </summary>
    public Dictionary<string, Dictionary<string, AskModel>> Models { get; set; } = new(StringComparer.Ordinal) {
        ["engine"] = new(StringComparer.Ordinal) { ["claude"] = new() { Model = "opus", Effort = "medium" }, ["codex"] = new() { Effort = "high" } },
        ["review"] = new(StringComparer.Ordinal) { ["claude"] = new() { Model = "sonnet", Effort = "medium" }, ["codex"] = new() { Effort = "medium" } },
        ["visual"] = new(StringComparer.Ordinal) { ["claude"] = new() { Model = "opus", Effort = "medium" } },
        ["quick"] = new(StringComparer.Ordinal) { ["claude"] = new() { Model = "sonnet", Effort = "low" }, ["codex"] = new() { Effort = "low" } }
    };
    /// <summary>Unused; kept because stored policies contain it. Deliveries to Claude run no model.</summary>
    public string ClaudeDeliveryModel { get; set; } = "haiku";
    /// <summary>Unused; kept because stored policies contain it.</summary>
    public string ClaudeSenderMode { get; set; } = "default";
    /// <summary>How long a delivery may stay in sending before the service marks it uncertain and tells the requester
    /// where to read the result.</summary>
    public double DeliveryUnconfirmedMinutes { get; set; } = 30;
    /// <summary>How long a helper or a new assignment waits before trying a provider again after its usage limit.</summary>
    public double UsageLimitProbeMinutes { get; set; } = 15;
    /// <summary>How many more times a Claude session is signalled about a waiting result or question, and how long apart;
    /// after that it waits for the session's next prompt.</summary>
    public int UnreachableRetries { get; set; } = 1;
    public double UnreachableRetryMinutes { get; set; } = 30;
    /// <summary>How long a wake waits for its pull request's checks before it is delivered as expired, and how long a due
    /// wake waits for its session before it is closed.</summary>
    public double WakeExpiryHours { get; set; } = 72;
    /// <summary>Waiting and due wakes one session may hold, and pull requests it may watch.</summary>
    public int MaximumWakes { get; set; } = 64;
}

/// <summary>One step from a session with no goal: "do this, on that machine, with that provider". The service creates the
/// goal and the help request together. The asking session is the return destination and must be on the caller's machine.
/// Source fields describe the asker's repository; the helper works in its own empty workspace. ReturnAddress is how the
/// asking session is reached when its provider addresses sessions by name: for Claude Code, the "name [ref]" that
/// ListAgents shows for the session itself. Continues names an earlier Codex ask of the same requester whose helper
/// conversation this one carries on from; it runs on the same machine. Continuing a Claude ask instead gives the new
/// helper the earlier result (with its images) to work from. Model and Effort override the model and effort the policy
/// picks for the kind of work and the provider. Output "review" asks for a structured review verdict instead of free text, and "visual-review" for a Claude
/// design verdict on screenshots or a running instance.</summary>
public sealed record CoordinationAsk(string Id, string Task, string Project, string Branch, string Commit,
    string ReturnProvider, string ReturnSessionId, string? MachineId = null, string? Provider = null,
    string? Kind = null, string? Capability = null, string? ReturnAddress = null, string? Continues = null,
    string? Model = null, string? Effort = null, string? Output = null) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderFallback? Fallback { get; init; }

    /// <summary>Maximum UTF-8 bytes in the inline instructions of an ask or a help/review request.</summary>
    public const int MaximumTaskBytes = 64 * 1024;

    /// <summary>Optional short title visible to Ledger work readers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayTitle { get; init; }
    /// <summary>Ids of images already uploaded to the Ledger (screenshots, mock-ups) that the helper gets as local files.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Images { get; init; }
    /// <summary>A pull request ("owner/name#123" or its GitHub URL) where a visual review posts its verdict, findings and images.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PullRequest { get; init; }

    /// <summary>"owner/name#123" from that form or a GitHub pull request URL; null for anything else.</summary>
    public static string? PullRequestReference(string? value) {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 300) return null;
        var text = value.Trim();
        var match = System.Text.RegularExpressions.Regex.Match(text,
            @"^(?:https://github\.com/)?(?<owner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<name>[A-Za-z0-9._-]{1,100})(?:#|/pull/)(?<number>[1-9][0-9]{0,8})/?$");
        return match.Success ? match.Groups["owner"].Value + "/" + match.Groups["name"].Value + "#" + match.Groups["number"].Value : null;
    }
}

/// <summary>A model and reasoning effort for one kind of helper work; either may be left to the default.</summary>
public sealed record AskModel {
    public string? Model { get; set; }
    public string? Effort { get; set; }
}

/// <summary>An image held by the Ledger: its id is the SHA-256 of its bytes, so the same picture always has the same id.
/// Results refer to it as <c>ledger-image:&lt;id&gt;</c>.</summary>
public sealed record CoordinationImage(string Id, string MediaType, long Bytes) {
    public const string ReferencePrefix = "ledger-image:";
    /// <summary>Largest image the Ledger accepts, and the most images one ask or result carries.</summary>
    public const int MaximumBytes = 8 * 1024 * 1024, MaximumPerMessage = 8;

    /// <summary>A 64-character lowercase SHA-256 hex id.</summary>
    public static bool ValidId(string? id) => id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Every <c>ledger-image:</c> id mentioned in a text, in order and without repeats.</summary>
    public static string[] References(string? text) {
        if (string.IsNullOrEmpty(text)) return [];
        var found = new List<string>();
        for (var at = text.IndexOf(ReferencePrefix, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(ReferencePrefix, at + ReferencePrefix.Length, StringComparison.Ordinal)) {
            var start = at + ReferencePrefix.Length;
            if (start + 64 <= text.Length && text.Substring(start, 64) is var id && ValidId(id) && !found.Contains(id)) found.Add(id);
        }
        return found.ToArray();
    }

    /// <summary>Media type from the file's first bytes: PNG, JPEG, WebP or GIF. Anything else is not an image the Ledger keeps.</summary>
    public static string? Sniff(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ? "image/png" :
        bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? "image/jpeg" :
        bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? "image/webp" :
        bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)) ? "image/gif" : null;

    /// <summary>File extension for a media type the Ledger keeps.</summary>
    public static string Extension(string mediaType) => mediaType switch {
        "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp", "image/gif" => ".gif",
        _ => throw new ArgumentOutOfRangeException(nameof(mediaType))
    };
}

/// <summary>How a help request's helper runs. Model and Effort override the policy's defaults. Output is "text" (the
/// default) or "review" (a structured verdict with findings and checks). ForkSessionId is the earlier helper session
/// whose conversation a follow-up continues in a forked copy, and ContinuesRequestId the request that ran it.</summary>
public sealed record CoordinationHelperOptions(string? Model = null, string? Effort = null, string? Output = null,
    string? ContinuesRequestId = null, string? ForkSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Images = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviousResult = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PullRequest = null);

/// <summary>A question from a helper or a notice from the service to the requester. Notices need no answer.
/// State is asked, answered, expired or resumed; Delivery carries the requester-side send, AnswerDelivery the
/// helper-side send. A sending or uncertain delivery is never repeated.</summary>
public sealed record CoordinationQuestion(string RequestId, long Generation, int Number, string Kind, string Text,
    DateTimeOffset AskedAtUtc, string State = "asked", string? Answer = null, DateTimeOffset? AnsweredAtUtc = null,
    CoordinationDelivery? Delivery = null, CoordinationDelivery? AnswerDelivery = null, long Order = 0) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueBlock { get; init; }

    /// <summary>Native requester-side input evidence, independent of send and answer state.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoordinationQuestionPickup? Pickup { get; init; }
}

/// <summary>Exact question input observed in the Codex queue or in a native turn. Older direct receipts may lack a time.</summary>
public sealed record CoordinationQuestionPickup(string State, DateTimeOffset? ObservedAtUtc, string? TurnId = null);

/// <summary>Observation of the same attempt. An omitted turn ID records a matching native queue entry.</summary>
public sealed record CoordinationQuestionPickupCommand(string AttemptId, string? TurnId = null) {
    /// <summary>When the recipient host saw the input. May precede receipt submission after a connection outage.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ObservedAtUtc { get; init; }
}

/// <summary>One send through a supported client. Stage is sending, submitted, uncertain or held.</summary>
public sealed record CoordinationDelivery(string AttemptId, string Stage, string Host, string? EvidenceRef = null,
    DateTimeOffset? AtUtc = null) {
    /// <summary>The transcript checkpoint for a Claude wake awaiting native pickup confirmation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? QueueTranscriptStartByte { get; init; }
}

/// <summary>A helper's question for its requester, raised by the host running the helper for its exact grant.</summary>
public sealed record CoordinationQuestionCommand(long Generation, string GrantId, string BootId, string Text);

/// <summary>The requester's answer to one question.</summary>
public sealed record CoordinationAnswerCommand(string Text);

/// <summary>Starts (Stage "sending") or records (submitted, uncertain, held, not-submitted) one question-side or
/// answer-side delivery. Target is "question" for the requester side and "answer" for the helper side.</summary>
public sealed record CoordinationQuestionDeliveryCommand(string Target, string AttemptId, string Stage, string? EvidenceRef = null) {
    /// <summary>For a Codex question receipt, the attempt start on the same host clock as native turn history.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SendStartedAtUtc { get; init; }
    /// <summary>Native transcript checkpoint for a Claude inbox question.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? QueueTranscriptStartByte { get; init; }
}

/// <summary>One question, notice or answer that the calling host has to deliver. Target "question" goes to the requester
/// (ReturnTo); target "answer" goes into the helper session this host runs.</summary>
public sealed record CoordinationQuestionItem(CoordinationQuestion Question, string Target, CoordinationReturnBinding ReturnTo,
    string? HelperMachine, string? HelperProvider);

/// <summary>One bounded page of questions, notices and answers that the caller has to deliver.</summary>
public sealed record CoordinationQuestionPage(CoordinationQuestionItem[] Items, long? NextOrder);

/// <summary>Tokens spent on behalf of one request. Kind is worker (a helper turn), wake (a woken requester turn) or
/// delivery (the one-shot sender for a Claude session). CostUsd is set only when the provider reports it.</summary>
public sealed record CoordinationUsage(string Kind, string Provider, string Model, long InputTokens, long CachedInputTokens,
    long OutputTokens, long TotalTokens, string MachineId, DateTimeOffset AtUtc, double? CostUsd = null, string? SessionId = null);

/// <summary>Usage recorded for one request, and totals for a day by request, kind, provider and model.</summary>
public sealed record CoordinationUsageView(string RequestId, CoordinationUsage[] Items);
public sealed record CoordinationUsageTotal(string Key, int Count, long InputTokens, long CachedInputTokens,
    long OutputTokens, long TotalTokens, double CostUsd) {
    public int? UnknownCostCount { get; init; }
    public int? SyntheticCount { get; init; }
}
public sealed record CoordinationUsageReport(string Date, CoordinationUsageTotal[] ByRequest, CoordinationUsageTotal[] ByKind) {
    /// <summary>Observed records only. Synthetic deliveries do not establish a counterfactual token saving.</summary>
    public CoordinationUsageTotal? Total { get; init; }
}
