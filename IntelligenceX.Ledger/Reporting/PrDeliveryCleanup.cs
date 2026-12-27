using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal sealed partial class PrDeliveryHost {
    public async Task<PrProgress> CleanupAsync(PrProgress state, Action<PrProgress> save) {
        var scope = plan.Cleanup!;
        if (state.MergeCommit is null || state.Number is null ||
            await LookupAsync(state.Number) is not { State: "merged" } pr ||
            pr.Head != plan.Head || pr.Merged != state.MergeCommit) throw new PrHold("merge-evidence-unavailable");
        if (state.Pending == "lease-release") {
            var current = await ledger.WhoAsync(plan.LeaseKey);
            if (current.Total != current.Leases.Length) throw new PrHold("lease-observation-incomplete");
            if (!current.Leases.Any(lease => lease.LeaseId == plan.LeaseId))
                return state with { State = "complete", Pending = null, Lease = "no-longer-held" };
        }
        await VerifyLeaseAsync();
        await CheckRepositoryAsync();
        if (scope.ScratchTicket is { } ticket && state.Scratch != "deleted") {
            await VerifyLeaseAsync();
            active();
            var store = new ScratchCleanupStore(settings);
            var prior = store.Apply(ticket, "status");
            var result = prior.State == "allocated" ? store.Apply(ticket, "delete") : prior;
            save(state = state with { Scratch = result.State });
        }
        if (scope.Thread is { } thread && state.Worktree != "deleted") {
            active();
            var reporter = JsonSerializer.Deserialize<ReporterSettings>(File.ReadAllText(settings.ReporterConfig), LedgerJson.Options)
                ?? throw new PrHold("reporter-unavailable");
            var archives = new DeferredArchiveStore(reporter);
            var job = archives.Inspect(thread);
            var common = await Git("rev-parse", "--path-format=absolute", "--git-common-dir");
            if (job?.RequestId != scope.ArchiveRequest || job?.Checkout is not { Linked: true } checkout ||
                checkout.Head != plan.Head || !ArchiveCheckout.SamePath(Path.GetDirectoryName(checkout.GitDirectory),
                    Path.Combine(common, "worktrees"))) throw new PrHold("archive-identity-mismatch");
            await VerifyLeaseAsync();
            active();
            if (ArchiveCheckout.SamePath(plan.Root, checkout.Root) ||
                ArchiveCheckout.SamePath(await Git("rev-parse", "--absolute-git-dir"), checkout.GitDirectory))
                throw new PrHold("delivery-root-would-be-removed");
            if (job.State == "archived" && job.WorktreeCleanup is null)
                job = archives.RequestWorktreeDeletion(thread, job.RequestId);
            save(state = state with { Worktree = job.WorktreeCleanup ?? job.State });
        }

        if (scope.RemoteBranch && state.Remote != "absent" || scope.LocalBranch && state.Local != "absent") {
            if (state.Worktree is "queued" or "moving" or "waiting-native-worktree")
                return state with { State = "cleanup-pending" };
            if (state.Worktree is not (null or "recycled" or "deleted"))
                return state with { State = "cleanup-held" };
            var hold = await BranchHoldAsync();
            if (hold is not null) return state with { State = hold };
            if (scope.RemoteBranch && state.Remote != "absent") {
                var remote = await RemoteHeadAsync();
                if (remote is not null) {
                    if (remote != plan.Head) return state with { State = "remote-advanced" };
                    if (state.Pending == "remote-delete") return state with { State = "reconcile-remote-delete" };
                    await VerifyLeaseAsync();
                    active();
                    save(state = state with { Pending = "remote-delete" });
                    await Branch.DeleteRemoteAsync();
                    if (await RemoteHeadAsync() is not null) return state with { State = "reconcile-remote-delete" };
                }
                save(state = state with { Remote = "absent", Pending = null });
            }
            if (scope.LocalBranch && state.Local != "absent") {
                await VerifyLeaseAsync();
                active();
                var local = await Branch.RetireLocalAsync();
                save(state = state with { Local = local });
            }
        }

        if (state.Scratch is not (null or "deleted") || state.Worktree is not (null or "recycled" or "deleted") ||
            state.Local is not (null or "absent")) {
            var waiting = state.Scratch is "queued" or "claiming" or "deleting" or "finalizing" ||
                state.Worktree is "queued" or "moving" or "waiting-native-worktree";
            return state with { State = waiting ? "cleanup-pending" : "cleanup-held" };
        }
        if (scope.ReleaseLease) {
            await VerifyLeaseAsync();
            active();
            save(state = state with { Pending = "lease-release" });
            var released = await ledger.ReleaseLeaseAsync(new(plan.LeaseKey, plan.LeaseId));
            if (!released.Ok) return state with { State = "lease-release-unconfirmed" };
            state = state with { Lease = "released", Pending = null };
        }
        return state with { State = "complete" };
    }

    internal static bool HasOwnershipCoverage(RepositoryActivity activity, string owner, DateTimeOffset now) =>
        OwnershipHold(activity, owner, now) is null;

    internal static string? OwnershipHold(RepositoryActivity activity, string owner, DateTimeOffset now) {
        if (activity.ExpectedCheckoutMachines is not { Length: > 0 } expected ||
            activity.CheckoutScans is not { Length: > 0 } scans) return "checkout-scans-missing";
        if (activity.Checkouts is null || activity.CheckoutsOmitted > 0) return "checkout-inventory-incomplete";
        if (scans.Any(scan => scan.Truncated)) return "checkout-scan-truncated";
        if (scans.Any(scan => scan.ObservedAtUtc < now.AddMinutes(-20))) return "checkout-scan-stale";
        if (expected.Append(owner).Except(scans.Select(scan => scan.Machine), StringComparer.Ordinal).Any())
            return "checkout-machine-unobserved";
        return activity.Coverage.Select(gap => gap.Split(':', 2)[0]).FirstOrDefault(reason => reason is
            "repository-metadata-missing" or "repository-metadata-unobserved" or "reporter-not-enrolled" or "reporter-silent");
    }

    private async Task<string?> BranchHoldAsync() {
        var activity = await ledger.RepoActivityAsync(plan.Repo, details: true);
        if (OwnershipHold(activity, settings.MachineId, DateTimeOffset.UtcNow) is { } hold) return hold;
        if (activity.Checkouts!.Any(row => row.Checkout.State != "observed" ||
                row.Checkout.Branch == plan.Branch && (row.Machine != settings.MachineId ||
                    row.Checkout.Commit != plan.Head || row.Checkout.ChangedFiles > 0 || row.Checkout.UntrackedFiles > 0)) ||
            activity.Worktrees.Any(tree => tree.Branch == plan.Branch && tree.Sessions.Any(s => s.Live)))
            return "branch-in-use";
        if ((await Api("")).GetProperty("default_branch").GetString() == plan.Branch ||
            await LookupAsync(null) is not null ||
            (await Api("/pulls", "-X", "GET", "-f", "state=open", "-f", "base=" + plan.Branch)).GetArrayLength() > 0)
            return "branch-still-needed";
        return null;
    }

}
