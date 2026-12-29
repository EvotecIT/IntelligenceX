using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal static class ScratchCleanupCommand {
    internal const string Usage = "IntelligenceX.Ledger cleanup allocate|list|audit|status|inspect|build-env|delete|cancel [--config <agent.json>] [--id <ticket-uuid>]\n" +
        "       IntelligenceX.Ledger cleanup assess --trusted-checkout <path>\n" +
        "       IntelligenceX.Ledger cleanup run [--config <agent.json>] --foreground <program> [args...]";

    internal static int Run(string[] args) {
        if (args is [_, "assess", "--trusted-checkout", var path]) {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try {
                var root = Path.GetFullPath(path);
                if (ArchiveCleanupStore.PathState(root) != "directory-present" ||
                    ArchiveCheckout.CaptureAsync(root, timeout.Token).GetAwaiter().GetResult() is not { } checkout ||
                    !ArchiveCheckout.SamePath(root, checkout.Root)) throw new InvalidDataException();
                var disposition = checkout.AssessAsync(timeout.Token).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(new { checkout.Head, checkout.Linked, disposition, automaticRemoval = false }));
                return 0;
            } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                OperationCanceledException or ArgumentException or System.ComponentModel.Win32Exception) {
                Console.Error.WriteLine("Checkout assessment unavailable. Keep the directory.");
                return 1;
            }
        }
        if (args is [_, "run", "--foreground", _, ..] or [_, "run", "--config", _, "--foreground", _, ..]) {
            var split = args[2] == "--foreground" ? 3 : 5;
            return RunWithScratch(split == 5 ? args[3] : AgentHost.DefaultConfigPath(), args[split..]);
        }
        if (args.Length < 2 || args[1] is not ("allocate" or "list" or "audit" or "status" or "inspect" or "build-env" or "delete" or "cancel") || args.Length % 2 != 0)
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
        if (action != "allocate" && (action is "list" or "audit") == id.HasValue) return Invalid();

        try {
            var store = new ScratchCleanupStore(AgentHost.Load(config ?? AgentHost.DefaultConfigPath()));
            if (action == "audit") {
                var audit = store.Audit(CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(audit, LedgerJson.Options));
                return audit.Incomplete ? 1 : 0;
            }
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
            var receipt = action switch {
                "allocate" when id is { } ticket => store.RetryAllocation(ticket, ScratchCleanupStore.NativeOwner()),
                "allocate" => store.Allocate(ScratchCleanupStore.NativeOwner()),
                _ => store.Apply(id!.Value, action)
            };
            Console.WriteLine(JsonSerializer.Serialize(receipt, LedgerJson.Options));
            return 0;
        } catch (ScratchAllocationInterrupted error) {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "allocating", id = error.TicketId,
                reason = error.InnerException!.GetType().Name, next = error.Message }, LedgerJson.Options));
            return 1;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException) {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "unavailable", reason = error is InvalidDataException ? error.Message : error.GetType().Name,
                next = "Check the ticket and owning machine's agent configuration." }, LedgerJson.Options));
            return 1;
        }
    }

    // Only the foreground program gets this allocation. Normal output paths stay in the caller's working directory.
    private static int RunWithScratch(string config, string[] command) {
        try {
            var owner = ScratchCleanupStore.NativeOwner() ?? throw new InvalidDataException("native-scratch-owner-required");
            var store = new ScratchCleanupStore(AgentHost.Load(config));
            var job = store.Allocate(owner);
            Console.Error.WriteLine($"Ledger temporary storage {job.Id:D}");
            var started = false;
            var ended = false;
            try {
                var start = new System.Diagnostics.ProcessStartInfo(command[0]) { UseShellExecute = false };
                foreach (var argument in command.Skip(1)) start.ArgumentList.Add(argument);
                foreach (var pair in store.BuildEnvironment(job.Id, owner)) start.Environment[pair.Key] = pair.Value;
                using var process = System.Diagnostics.Process.Start(start) ?? throw new IOException("Unable to start child.");
                started = true;
                process.WaitForExit();
                ended = true;
                return process.ExitCode;
            } finally {
                if (!started || ended) {
                    ReportRelease(store, job.Id, owner, Console.Error);
                }
            }
        } catch (ScratchAllocationInterrupted error) {
            Console.Error.WriteLine(error.Message);
            return 1;
        } catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or
            UnauthorizedAccessException or JsonException or ArgumentException or System.ComponentModel.Win32Exception) {
            Console.Error.WriteLine($"Scratch command failed ({e.GetType().Name}). Check cleanup list before retrying.");
            return 1;
        }
    }

    // A sweep can briefly own the ticket lock. Never let a cleanup error replace the foreground exit code.
    internal static void ReportRelease(ScratchCleanupStore store, Guid id, ScratchOwner owner, TextWriter output) {
        try {
            string message;
            try {
                var receipt = store.ReleaseTemporary(id, owner);
                message = $"{receipt.State}. {receipt.Next}";
            } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or JsonException or FormatException or KeyNotFoundException) {
                message = $"release unconfirmed ({error.GetType().Name}). Check cleanup status --id {id:D} before retrying cleanup.";
            }
            output.WriteLine($"Ledger temporary storage {id:D} {message}");
        } catch (Exception error) when (error is IOException or ObjectDisposedException) {
            // The caller closed stderr. The ticket remains visible to its owner through cleanup list.
        }
    }

    private static int Invalid() {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
