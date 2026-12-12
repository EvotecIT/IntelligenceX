using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Catalog;

internal static class TopicCloseoutCommand {
    internal const string Usage = "topic-closeout <plan.json> [--apply <digest> [--config <agent.json>] [--enqueue]]";

    internal static async Task<int> RunAsync(string[] args) {
        try {
            if (args.Length == 0) return Help();
            var file = Path.GetFullPath(args[0]);
            var (plan, digest) = TopicCloseoutPlan.Read(file);
            if (args.Length == 1) {
                plan.VerifyEvidence();
                Console.WriteLine(JsonSerializer.Serialize(new { digest, plan }, LedgerJson.Options));
                return 0;
            }
            var enqueue = args[^1] == "--enqueue";
            var count = args.Length - (enqueue ? 1 : 0);
            if (count is not (3 or 5) || args[1] != "--apply" || args[2] != digest || count == 5 && args[3] != "--config")
                return Help();
            var config = Path.GetFullPath(count == 5 ? args[4] : AgentHost.DefaultConfigPath());
            var state = AgentHost.Load(config).StateDirectory;
            var directory = TopicCloseoutQueue.DirectoryFor(state);
            Directory.CreateDirectory(directory);
            var job = new TopicJob(config, file, digest);
            var result = await TopicCloseoutQueue.ProcessAsync(directory, job, enqueue, false, CancellationToken.None);
            Console.WriteLine(JsonSerializer.Serialize(result, LedgerJson.Options));
            return result.State == "complete" || enqueue && result.State == "queued" ? 0 : 1;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or ArgumentException or InvalidDataException or NotSupportedException) {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "held", reason = Reason(ex) }));
            return 1;
        }
    }

    internal static string Reason(Exception ex) => ex is TopicHold ? ex.Message : ex.GetType().Name;

    private static int Help() {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}

internal sealed record TopicJob(string Config, string File, string Digest);

/// <summary>One local worker, with foreground and background runs serialized by exact issue ID.
/// The immutable job points at the reviewed source. Only receipt transitions authorize another step.</summary>
internal static class TopicCloseoutQueue {
    internal static string DirectoryFor(string state) => Path.Combine(Path.GetFullPath(state), "topic-closeout");
    private static void Save<T>(string file, T value) => LocalFiles.WriteAtomic(file, JsonSerializer.Serialize(value, LedgerJson.Options));

    private static T Read<T>(string file) {
        if (new FileInfo(file).Length > 65536) throw new TopicHold("oversized-state");
        return JsonSerializer.Deserialize<T>(File.ReadAllText(file), LedgerJson.Options) ?? throw new TopicHold("invalid-state");
    }

    internal static async Task<TopicReceipt> ProcessAsync(string directory, TopicJob job, bool enqueue, bool background,
        CancellationToken stop, ITopicRemote? testRemote = null) {
        var path = Path.Combine(directory, job.Digest);
        var receiptFile = path + ".json";
        var jobFile = path + ".job";
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var receipt = File.Exists(receiptFile) ? Read<TopicReceipt>(receiptFile) : null;
        if (receipt is not null && (receipt.Digest != job.Digest || receipt.Pending is not (null or "issue" or "board") ||
            receipt.State is not ("queued" or "retry" or "sending" or "issue-verified" or "complete" or "held") ||
            receipt.Retries is < 0 or > 3 || receipt.State == "sending" && receipt.Pending is null) ||
            (background || File.Exists(jobFile)) && job != Read<TopicJob>(jobFile))
            throw new TopicHold("identity-mismatch");
        void Retire() {
            if (File.Exists(jobFile)) File.Move(jobFile, jobFile + ".stopped", overwrite: true);
        }
        if (receipt?.State is "complete" or "held") Retire();
        if (receipt?.State == "complete") return receipt;
        if (background && (receipt is null || receipt.State == "held" || receipt.RetryAtUtc > DateTimeOffset.UtcNow))
            return receipt ?? throw new TopicHold("missing-receipt");
        void Record(TopicReceipt value) {
            Save(receiptFile, value);
            receipt = value;
            if (value.State is "complete" or "held") Retire();
        }
        try {
            var (plan, digest) = TopicCloseoutPlan.Read(job.File);
            if (digest != job.Digest || receipt is not null && receipt.TopicId != plan.TopicId) throw new TopicHold("plan-changed");
            receipt ??= new(digest, plan.TopicId);
            void Active() {
                stop.ThrowIfCancellationRequested();
                if (background && job != Read<TopicJob>(jobFile)) throw new TopicHold("job-changed");
                var now = DateTimeOffset.UtcNow;
                if (now >= plan.ExpiresAtUtc || plan.ExpiresAtUtc > now.AddDays(1) ||
                    File.Exists(job.File + ".pause") || TopicCloseoutPlan.Read(job.File).Digest != digest)
                    throw new TopicHold("expired-paused-or-changed");
                plan.VerifyEvidence();
                stop.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow >= plan.ExpiresAtUtc) throw new TopicHold("expired");
            }
            if (enqueue) {
                Active();
                Save(jobFile, job);
                Record(receipt with { State = "queued", Reason = null, Retries = 0, RetryAtUtc = null });
                return receipt;
            }
            var key = LedgerScope.Id("issue", plan.IssueId);
            using var issue = new FileStream(Path.Combine(directory, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var remote = testRemote ?? new TopicGitHub(plan, directory);
            return await new TopicCloseout(plan, remote, Record, Active, TimeProvider.System)
                .ApplyAsync(receipt with { RetryAtUtc = null }, stop);
        } catch (Exception ex) when (receipt is not null && receipt.State != "complete" && ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or KeyNotFoundException or InvalidOperationException or FormatException or NotSupportedException) {
            // Never authorize another mutation from a transient failure. The pending marker survives every retry.
            var retry = background && ex is IOException and not TopicHold && receipt.Retries < 3;
            Record(receipt with {
                State = retry ? "retry" : "held", Reason = TopicCloseoutCommand.Reason(ex),
                RetryAtUtc = retry ? DateTimeOffset.UtcNow.AddSeconds(15 << receipt.Retries) : null,
                Retries = receipt.Retries + (retry ? 1 : 0)
            });
            return receipt;
        }
    }

    internal static async Task RunAsync(string state, string config, CancellationToken stop) {
        var directory = DirectoryFor(state);
        while (!stop.IsCancellationRequested) {
            try { await SweepAsync(directory, config, stop); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            await Task.Delay(TimeSpan.FromSeconds(15), stop);
        }
    }

    internal static async Task SweepAsync(string directory, string config, CancellationToken stop, ITopicRemote? testRemote = null) {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.job")) {
            stop.ThrowIfCancellationRequested();
            try {
                var job = Read<TopicJob>(path);
                if (job.Digest is not { Length: 64 } || !job.Digest.All(Uri.IsHexDigit) ||
                    job.Digest != Path.GetFileNameWithoutExtension(path) || !PrDeliveryQueue.SamePath(job.Config, config) ||
                    !Path.IsPathFullyQualified(job.File)) continue;
                await ProcessAsync(directory, job, false, true, stop, testRemote);
            } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException) {
                // A locked or corrupt enrollment cannot authorize work.
            }
        }
    }
}
