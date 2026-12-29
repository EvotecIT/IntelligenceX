using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    private const string OwnershipHold = "workspace-ownership-unconfirmed";
    private const string ChangedHold = "workspace-changed-after-approval";
    private const string ArchiveHold = "archive-checkpoint-changed";
    private const string InputEvidence = "input-including-notices-";

    // Revisit old input holds once when the host learns to distinguish historical notices.
    // Once checked, use the normal persisted deadline even across restarts.
    internal static bool RetirementDeferred(CoordinationRetirement job, DateTimeOffset now) =>
        job.WaitingOn is "workspace-changed-after-approval" or "workspace-approval-unconfirmed" ||
        job.NextRetryUtc > now && !(job.WaitingOn == HelperInputPending && job.ApprovedAtUtc.HasValue &&
            job.Evidence.ContainsKey("archived") && job.Evidence.GetValueOrDefault("waiting")?.StartsWith(
                HelperInputPending + "-", StringComparison.Ordinal) == true);

    private async Task RetireApprovedAsync(CoordinationRetirement job, RunRecord run, string? checkpoint, CancellationToken stop) {
        var b = job.Binding;
        var key = LocalFiles.Hash(b.RequestId, b.Generation, b.GrantId)[..24];
        var workspace = run.Workspace;
        var codex = b.Provider == "codex";
        async Task Record(string stage, string evidence, string? reason = null) =>
            job = await _ledger.RetireAsync(new(b, stage, evidence, false, false, reason, job.Revision), stop).ConfigureAwait(false);
        async Task Hold(string reason) {
            var changed = job.WaitingOn != reason;
            await Record("waiting", (reason == HelperInputPending ? InputEvidence : reason + "-") + key, reason).ConfigureAwait(false);
            if (changed) Log("retirement-held", b.RequestId + " " + reason);
        }

        if (job.WaitingOn is not (null or OwnershipHold or ArchiveHold or HelperInputPending or
            "workspace-content-review" or "retirement-descendants-unresolved" or "workspace-observation-unavailable" or "workspace-removal-blocked" or
            "archive-unconfirmed" or "archive-waiting-queue" or "archive-waiting-connection" or "archive-waiting-writer")) return;
        if (job.ApprovedAtUtc is not { } approval || approval == default || approval > DateTimeOffset.UtcNow) {
            await Hold("workspace-approval-unconfirmed").ConfigureAwait(false);
            return;
        }
        var thread = Guid.Empty;
        if (!ArchiveCheckout.SamePath(workspace, Path.Combine(_settings.WorkspaceRoot, WorkspaceName(b.RequestId, b.Generation))) ||
            !run.Bound || run.Phase != "done" || run.ResultRef != job.ResultRef ||
            codex && (!Guid.TryParseExact(b.SessionId, "D", out thread) || checkpoint is null)) {
            await Hold(OwnershipHold).ConfigureAwait(false);
            return;
        }

        async Task<bool> SafeAsync() {
            if (_active.ContainsKey(RunKey(b.RequestId, b.Generation)) ||
                DeferredCodexArchive.ClaudeUsesCheckout(workspace, stop, codex ? null : run, approval) ||
                RunRecord.Load(_settings.StateDirectory, b.RequestId, b.Generation) != run ||
                WorkspaceHeld(_settings.HookState, workspace, stop, run) ||
                WorkspaceHeld(Path.Combine(LocalCoordination.Folder(_settings with { StateDirectory = _settings.HookState }), "agent"),
                    workspace, stop, run)) {
                await Hold(OwnershipHold).ConfigureAwait(false);
                return false;
            }
            if (!codex) return true;
            if ((await CodexThreadInputAsync(thread, stop).ConfigureAwait(false)).BlocksApprovedRemoval(approval)) {
                await Hold(HelperInputPending).ConfigureAwait(false);
                return false;
            }
            return true;
        }

        try {
            if (!MacVolumeScan.Allowed(workspace)) {
                await Hold("workspace-observation-unavailable").ConfigureAwait(false);
                return;
            }
            if (!await SafeAsync().ConfigureAwait(false)) return;
            var pin = await _codex.ApprovedArchiveAsync(thread, workspace, checkpoint ?? "", approval, stop).ConfigureAwait(false);
            if (pin is null) {
                await Hold(ArchiveHold).ConfigureAwait(false);
                return;
            }
            var manifestFile = RunRecord.FileFor(_settings.StateDirectory, b.RequestId, b.Generation) + ".disposal";
            var claim = workspace + OwnedDirectoryRemoval.WorkspaceClaim;
            var claimed = !OperatingSystem.IsWindows() && WorkspacePresent(claim);
            var exists = WorkspacePresent(workspace);
            if (claimed && exists) throw new InvalidDataException("workspace-not-owned");
            var target = claimed ? claim : workspace;
            var proof = job.Evidence.GetValueOrDefault("deleting");
            string Proof(string rootId, string manifest) => "disposal-" + rootId + "-" + LocalFiles.Hash(key, approval.UtcTicks, pin, manifest);
            HashSet<string>? remaining = null;
            if (proof != null) {
                if (proof.Split('-') is not ["disposal", { Length: 32 } originalRoot, _] ||
                    LocalFiles.ReadShared(manifestFile) is not { } previous || Proof(originalRoot, previous) != proof)
                    throw new InvalidDataException(ChangedHold);
                remaining = new(previous.Split('\n'), StringComparer.Ordinal);
            }
            var reviewedRoot = claimed && proof == null &&
                job.Evidence.GetValueOrDefault("previous-disposal")?.Split('-') is ["disposal", { Length: 32 } priorRoot, _]
                ? priorRoot : null;
            var tree = exists || claimed ? InspectApprovedWorkspace(target, b, approval, stop, remaining, reviewedRoot) : null;
            if (proof == null) {
                var rootId = tree?.RootFingerprint ?? new string('0', 32);
                if (claimed && reviewedRoot != rootId) throw new InvalidDataException("workspace-not-owned");
                var manifest = tree?.Manifest() ?? "";
                LocalFiles.WriteAtomic(manifestFile, manifest);
                proof = Proof(rootId, manifest);
            }
            // Revalidate descendants and the exact revision with the writer before changing the filesystem.
            await Record("deleting", proof).ConfigureAwait(false);
            if (!await SafeAsync().ConfigureAwait(false)) return;
            if (await _codex.ApprovedArchiveAsync(thread, workspace, checkpoint ?? "", approval, stop).ConfigureAwait(false) != pin) {
                await Hold(ArchiveHold).ConfigureAwait(false);
                return;
            }
            if (tree != null) RemoveApprovedWorkspace(target, b, tree, stop);
            if (WorkspacePresent(workspace) || !OperatingSystem.IsWindows() && WorkspacePresent(claim)) {
                await Hold("workspace-removal-blocked").ConfigureAwait(false);
                return;
            }
            if (job.WaitingOn is { } reason)
                await Record("resume", "workspace-reviewed-" + key, reason).ConfigureAwait(false);
            if (!job.Evidence.ContainsKey("source-preserved"))
                await Record("source-preserved", "workspace-discarded-" + key).ConfigureAwait(false);
            if (!job.Evidence.ContainsKey("workspace-released"))
                await Record("workspace-released", "workspace-removed-" + key).ConfigureAwait(false);
            if (WorkspacePresent(workspace) || !OperatingSystem.IsWindows() && WorkspacePresent(claim)) {
                await Hold(ChangedHold).ConfigureAwait(false);
                return;
            }
            await Record("verified", "retired-" + key).ConfigureAwait(false);
            run.With(r => r with { Retired = true, LedgerTurnId = codex ? pin : r.LedgerTurnId }).Save(_settings.StateDirectory);
            File.Delete(manifestFile);
            Log("helper-retired", b.RequestId);
        } catch (CoordinationCommandRejectedException error) when (error.ErrorCode == "retirement-descendants-unresolved") {
            await Hold("retirement-descendants-unresolved").ConfigureAwait(false);
        } catch (InvalidDataException error) {
            await Hold(error.Message switch {
                "workspace-not-owned" => OwnershipHold,
                HelperInputPending => HelperInputPending,
                ChangedHold or "temporary-content-changed" => ChangedHold,
                _ => "workspace-observation-unavailable"
            }).ConfigureAwait(false);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException) {
            await Hold("workspace-removal-blocked").ConfigureAwait(false);
        }
    }

    // Directory.Exists also returns false on I/O errors. Require a readable parent and an actual missing entry.
    internal static bool WorkspacePresent(string workspace) {
        try {
            var attributes = File.GetAttributes(workspace);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("workspace-not-owned");
            return true;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            var parent = Path.GetDirectoryName(workspace)!;
            if (ArchiveCleanupStore.PathState(parent) != "directory-present")
                throw new InvalidDataException("workspace-not-owned");
            return false;
        }
    }

    internal static OwnedDirectoryRemoval.TemporaryTree InspectApprovedWorkspace(string workspace, CoordinationSessionBinding binding,
        DateTimeOffset approval, CancellationToken stop, HashSet<string>? remaining = null, string? reviewedRoot = null) {
        var tree = new OwnedDirectoryRemoval.TemporaryTree(1_000_000, approval, remaining, reviewedRoot);
        ApplyWorkspace(workspace, binding, tree, false, stop);
        tree.Seal();
        return tree;
    }

    internal static void RemoveApprovedWorkspace(string workspace, CoordinationSessionBinding binding,
        OwnedDirectoryRemoval.TemporaryTree tree, CancellationToken stop) => ApplyWorkspace(workspace, binding, tree, true, stop);

    private static void ApplyWorkspace(string workspace, CoordinationSessionBinding binding,
        OwnedDirectoryRemoval.TemporaryTree tree, bool remove, CancellationToken stop) {
        var name = WorkspaceName(binding.RequestId, binding.Generation);
        if (Path.GetFileName(workspace) != name && Path.GetFileName(workspace) != name + OwnedDirectoryRemoval.WorkspaceClaim)
            throw new InvalidDataException("workspace-not-owned");
        OwnedDirectoryRemoval.Apply(Path.GetFullPath(workspace), null, WorkspaceMarker, remove, stop, stream => {
            try {
                using var marker = JsonDocument.Parse(stream);
                if (marker.RootElement.GetProperty("requestId").GetString() == binding.RequestId &&
                    marker.RootElement.GetProperty("generation").GetInt64() == binding.Generation &&
                    marker.RootElement.GetProperty("grantId").GetString() == binding.GrantId) return;
            } catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
            throw new InvalidDataException("workspace-not-owned");
        }, tree);
    }
}
