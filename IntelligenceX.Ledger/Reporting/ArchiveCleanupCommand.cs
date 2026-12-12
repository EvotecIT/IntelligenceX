using System.Text.Json;
using IntelligenceX.Codex;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Ledger.Reporting;

internal static class ArchiveCleanupCommand {
    internal const string Usage = """
        IntelligenceX.Ledger archive-cleanup ready --config <reporter-json-file> --thread <id> [--worktree <path>] [--scratch <path>...]
        IntelligenceX.Ledger archive-cleanup enqueue --thread <id> [--config <reporter-json-file>] [--agent-config <agent.json>] [--worktree <path>] [--scratch <path>...] [--delete-worktree true]
        IntelligenceX.Ledger archive-cleanup retire-helper --thread <id> --turn <completed-turn-id> --requester <original-session-id> --accepted-result <receipt-id> [--config <reporter-json-file>] [--agent-config <agent.json>]
        IntelligenceX.Ledger archive-cleanup brief --thread <id> [--config <reporter-json-file>]
        IntelligenceX.Ledger archive-cleanup status --config <reporter-json-file> --thread <id>
        IntelligenceX.Ledger archive-cleanup cancel --config <reporter-json-file> --thread <id> --request <id>
        IntelligenceX.Ledger archive-cleanup delete-worktree --config <reporter-json-file> --thread <id> --request <id>
        IntelligenceX.Ledger archive-cleanup restore-worktree --config <reporter-json-file> --thread <id> --request <id>
        """;

