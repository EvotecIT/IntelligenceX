namespace IntelligenceX.Ledger.Contracts;

/// <summary>A session asking to be woken once, with its own prompt: when the checks on a pull request finish (Repo and
/// Pr), or after a delay (AfterMinutes). The session must be on the caller's machine. SessionAddress is the optional
/// Claude Code address for hosts that still deliver through SendMessage.</summary>
public sealed record CoordinationWakeRequest(string Id, string Prompt, string SessionProvider, string SessionId,
    string? SessionAddress = null, string? Repo = null, int? Pr = null, double? AfterMinutes = null);

/// <summary>One wake. State is waiting, due, queued, delivered, uncertain, cancelled or refused. Outcome says why
/// it became due. A queued Codex wake awaits pickup from the native queue. Confirmation does not send it again.</summary>
public sealed record CoordinationWake(string Id, string Owner, string MachineId, string Provider, string SessionId,
    string? Address, string Prompt, string? Repo, int? Pr, DateTimeOffset CreatedAtUtc, DateTimeOffset? DueAtUtc,
    DateTimeOffset ExpiresAtUtc, string State = "waiting", string? Outcome = null, CoordinationDelivery? Delivery = null,
    long Order = 0, DateTimeOffset? ClosedAtUtc = null, double? AfterMinutes = null) {
    /// <summary>Present only for an addressed message using the same delivery outbox.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoordinationThreadMessageOrigin? Message { get; init; }

    /// <summary>Matches native Claude UUIDs regardless of hex casing or a provider prefix, including existing stored wakes.</summary>
    public bool MatchesSession(string session) => SameSession(Provider, SessionId, session);

    internal static bool SameSession(string provider, string first, string second) => CoordinationSessions.Same(provider, first, second);
}

/// <summary>A page of wakes and the cursor for the feed's order.</summary>
public sealed record CoordinationWakePage(CoordinationWake[] Items, long? NextOrder);

/// <summary>Starts, holds, or records one wake delivery. An observed receipt confirms pickup of the same queue attempt.</summary>
public sealed record CoordinationWakeDeliveryCommand(string AttemptId, string Stage, string? EvidenceRef = null) {
    /// <summary>A native Claude hook claim whose transcript may prove delivery even if the queue receipt is lost.</summary>
    public const string ClaudeNativeClaim = "claude-hook-rewake-unconfirmed";
    /// <summary>An exact enrolled session claimed addressed input but has not confirmed hook output.</summary>
    public const string ClaudeMessageClaim = "claude-message-inbox-unconfirmed";
    /// <summary>Addressed input printed by the hook and still awaiting a matching native turn.</summary>
    public const string ClaudeMessageQueued = "claude-message-inbox-queued";

    /// <summary>The sending host's time at dispatch, for comparison with its own native turn timestamps.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? QueueSendStartedAtUtc { get; init; }
    /// <summary>The native Claude transcript length immediately before the wake was attached to the turn.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? QueueTranscriptStartByte { get; init; }
}

/// <summary>Whether this host still has Ledger work for an exact Codex chat.</summary>
public sealed record CodexArchiveGuard([property: System.Text.Json.Serialization.JsonRequired] bool Pending) {
    /// <summary>Only present when every pending item is an uncertain result or informational notice from finished work.
    /// This does not authorize archiving, consuming a result or resending it.</summary>
    public DateTimeOffset? UncertainResultsThroughUtc { get; init; }

    public bool BlocksApprovedRemoval(DateTimeOffset approved) =>
        Pending && !(UncertainResultsThroughUtc < approved);

    /// <summary>Turns this host's wake and message deliveries started in the chat, as their receipts name them. A helper's
    /// retirement accepts one of them as the chat's last turn, since the Ledger itself started it. A Ledger that predates
    /// this field leaves it out, and the generated reader then supplies null, so it reads as no turns.</summary>
    public string[] LedgerTurns { get => _ledgerTurns; init => _ledgerTurns = value ?? []; }
    private readonly string[] _ledgerTurns = [];

    /// <summary>The turn a Codex delivery receipt names: codex-turn-&lt;id&gt; after a queue pickup, codex-&lt;route&gt;-&lt;id&gt;
    /// for a submitted turn.</summary>
    public static string? DeliveredTurn(string? evidence) =>
        evidence is { Length: > 42 } && evidence.StartsWith("codex-", StringComparison.Ordinal) && evidence[^37] == '-' &&
        Guid.TryParseExact(evidence[^36..], "D", out var turn) ? turn.ToString("D") : null;
}
