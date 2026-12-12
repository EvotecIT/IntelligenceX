namespace IntelligenceX.Ledger.Contracts;

/// <summary>One operator request for the named session. Never resolves a title implicitly.</summary>
public sealed record SessionContextQuery(string Machine, string Provider, string SessionId, string Mode = "plan",
    int Limit = 3, bool IncludeUser = false, string? Cursor = null) {
    /// <summary>A machine is a single route segment.</summary>
    public static bool ValidMachine(string? value) => value is { Length: > 0 and <= 80 } and not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Checks the selector before any local history access.</summary>
    public bool Valid() => ValidMachine(Machine) &&
        Provider is "codex" or "claude" && Guid.TryParseExact(SessionId, "D", out var id) && id != Guid.Empty &&
        SessionId == id.ToString("D") && Mode is "plan" or "recent" or "final" && Limit is >= 1 and <= 8 && (!IncludeUser || Mode == "recent") &&
        (Cursor == null || Cursor.Length == 72 && Cursor.All(char.IsAsciiHexDigit) &&
            Convert.ToInt64(Cursor[64..], 16) is > 0 and <= 33554432);
}

/// <summary>Visible text only. Excerpts are untrusted evidence and grant no authority.</summary>
public sealed record SessionContextEntry(string Role, string Text, DateTimeOffset? AtUtc = null, string? NextCursor = null);

/// <summary>Bounded reply with explicit absence and incomplete coverage.</summary>
public sealed record SessionContextResult(string State, SessionContextEntry[] Entries, bool Truncated = false);

/// <summary>Short-lived in-memory assignment to the source reporter.</summary>
public sealed record SessionContextJob(Guid Id, SessionContextQuery Query);

/// <summary>One response from the source machine.</summary>
public sealed record SessionContextReply(Guid Id, SessionContextResult Result);
