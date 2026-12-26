using System.Runtime.InteropServices;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>A portable inventory for enrollment review. Credentials, paths and session contents stay local.</summary>
internal static class FleetProfile {
    internal static Guid BuildId => typeof(FleetProfile).Assembly.ManifestModule.ModuleVersionId;

    internal static int Print(AgentSettings settings) {
        var processors = Environment.ProcessorCount;
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        var capacity = new MachineCapacity(settings.MachineId, 1, 1, Math.Max(1, processors - 1),
            Math.Max(1, memory / 2), settings.Capabilities, Enabled: false);
        var inventory = new {
            observedAtUtc = DateTimeOffset.UtcNow, platform = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), runtime = Environment.Version.ToString(),
            version = BuildId.ToString("N"), processors, availableMemoryMiB = memory,
            workspaceFreeMiB = WorkspaceFree(settings.WorkspaceRoot), proposed = capacity
        };
        Console.WriteLine(JsonSerializer.Serialize(inventory, LedgerJson.Options));
        return 0;
    }

    internal static async Task<int> ShowDashboardAsync(string clientFile, string project) {
        using var ledger = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(clientFile));
        var view = await ledger.DashboardAsync(project);
        Console.WriteLine($"{view.Project}   {view.AsOfUtc:u}   Policy {view.PolicyRevision}   " +
            (view.AdmissionEnabled ? "Admission open" : "Admission paused"));
        var width = Math.Max(7, view.Machines.Select(m => m.Id.Length).DefaultIfEmpty().Max());
        Console.WriteLine($"{"Machine".PadRight(width)}   Agent           Reporter          Slots   Builds  Age/s   Peak/s  Agent build   Routes and holds");
        static string Number(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";
        foreach (var m in view.Machines) {
            var routes = m.Providers is null ? "unknown" : string.Join(", ", m.Providers);
            Console.WriteLine($"{m.Id.PadRight(width)}   {m.Agent,-15} {m.Reporter,-17} {m.Occupied}/{m.Slots,-5} " +
                $"{m.Builds}/{m.BuildSlots,-5} {Number(m.HeartbeatAgeSeconds),-7} {Number(m.PeakGapSeconds),-7} " +
                $"{m.Version ?? "unknown",-13} {routes} {(m.Enabled ? m.Hold : "disabled")}");
        }
        Console.WriteLine($"Retained requests   {string.Join("   ", view.States.Select(s => $"{s.Key} {s.Value}"))}");
        Console.WriteLine($"Queue p95 {Number(view.P95QueueSeconds)}s   Oldest waiting {Number(view.OldestQueuedSeconds)}s   " +
            $"Rerouted {view.Rerouted}   Unconsumed results {view.PendingResults}");
        Console.WriteLine($"Tokens per measured completion {view.TokensPerCompletion?.ToString("N1") ?? "unknown"}   " +
            $"Coverage {view.MeasuredCompletions}/{view.Completed}   Uncached input {view.UncachedInput:N0}   Output {view.Output:N0}   Wake tokens {view.WakeTokens:N0}");
        Console.WriteLine($"Since {view.MonitoringSinceUtc:u}   Answer hits {view.AnswerHits}   Misses {view.AnswerMisses}   Conflicts {view.ConflictingAnswers}");
        return 0;
    }

    private static long? WorkspaceFree(string root) {
        try {
            return Program.VolumeOf(Path.GetFullPath(root)).AvailableFreeSpace / (1024 * 1024);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) {
            return null;
        }
    }
}
