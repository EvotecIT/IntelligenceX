using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Catalog;

/// <summary>Bounded read of local receipts. Never output identifiers, paths, prompts, arbitrary job state strings or proof.</summary>
internal sealed class HousekeepingMetrics {
    private const int FileLimit = 10000;
    public int Jobs { get; private set; }
    public int Receipts { get; private set; }
    public int MissingReceipts { get; private set; }
    public int Unconfirmed { get; private set; }
    public long Steps { get; private set; }
    public long QuietWaits { get; private set; }
    public int Invalid { get; private set; }
    public bool Truncated { get; private set; }
    public bool Unavailable { get; private set; }
    public bool Partial => Unavailable || Truncated || Invalid > 0 || MissingReceipts > 0;
    public Dictionary<string, int> States { get; } = [];

    private void Count(string state) => States[state] = States.GetValueOrDefault(state) + 1;

    private static T Read<T>(string file) {
        var info = new FileInfo(file);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length is <= 0 or > 131072)
            throw new InvalidDataException();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(file), LedgerJson.Options) ?? throw new InvalidDataException();
    }

    private delegate void Observe(HousekeepingMetrics metrics, string id, string? job, string? receipt);

    // Take keys together so an enrollment and its independently written receipt count only once.
    private static HousekeepingMetrics Scan(string directory, Observe observe) {
        var result = new HousekeepingMetrics();
        try {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return new() { Unavailable = true };
            var files = Directory.EnumerateFiles(directory).Where(f => Path.GetExtension(f) is ".job" or ".json")
                .Take(FileLimit + 1).ToArray();
            result.Truncated = files.Length > FileLimit;
            foreach (var group in files.Take(FileLimit).GroupBy(file => Path.GetFileNameWithoutExtension(file))) {
                try {
                    observe(result, group.Key, group.FirstOrDefault(f => Path.GetExtension(f) == ".job"),
                        group.FirstOrDefault(f => Path.GetExtension(f) == ".json"));
                } catch (Exception ex) when (HousekeepingCommand.LocalError(ex)) { result.Invalid++; }
            }
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            // Queues are created lazily on first use.
        } catch (Exception ex) when (HousekeepingCommand.LocalError(ex)) { result.Unavailable = true; }
        return result;
    }

    private static bool Digest(string id) => id.Length == 64 && id.All(Uri.IsHexDigit);

    internal static HousekeepingMetrics Delivery(string state, string config) =>
        Scan(Path.Combine(state, "pr-delivery"), (view, key, path, receipt) => {
            if (!Digest(key)) throw new InvalidDataException();
            var job = path is null ? null : Read<PrDeliveryQueue.Job>(path);
            if (job is not null) {
                if (job.Digest != key || !PrDeliveryQueue.SamePath(job.Config, config) || !Path.IsPathFullyQualified(job.Plan) ||
                    job.QuietWaits < 0 || job.Steps < job.QuietWaits || string.IsNullOrEmpty(job.State)) throw new InvalidDataException();
                view.Jobs++;
                view.Steps += job.Steps;
                view.QuietWaits += job.QuietWaits;
            }
            var progress = receipt is null ? null : Read<PrProgress>(receipt);
            if (progress is not null) {
                if (progress.Digest != key || string.IsNullOrEmpty(progress.State)) throw new InvalidDataException();
                view.Receipts++;
                if (progress.Pending is not null) view.Unconfirmed++;
            } else if (job is { Steps: > 0 } && job.State != "branch-busy") view.MissingReceipts++;
            var status = progress?.State ?? job!.State;
            var paused = job is not null && File.Exists(job.Plan + ".pause");
            view.Count(status switch {
                _ when progress?.Pending is not null => "unconfirmed",
                "complete" when progress is not null => "complete",
                _ when job?.State.StartsWith("held-", StringComparison.Ordinal) == true || job?.State == "invalid-plan" => "failed",
                "merged" or "ready" when progress is not null => status,
                _ when paused => "paused",
                _ when progress is { QueueStopped: true, CanWait: true } => "held",
                "agent-required" or "discussion-changed" => "attention",
                _ when job is null && progress?.CanWait == true => "foregroundWaiting",
                "queued" or "branch-busy" or "settling" or "waiting" or "cleanup-pending" when job?.Next is not null => "waiting",
                _ => "held"
            });
        });

    internal static HousekeepingMetrics Topics(string state, string config) =>
        Scan(TopicCloseoutQueue.DirectoryFor(state), (view, key, path, receipt) => {
            if (!Digest(key)) throw new InvalidDataException();
            var job = path is null ? null : Read<TopicJob>(path);
            if (job is not null) {
                if (job.Digest != key || !PrDeliveryQueue.SamePath(job.Config, config) || !Path.IsPathFullyQualified(job.File))
                    throw new InvalidDataException();
                view.Jobs++;
            }
            if (receipt is null) { view.MissingReceipts++; return; }
            var result = Read<TopicReceipt>(receipt);
            if (result.Digest != key || !OwnerTopics.ValidId(result.TopicId)) throw new InvalidDataException();
            view.Receipts++;
            if (result.Pending is not null) view.Unconfirmed++;
            view.Count(result.State switch {
                "complete" when result.Pending is null && result.CompletedAtUtc.HasValue => "complete",
                _ when job is not null && File.Exists(job.File + ".pause") => "paused",
                _ when result.Pending is not null => "unconfirmed",
                "queued" or "retry" or "issue-verified" when job is not null => "waiting",
                _ => "held"
            });
        });

    internal static HousekeepingMetrics Scratch(AgentSettings settings) =>
        Scan(Path.Combine(settings.StateDirectory, "scratch-cleanup"), (view, key, job, receipt) => {
            if (job is not null || receipt is null) throw new InvalidDataException();
            var ticket = Read<ScratchCleanupReceipt>(receipt);
            if (key != ticket.Id.ToString("N") || ticket.Machine != settings.MachineId) throw new InvalidDataException();
            view.Receipts++;
            view.Count(ticket.State switch {
                "allocated" or "deleted" or "cancelled" => ticket.State,
                "temporary" or "temporary-claim" or "queued" or "claiming" or "deleting" or "finalizing" => "waiting",
                _ => "held"
            });
        });

    internal static HousekeepingMetrics Archives(AgentSettings settings) {
        try {
            var reporter = Read<ReporterSettings>(settings.ReporterConfig);
            if (reporter.MachineId != settings.MachineId || !Path.IsPathFullyQualified(reporter.SpoolDirectory) ||
                !Directory.Exists(reporter.SpoolDirectory)) return new() { Unavailable = true };
            return Scan(Path.Combine(reporter.SpoolDirectory, "deferred-archives"), (view, key, job, receipt) => {
                if (job is not null || receipt is null) throw new InvalidDataException();
                var archive = Read<DeferredArchiveRequest>(receipt);
                if (archive.Target is null || key != archive.Target.ThreadId.ToString("D") ||
                    archive.Target.Machine != settings.MachineId) throw new InvalidDataException();
                view.Jobs++;
                if (archive.MayHaveSent) view.Unconfirmed++;
                view.Count(archive.State switch {
                    "archived" when archive.CleanupPending => "cleanupPending",
                    "archived" when archive.WorktreeCleanup?.StartsWith("held:", StringComparison.Ordinal) == true => "cleanupHeld",
                    "archived" or "cancelled" or "waiting-for-writer" => archive.State,
                    _ when archive.MayHaveSent => "unconfirmed",
                    "queued" => "waiting",
                    _ => "held"
                });
            });
        } catch (Exception ex) when (HousekeepingCommand.LocalError(ex)) { return new() { Unavailable = true }; }
    }
}
