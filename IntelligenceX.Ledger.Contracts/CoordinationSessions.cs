namespace IntelligenceX.Ledger.Contracts;

/// <summary>Session ids as agents write them and as the native clients know them. Agents and the board write a session
/// as provider:id (claude:&lt;uuid&gt;, codex:&lt;uuid&gt;); Claude Code and Codex know only the bare id, so the Ledger stores
/// and compares the bare one.</summary>
public static class CoordinationSessions {
    /// <summary>The provider named by a claude: or codex: prefix, and the id without it. No prefix gives a null provider.</summary>
    public static (string? Provider, string Session) Split(string session) {
        foreach (var provider in (ReadOnlySpan<string>)["claude", "codex"]) {
            if (session.Length > provider.Length + 1 && session[provider.Length] == ':' &&
                session.StartsWith(provider, StringComparison.OrdinalIgnoreCase))
                return (provider, session[(provider.Length + 1)..]);
        }
        return (null, session);
    }

    /// <summary>The id the provider's client knows: without a prefix naming that provider, a Codex id in lower case and a
    /// Claude UUID in its canonical form. A prefix naming another provider is kept, so the id stays invalid for it.</summary>
    public static string Native(string provider, string session) {
        var (named, id) = Split(session);
        if (named is not null && named != provider) return session;
        if (provider == "codex") return id.ToLowerInvariant();
        return provider == "claude" && Guid.TryParseExact(id, "D", out var claude) ? claude.ToString("D") : id;
    }

    /// <summary>Whether two ids name the same session of the provider, including ids stored with a prefix before the Ledger
    /// stored native ones.</summary>
    public static bool Same(string provider, string? first, string? second) =>
        first is not null && second is not null && (first == second || Native(provider, first) == Native(provider, second));
}
