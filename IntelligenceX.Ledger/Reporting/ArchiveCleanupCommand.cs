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
        IntelligenceX.Ledger archive-cleanup enqueue --config <reporter-json-file> --thread <id> [--agent-config <agent.json>] [--worktree <path>] [--scratch <path>...]
        IntelligenceX.Ledger archive-cleanup status --config <reporter-json-file> --thread <id>
        IntelligenceX.Ledger archive-cleanup cancel --config <reporter-json-file> --thread <id> --request <id>
        """;

    internal static async Task<int> RunAsync(string[] args) {
        if (args.Length < 6 || args[1] is not ("ready" or "status" or "enqueue" or "cancel") || args[2] != "--config" ||
            args[4] != "--thread" || !Guid.TryParse(args[5], out var id) || id == Guid.Empty || (args.Length - 6) % 2 != 0)
            return InvalidArguments();

        string? worktree = null, agentConfig = null;
        var scratch = new List<string>();
        Guid? requestId = null;
        for (var i = 6; i < args.Length; i += 2) {
            if (args[i] == "--worktree" && worktree is null) worktree = args[i + 1];
            else if (args[1] == "enqueue" && args[i] == "--agent-config" && agentConfig is null) agentConfig = args[i + 1];
            else if (args[i] == "--scratch") scratch.Add(args[i + 1]);
            else if (args[i] == "--request" && requestId is null && Guid.TryParseExact(args[i + 1], "D", out var request)) requestId = request;
            else return InvalidArguments();
        }

        try {
            var settings = JsonSerializer.Deserialize<ReporterSettings>(File.ReadAllText(args[3]), LedgerJson.Options)
                ?? throw new InvalidDataException("Missing local reporter configuration.");
            var deferred = new DeferredArchiveStore(settings);
            if (args[1] == "cancel") {
                if (args.Length != 8 || requestId is not { } exact) return InvalidArguments();
                Console.WriteLine(JsonSerializer.Serialize(deferred.Cancel(id, exact), LedgerJson.Options));
                return 0;
            }
            if (requestId is not null) return InvalidArguments();
            var store = new ArchiveCleanupStore(settings);
            if (args[1] == "status") {
                if (args.Length != 6) return InvalidArguments();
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
            if (args[1] == "enqueue") {
                if (matching[0].SourceRootId != DeferredCodexArchive.NativeSourceRoot())
                    throw new InvalidDataException("This chat is outside the Codex home used by the local archive worker.");
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var executable = ConfiguredExecutable(args[3], settings.MachineId, agentConfig);
                var turn = await DeferredCodexArchive.CaptureTurnAsync(id, matching[0].WorkingDirectory, executable, budget.Token).ConfigureAwait(false);
                var job = await deferred.EnqueueAsync(id, matching[0], turn, worktree, scratch, budget.Token).ConfigureAwait(false);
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
