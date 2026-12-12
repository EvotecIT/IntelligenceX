using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Agents;

namespace IntelligenceX.Ledger.Reporting;

// Local to the owning user. Only explicit CLI enrollment creates an executable job.
// A restart reopens the original digest-bound receipt under the same branch lock.
internal static class PrDeliveryQueue {
    internal sealed record Job(string Plan, string Digest, string Leases, string Config, DateTimeOffset? Next,
        string State = "queued", int Steps = 0, int QuietWaits = 0, int? Number = null) {
        internal Job Advance(PrProgress result, DateTimeOffset next) {
            var waiting = (result.CanWait || result.State == "branch-busy") && !result.QueueStopped;
            return this with {
                Next = waiting ? next : null, State = result.State, Steps = Steps + 1,
                QuietWaits = QuietWaits + (waiting ? 1 : 0), Number = result.Number ?? Number
            };
        }
    }

    // Enrollment and the agent already supply full paths. Keep digest comparisons ordinal.
    internal static bool SamePath(string? first, string second) =>
        string.Equals(first, second, ArchiveCleanupStore.PathComparison);

    private static void Save(string path, Job job) =>
        LocalFiles.WriteAtomic(path, JsonSerializer.Serialize(job, LedgerJson.Options));

    internal static string Enqueue(string directory, string file, string digest, string leases, string config) {
        var path = Path.Combine(directory, digest + ".job");
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var receiptPath = Path.Combine(directory, digest + ".json");
        var receipt = PrProgress.ReadReceipt(receiptPath, digest);
        var job = new Job(file, digest, leases, config, DateTimeOffset.UtcNow);
        if (File.Exists(path)) {
            var prior = Read(path);
            if (prior.Digest != digest || !SamePath(prior.Plan, file) || !SamePath(prior.Leases, leases) ||
                !SamePath(prior.Config, config))
                throw new PrHold("queue-identity-mismatch");
            if (prior.Next.HasValue && receipt?.QueueStopped != true) return path;
            job = prior with { State = "queued", Next = job.Next };
        }
        Save(path, job);
        // Only an explicit enqueue under both locks acknowledges a stopped receipt.
        // If interrupted here, recovery still sees the hold.
        if (receipt is { QueueStopped: true })
            LocalFiles.WriteAtomic(receiptPath, JsonSerializer.Serialize(receipt with { QueueStopped = false }, LedgerJson.Options));
        return path;
    }

    private static Job Read(string path) {
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException();
        return JsonSerializer.Deserialize<Job>(File.ReadAllText(path), LedgerJson.Options) ?? throw new InvalidDataException();
    }

    internal static async Task StepAsync(string path, string config, CancellationToken stop) {
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var job = Read(path);
        if (job.Next is not { } due || due > DateTimeOffset.UtcNow || !SamePath(job.Config, config) ||
            job.Digest != Path.GetFileNameWithoutExtension(path)) return;
        var next = job.Advance(new(job.Digest, "invalid-plan"), DateTimeOffset.UtcNow);
        await PrSubmitCommand.RunAsync(["pr-submit", job.Plan, "--apply", job.Digest, "--leases", job.Leases, "--config", config],
            (progress, delay) => next = job.Advance(progress, DateTimeOffset.UtcNow + delay), stop, Path.GetDirectoryName(Path.GetFullPath(path)));
        stop.ThrowIfCancellationRequested();
        Save(path, next);
    }

    // Resume after the last scheduled path even when every save failed and all jobs remain due.
    internal static IEnumerable<string> RoundRobin(IEnumerable<string> paths, string? cursor) =>
        paths.OrderBy(path => string.CompareOrdinal(path, cursor) <= 0).ThenBy(path => path, StringComparer.Ordinal);

    internal static async Task RunAsync(string state, string config, CancellationToken stop) {
        var directory = Path.Combine(state, "pr-delivery");
        var running = new Dictionary<string, Task>();
        string? cursor = null;
        while (!stop.IsCancellationRequested) {
            try {
                foreach (var path in running.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToArray()) running.Remove(path);
                if (Directory.Exists(directory)) {
                    foreach (var path in RoundRobin(Directory.EnumerateFiles(directory, "*.job"), cursor)) {
                        if (running.Count >= 4 || stop.IsCancellationRequested) break;
                        if (running.ContainsKey(path)) continue;
                        try {
                            var job = Read(path);
                            if (!SamePath(job.Config, config) || job.Digest != Path.GetFileNameWithoutExtension(path) ||
                                job.Next is not { } due || due > DateTimeOffset.UtcNow) continue;
                            cursor = path;
                            var execution = ExecuteAsync(path, config, stop);
                            if (!execution.IsCompleted) running[path] = execution;
                        } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) {
                            // A malformed or locked job never authorizes a send.
                        }
                    }
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stop); } catch (OperationCanceledException) { break; }
        }
        await Task.WhenAll(running.Values);
    }

    private static async Task ExecuteAsync(string path, string config, CancellationToken stop) {
        try { await StepAsync(path, config, stop); }
        catch (Exception ex) {
            Console.Error.WriteLine("PR delivery worker held: " + ex.GetType().Name);
        }
    }
}
