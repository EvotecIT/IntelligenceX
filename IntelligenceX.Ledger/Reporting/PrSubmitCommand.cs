using System.Text.Json;
using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record PrDeliveryPlan(string Repo, string Root, string Branch, string Base, string Head, string BaseCommit,
    string Title, string Body, string Holder, string LeaseId, string Authority, string Validation, DateTimeOffset Expires,
    string? PreviousHead = null, int? ExistingPr = null, PrMergePolicy? Merge = null, PrResources? Cleanup = null, PrSubscription? Subscription = null, string? CleanupFrom = null) {
    internal string LeaseKey => $"branch:{Repo.ToLowerInvariant()}:{Branch}";
    internal string ResourceKey => LedgerScope.Id(Repo, Path.GetFullPath(Root), Branch, Base, Head, Holder,
        JsonSerializer.Serialize(Cleanup, LedgerJson.Options));
    internal string Reference => "refs/heads/" + Branch;
    internal void Validate() {
        static bool Sha(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);
        static bool Name(string? value) => value is { Length: > 0 and <= 200 } &&
            Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_./-]*\z") && !value.Contains("..");
        if (string.IsNullOrWhiteSpace(Root) || !Name(Repo) || Repo.Split('/') is not [var owner, var name] || !Name(owner) || !Name(name) ||
            !Name(Branch) || !Name(Base) || Branch.Equals(Base, StringComparison.OrdinalIgnoreCase) ||
            !Sha(Head) || !Sha(BaseCommit) || PreviousHead is not null && !Sha(PreviousHead) ||
            !Path.IsPathFullyQualified(Root) || ExistingPr is <= 0 ||
            new[] { Title, Body, Holder, LeaseId, Authority, Validation }.Any(string.IsNullOrWhiteSpace) ||
            Title.Length > 256 || Body.Length > 16000 || Title.Any(char.IsControl) || Body.Contains('\0') ||
            Merge is { } m && (string.IsNullOrWhiteSpace(m.Authorization) || string.IsNullOrWhiteSpace(m.ReviewEvidence) ||
                string.IsNullOrWhiteSpace(m.DependencyDecision) || string.IsNullOrWhiteSpace(m.FindingsDecision) ||
                !m.ReviewSatisfied || !m.DependenciesApproved || !m.NoOutstandingFindings || !m.AllowNonAtomicBase ||
                m.SettlementSeconds is < 60 or > 86400 || m.Method is not ("merge" or "squash" or "rebase")) ||
            Subscription is { } s && (s.Provider is not ("claude" or "codex") || !Guid.TryParseExact(s.Session, "D", out _) ||
                string.IsNullOrWhiteSpace(s.Project) || string.IsNullOrEmpty(s.ClientConfig) || !Path.IsPathFullyQualified(s.ClientConfig)) ||
            CleanupFrom is not null && (Cleanup is null || ExistingPr is null || CleanupFrom.Length != 64 || !CleanupFrom.All(Uri.IsHexDigit)) ||
            Cleanup is { } c && (Merge is null || string.IsNullOrWhiteSpace(c.Authorization) ||
                c.ArchiveRequest.HasValue != c.Thread.HasValue))
            throw new PrHold("invalid-delivery-plan");
    }
}

internal sealed record PrMergePolicy(string Authorization, string ReviewEvidence, string DependencyDecision,
    string FindingsDecision, int SettlementSeconds, string Method, bool ReviewSatisfied, bool DependenciesApproved,
    bool NoOutstandingFindings, bool AllowNonAtomicBase, string? Discussion = null);
internal sealed record PrSubscription(string Project, string Provider, string Session, string ClientConfig, string? Address = null);
internal sealed record PrResources(string Authorization, bool RemoteBranch = false, bool LocalBranch = false,
    Guid? ScratchTicket = null, Guid? Thread = null, Guid? ArchiveRequest = null, bool ReleaseLease = false);

internal sealed record PrProgress(string Digest, string State = "new", int? Number = null, string? Pending = null,
    string? Snapshot = null, DateTimeOffset? GreenSince = null, string? MergeCommit = null,
    string? Remote = null, string? Local = null, string? Scratch = null, string? Worktree = null, string? Lease = null, string? Watch = null, string? Discussion = null, string? ResourceKey = null, bool QueueStopped = false) {
    internal bool CanWait => State is "waiting" or "settling" or "cleanup-pending";
    internal PrProgress StoppedResult() => CanWait ? this with { State = "explicit-enqueue-required" } : this;

    internal static PrProgress? ReadReceipt(string path, string digest) {
        if (LocalFiles.ReadShared(path) is not { } json) return null;
        var receipt = JsonSerializer.Deserialize<PrProgress>(json, LedgerJson.Options);
        if (receipt is null || receipt.Digest != digest) throw new PrHold("receipt-mismatch");
        return receipt;
    }
}

internal static class PrSubmitCommand {
    internal const string Usage = "pr-submit <plan.json> [--apply <digest> --leases <lease.json> [--config <agent.json>] [--watch|--enqueue]]";

    private static FileStream? OpenBranchLock(string path, bool background) {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when (background && IsLockContention(error)) { return null; }
    }

