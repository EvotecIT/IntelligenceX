using System.Net;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>This machine's local coordination store, which the agent service serves while the Ledger can't be reached.
/// Its client file sits beside the session's Ledger client file. New asks for this machine go there when the Ledger is
/// unreachable, and every request it holds is answered from there, so a request never exists in both places.</summary>
/// <remarks>The agent writes the file when its store starts and removes it when it stops, and a session's tools may have
/// started before either, so the file is read again whenever it changes.</remarks>
public sealed class LocalRoute {
    internal const string FileName = "local-client.json";
    public static readonly LocalRoute None = new(null);

    private readonly string? _file;
    private readonly object _gate = new();
    private (DateTime Written, long Length)? _seen;
    private Store? _store;

    private readonly string? _nativeClaudeSession;

    private readonly bool _unidentifiedClaude;

    private LocalRoute(string? file, string? nativeClaudeSession = null, bool claudeCode = false) {
        _file = file;
        _nativeClaudeSession = nativeClaudeSession?.Trim();
        _unidentifiedClaude = claudeCode && string.IsNullOrEmpty(_nativeClaudeSession);
    }

    private static string? OptionalFile(string path) {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>The local store's client and machine.</summary>
    internal sealed record Store(LedgerReadClient Client, string MachineId);

    /// <summary>The local route for this coordination client file. The agent may not have written its file yet.</summary>
    public static LocalRoute Load(string coordinationConfig) =>
        Load(coordinationConfig, Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID"),
            Environment.GetEnvironmentVariable("CLAUDECODE") is { Length: > 0 });

    internal static LocalRoute Load(string coordinationConfig, string? nativeClaudeSession, bool claudeCode = false) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(coordinationConfig))!, FileName), nativeClaudeSession, claudeCode);

    internal static LocalRoute For(LedgerReadClient client, string machineId) => new(null) { _store = new(client, machineId) };

    // Background helpers and their host share an MCP process. Until a job returns, neither
    // can safely claim this inbox for a new follow-up. Read the current claim on each call.
    internal void RequireDistinctInbox((string Provider, string SessionId) destination) {
        if (!SharedInbox(destination)) return;
        throw new ModelContextProtocol.McpException("""{"outcome":"refused","reason":"shared-claude-job-inbox","hint":"Return follow-ups with the helper result or wait for the background job to finish."}""");
    }

    internal bool SharedInbox((string Provider, string SessionId) destination) {
        // An explicit session/provider can select a return address, but cannot give a subagent an independent inbox.
        var claimed = destination.Provider == "claude" ? destination.SessionId : null;
        if (_file is null || (!_unidentifiedClaude && claimed is null && string.IsNullOrEmpty(_nativeClaudeSession))) return false;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(_file))!;
        var config = Path.Combine(root, "agent.json");
        try {
            var pointer = Path.Combine(Path.GetDirectoryName(_file)!, "inbox-agent-path");
            var customConfig = OptionalFile(pointer)?.Trim();
            if (customConfig is not null) {
                if (!Path.IsPathFullyQualified(customConfig)) throw new InvalidDataException("Invalid agent path.");
                config = customConfig;
            }
            var json = customConfig is null ? OptionalFile(config) : File.ReadAllText(config);
            string? state = json is null ? Path.Combine(root, "agent") : null;
            if (json is not null) {
                using var settings = System.Text.Json.JsonDocument.Parse(json);
                foreach (var property in settings.RootElement.EnumerateObject()) {
                    if (!property.Name.Equals("stateDirectory", StringComparison.OrdinalIgnoreCase)) continue;
                    if (property.Value.GetString() is not { Length: > 0 } custom)
                        throw new InvalidDataException("Invalid agent state directory.");
                    state = Path.GetFullPath(custom);
                    if (Path.IsPathFullyQualified(custom)) continue;
                    // Legacy relative paths depend on the launching directory. Verify the agent's own
                    // config marker before relying on an empty job list from that location.
                    using var marker = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(state, "agent-process.json")));
                    if (!CurrentAgent(marker.RootElement, config))
                        throw new InvalidDataException("Cannot locate the configured agent state directory.");
                }
            }
            if (state is null) throw new InvalidDataException("Missing agent state directory.");
            return ClaudeAppJobs.SharesInbox(state, claimed, _nativeClaudeSession, _unidentifiedClaude);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidOperationException or InvalidDataException or ArgumentException) {
            throw new ModelContextProtocol.McpException("Cannot verify the Claude inbox owner.", error);
        }
    }

    private static bool CurrentAgent(System.Text.Json.JsonElement marker, string config) {
        if (!marker.TryGetProperty("config", out var source) || !string.Equals(source.GetString(), Path.GetFullPath(config),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !marker.TryGetProperty("pid", out var id) || !id.TryGetInt32(out var pid) || pid <= 0 ||
            !marker.TryGetProperty("startedAtUtc", out var timestamp) || !timestamp.TryGetDateTimeOffset(out var started)) return false;
        try {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            // Match the installer's tolerance for process start times sampled by separate runtimes.
            return !process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - started.UtcDateTime).TotalSeconds) <= 2;
        } catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }

    /// <summary>The local store as the client file describes it now, or null while there is none.</summary>
    internal Store? Current() {
        if (_file is null) return _store;
        lock (_gate) {
            var info = new FileInfo(_file);
            (DateTime, long)? seen = info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
            if (seen == _seen) return _store;
            _seen = seen;
            _store = null;
            if (seen is null) return null;
            // A damaged local file leaves the tools on the Ledger alone; a rewrite of it is read again.
            try {
                var settings = CoordinationClientSettings.Load(_file);
                if (settings.MachineId is { Length: > 0 } machine) _store = new(LedgerReadClient.ForCoordination(settings), machine);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) {
            }
            return _store;
        }
    }

    /// <summary>The local store when it holds this request, otherwise null. Only the store's own "not found" says it
    /// doesn't: a store that can't answer may hold it, so the request must not go to the Ledger instead, and its error
    /// is the caller's result.</summary>
    internal async Task<Store?> HolderAsync(string requestId, CancellationToken token) {
        if (Current() is not { } store) return null;
        try {
            await store.Client.RequestAsync(requestId, token).ConfigureAwait(false);
            return store;
        } catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) {
            return null;
        }
    }

    /// <summary>The local client for a request the local store holds, otherwise the Ledger's.</summary>
    internal async Task<LedgerReadClient> ClientForAsync(string requestId, LedgerReadClient ledger, CancellationToken token) =>
        (await HolderAsync(requestId, token).ConfigureAwait(false))?.Client ?? ledger;
}
