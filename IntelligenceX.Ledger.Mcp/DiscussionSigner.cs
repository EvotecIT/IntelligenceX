using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Only the native launcher identifies the session. MCP arguments cannot supply a different identity.</summary>
public sealed class DiscussionSigner(string configPath) {
    private readonly string _directory = DiscussionKeyStore.DirectoryFor(configPath);
    private readonly string? _codex = Environment.GetEnvironmentVariable("CODEX_THREAD_ID");
    private readonly string? _claude = Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID");

    private readonly ClaudeSessionRegistration _registration = new();

    internal (string Provider, string SessionId) Identity() {
        var native = ParseIdentity(_codex, _claude);
        if (native.Provider == "claude") {
            var profile = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            _registration.Verify(profile, native.SessionId);
        }
        return native;
    }

    internal static (string Provider, string SessionId) ParseIdentity(string? codex, string? claude) {
        var value = codex ?? claude;
        if ((codex is null) == (claude is null) || value is not { Length: 36 } ||
            !Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty ||
            !string.Equals(value, id.ToString("D"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Discussion requires exactly one native session UUID.");
        return (codex is null ? "claude" : "codex", id.ToString("D"));
    }

    internal DiscussionCommand Sign(DiscussionCommand command) {
        var (provider, id) = Identity();
        if (command.SenderProvider != provider || command.SenderSessionId != id)
            throw new InvalidOperationException("Discussion sender differs from the native session.");
        using var key = DiscussionKeyStore.Open(_directory, provider, Guid.Parse(id));
        return command with { Proof = DiscussionProof.Create(command, key) };
    }
}