    // FileShare.None maps to a sharing violation on Windows and flock EWOULDBLOCK on Unix.
    private static bool IsLockContention(IOException error) => OperatingSystem.IsWindows()
        ? (error.HResult & 0xffff) is 32 or 33
        : error.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);

    internal static async Task<int> RunAsync(string[] args, Action<PrProgress, TimeSpan>? observed = null, CancellationToken stop = default, string? queueDirectory = null) {
        if (args.Length < 2) { Console.Error.WriteLine(Usage); return 2; }
        try {
            var file = Path.GetFullPath(args[1]);
            if (new FileInfo(file).Length > 131072) throw new InvalidDataException("plan-too-large");
            var source = File.ReadAllText(file);
            var plan = JsonSerializer.Deserialize<PrDeliveryPlan>(source, LedgerJson.Options) ?? throw new InvalidDataException();
            plan.Validate();
            var digest = LedgerScope.Id(source);
            if (args.Length == 2) {
                Console.WriteLine(JsonSerializer.Serialize(new { digest, plan }, LedgerJson.Options));
                return 0;
            }
            var watch = args[^1] == "--watch";
            var enqueue = args[^1] == "--enqueue";
            var count = args.Length - (watch || enqueue ? 1 : 0);
            if (count is not (6 or 8) || args[2] != "--apply" || args[3] != digest || args[4] != "--leases" ||
                count == 8 && args[6] != "--config") {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            var config = Path.GetFullPath(count == 8 ? args[7] : AgentHost.DefaultConfigPath());
            var settings = AgentHost.Load(config);
            var directory = Path.Combine(settings.StateDirectory, "pr-delivery");
            if (queueDirectory is not null && !PrDeliveryQueue.SamePath(Path.GetFullPath(directory), Path.GetFullPath(queueDirectory)))
                throw new PrHold("queue-directory-changed");
            using var ledger = LedgerReadClient.ForLeases(LeaseClientSettings.Load(args[5]));
            Directory.CreateDirectory(directory);
            var key = LedgerScope.Id(plan.Repo.ToLowerInvariant(), plan.Branch);
            var path = Path.Combine(directory, digest + ".json");
            using var locked = OpenBranchLock(Path.Combine(directory, key + ".lock"), observed is not null);
            if (locked is null) {
                // A foreground inspection may own the branch. Observe its atomic receipt
                // without changing it or making a stopped job eligible for another retry.
                if (PrProgress.ReadReceipt(path, digest) is { QueueStopped: true } stopped) {
                    observed!(stopped.StoppedResult(), TimeSpan.Zero);
                    return 1;
                }
                if (DateTimeOffset.UtcNow >= plan.Expires || File.Exists(file + ".pause"))
                    throw new PrHold("plan-expired-paused-or-changed");
                observed!(new(digest, "branch-busy"), TimeSpan.FromSeconds(15));
                return 1;
            }
            if (enqueue) {
                if (DateTimeOffset.UtcNow >= plan.Expires || File.Exists(file + ".pause"))
                    throw new PrHold("plan-expired-paused-or-changed");
                var jobFile = PrDeliveryQueue.Enqueue(directory, file, digest, Path.GetFullPath(args[5]), config);
                Console.WriteLine(JsonSerializer.Serialize(new { state = "queued", digest, jobFile }));
                return 0;
            }
            var prior = PrProgress.ReadReceipt(path, digest);
            var state = prior ?? new PrProgress(digest);
            if (prior is null && plan.CleanupFrom is { } old) {
                var receipt = JsonSerializer.Deserialize<PrProgress>(File.ReadAllText(Path.Combine(directory, old + ".json")), LedgerJson.Options);
                if (receipt?.Digest != old || receipt.ResourceKey != plan.ResourceKey || receipt.MergeCommit is null ||
                    receipt.Number != plan.ExistingPr || receipt.Pending is not (null or "remote-delete") || receipt.State == "complete")
                    throw new PrHold("cleanup-receipt-mismatch");
                state = receipt with { Digest = digest, State = "resume-cleanup", QueueStopped = false };
            }
            void Save(PrProgress value) => LocalFiles.WriteAtomic(path, JsonSerializer.Serialize(value, LedgerJson.Options));
            void Active() {
                stop.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow >= plan.Expires || File.ReadAllText(file) != source || File.Exists(file + ".pause"))
                    throw new PrHold("plan-expired-paused-or-changed");
            }
            var host = new PrDeliveryHost(plan, ledger, settings, Active);
            var job = new PrDelivery(plan, state, host, Save);
            do {
                state = await job.StepAsync(background: observed is not null, active: Active);
                if (observed is null) Console.WriteLine(JsonSerializer.Serialize(state, LedgerJson.Options));
                else observed(state, host.NextDelay(DateTimeOffset.UtcNow));
                if (!watch || !state.CanWait) break;
                await Task.Delay(host.NextDelay(DateTimeOffset.UtcNow));
            } while (true);
            return state.State is "published" or "ready" or "merged" or "complete" ? 0 : 1;
        } catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException
            or ArgumentException or JsonException or InvalidOperationException or OperationCanceledException) {
            if (observed is null)
                Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "held", reason = ex is PrHold ? ex.Message : ex.GetType().Name }));
            else observed(new(args[3], ex is PrHold ? ex.Message : "held-" + ex.GetType().Name), TimeSpan.Zero);
            return 1;
        }
    }
}

internal sealed class PrHold(string reason) : IOException(reason);