    internal static async Task<int> RunAsync(string[] args) {
        if (args.Length < 4 || args[1] is not ("ready" or "brief" or "status" or "enqueue" or "retire-helper" or "cancel" or "delete-worktree" or "restore-worktree") ||
            args.Length % 2 != 0)
            return InvalidArguments();

        var action = args[1];
        var needsRequest = action is "cancel" or "delete-worktree" or "restore-worktree";
        string? worktree = null, agentConfig = null, reporterConfig = null;
        var scratch = new List<string>();
        Guid? requestId = null, threadId = null;
        Guid? helperTurn = null, requester = null;
        string? acceptance = null;
        var deleteWorktree = false;
        for (var i = 2; i < args.Length; i += 2) {
            var value = args[i + 1];
            if (args[i] == "--config" && reporterConfig is null) reporterConfig = value;
            else if (args[i] == "--thread" && threadId is null && Guid.TryParse(value, out var thread) && thread != Guid.Empty) threadId = thread;
            else if (action is "enqueue" or "ready" && args[i] == "--worktree" && worktree is null) worktree = value;
            else if (action is "enqueue" or "retire-helper" && args[i] == "--agent-config" && agentConfig is null) agentConfig = value;
            else if (action == "retire-helper" && args[i] == "--turn" && helperTurn is null && Guid.TryParseExact(value, "D", out var completed)) helperTurn = completed;
            else if (action == "retire-helper" && args[i] == "--requester" && requester is null && Guid.TryParseExact(value, "D", out var parent)) requester = parent;
            else if (action == "retire-helper" && args[i] == "--accepted-result" && acceptance is null) acceptance = value;
            else if (action == "enqueue" && args[i] == "--delete-worktree" && value == "true" && !deleteWorktree) deleteWorktree = true;
            else if (action is "enqueue" or "ready" && args[i] == "--scratch") scratch.Add(value);
            else if (needsRequest && args[i] == "--request" && requestId is null &&
                Guid.TryParseExact(value, "D", out var request) && request != Guid.Empty) requestId = request;
            else return InvalidArguments();
        }
        if (threadId is not { } id || needsRequest != requestId.HasValue) return InvalidArguments();
        HelperRetirement? helper = null;
        if (action == "retire-helper") {
            if (helperTurn is not { } accepted || requester is not { } caller || acceptance is null) return InvalidArguments();
            helper = new(id, accepted, caller, acceptance);
            if (!helper.ValidFor(id, accepted.ToString("D"))) return InvalidArguments();
        }

        try {
            if (reporterConfig is null) {
                agentConfig ??= AgentHost.DefaultConfigPath();
                reporterConfig = AgentHost.Load(agentConfig).ReporterConfig;
            }
            var settings = JsonSerializer.Deserialize<ReporterSettings>(File.ReadAllText(reporterConfig), LedgerJson.Options)
                ?? throw new InvalidDataException("Missing local reporter configuration.");
            var deferred = new DeferredArchiveStore(settings);
            if (requestId is { } exact) {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var job = action switch {
                    "cancel" => deferred.Cancel(id, exact),
                    "restore-worktree" => await deferred.RestoreWorktreeAsync(id, exact, budget.Token).ConfigureAwait(false),
                    _ => deferred.RequestWorktreeDeletion(id, exact)
                };
                Console.WriteLine(JsonSerializer.Serialize(job, LedgerJson.Options));
                return 0;
            }
            var store = new ArchiveCleanupStore(settings);
            if (action == "brief") {
                if (deferred.Brief(id) is not { } brief) throw new InvalidDataException("No deferred archive for this chat.");
                Console.WriteLine(JsonSerializer.Serialize(brief, LedgerJson.Options));
                return 0;
            }
            if (action == "status") {
                var (registration, receipt) = store.Read(id);
                var scheduled = deferred.Status(id);
                if (registration is null && scheduled is null) {
                    Console.Error.WriteLine("No archive cleanup registration for this chat.");
                    return 1;
                }
                Console.WriteLine(JsonSerializer.Serialize(new { registration, receipt, scheduled }, LedgerJson.Options));
                return 0;
            }

            var roots = LocalAgentWorkStateService.DiscoverRoots().Where(root =>
                root.SourceKind == UsageSourceKind.LocalLogs && root.ProviderId == "codex");
            var observed = await CodexAgentSessionMetadataReader.ReadAvailableAsync(roots).ConfigureAwait(false);
            var matching = observed.Sessions.Where(session => Guid.TryParse(session.Id, out var actualId) && actualId == id)
                .Take(2).ToArray();
            if (matching.Length != 1) throw new InvalidDataException("The exact chat could not be resolved to one local Codex source.");
            if (action is "enqueue" or "retire-helper") {
                if (matching[0].SourceRootId != DeferredCodexArchive.NativeSourceRoot())
                    throw new InvalidDataException("This chat is outside the Codex home used by the local archive worker.");
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var executable = ConfiguredExecutable(reporterConfig, settings.MachineId, agentConfig);
                var turn = await DeferredCodexArchive.CaptureTurnAsync(id, matching[0].WorkingDirectory, executable, budget.Token).ConfigureAwait(false);
                var job = await deferred.EnqueueAsync(id, matching[0], turn, worktree, scratch, budget.Token, deleteWorktree, helper).ConfigureAwait(false);
                Console.WriteLine(JsonSerializer.Serialize(job, LedgerJson.Options));
            } else {
                var registered = store.Register(id, matching[0], worktree, scratch, DateTimeOffset.UtcNow);
                Console.WriteLine(JsonSerializer.Serialize(registered, LedgerJson.Options));
            }
            return 0;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or NotSupportedException or OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception) {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static string ConfiguredExecutable(string reporterConfig, string machine, string? agentConfig) {
        var reporter = Path.GetFullPath(reporterConfig);
        try {
            var agent = AgentHost.Load(agentConfig ?? Path.Combine(Path.GetDirectoryName(reporter)!, "agent.json"));
            if (agent.MachineId != machine || !ArchiveCheckout.SamePath(Path.GetFullPath(agent.ReporterConfig), reporter) ||
                string.IsNullOrWhiteSpace(agent.CodexExecutable))
                throw new InvalidDataException("The agent configuration does not match the reporter or has no Codex executable.");
            return agent.CodexExecutable;
        } catch (FileNotFoundException) when (agentConfig is null) {
            return "codex";
        }
    }

    private static int InvalidArguments() {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
