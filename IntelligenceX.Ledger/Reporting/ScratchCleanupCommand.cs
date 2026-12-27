using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal static class ScratchCleanupCommand {
    internal const string Usage = "IntelligenceX.Ledger cleanup allocate|list|status|inspect|build-env|delete|cancel [--config <agent.json>] [--id <ticket-uuid>]";

    internal static int Run(string[] args) {
        if (args.Length < 2 || args[1] is not ("allocate" or "list" or "status" or "inspect" or "build-env" or "delete" or "cancel") || args.Length % 2 != 0)
            return Invalid();
        string? config = null;
        Guid? id = null;
        for (var index = 2; index < args.Length; index += 2) {
            if (args[index] == "--config" && config is null) config = args[index + 1];
            else if (args[index] == "--id" && id is null && Guid.TryParse(args[index + 1], out var parsed) && parsed != Guid.Empty)
                id = parsed;
            else return Invalid();
        }
        var action = args[1];
        if ((action is "allocate" or "list") == id.HasValue) return Invalid();

        try {
            var store = new ScratchCleanupStore(AgentHost.Load(config ?? AgentHost.DefaultConfigPath()));
            if (action == "list") {
                Console.WriteLine(JsonSerializer.Serialize(store.Inventory(DateTimeOffset.UtcNow, CancellationToken.None), LedgerJson.Options));
                return 0;
            }
            if (action is "inspect" or "build-env") {
                Console.WriteLine(action == "inspect"
                    ? JsonSerializer.Serialize(store.Inspect(id!.Value, CancellationToken.None), LedgerJson.Options)
                    : JsonSerializer.Serialize(store.BuildEnvironment(id!.Value, ScratchCleanupStore.NativeOwner()), LedgerJson.Options));
                return 0;
            }
            var receipt = action == "allocate" ? store.Allocate(ScratchCleanupStore.NativeOwner()) : store.Apply(id!.Value, action);
            Console.WriteLine(JsonSerializer.Serialize(receipt, LedgerJson.Options));
            return 0;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException) {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "unavailable", reason = error is InvalidDataException ? error.Message : error.GetType().Name,
                next = "Check the ticket and owning machine's agent configuration." }, LedgerJson.Options));
            return 1;
        }
    }

    private static int Invalid() {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
