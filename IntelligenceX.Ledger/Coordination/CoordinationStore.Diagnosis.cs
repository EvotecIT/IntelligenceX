using System.Collections.Concurrent;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Context;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    internal IReadOnlyDictionary<string, string[]> ExpectedReporters { get; init; } = new Dictionary<string, string[]>();
    private readonly ConcurrentDictionary<(string Machine, string Reporter), (DateTimeOffset Seen, ComponentBuild? Build)> _reporters = new();

    internal void RecordReporter(string machine, string reporter, DateTimeOffset seen, string? header) {
        var observation = (seen, ComponentBuild.Read(header, seen));
        _reporters.AddOrUpdate((machine, reporter), observation, (_, prior) => prior.Seen > seen ? prior : observation);
    }

    private Dictionary<string, ComponentBuild?> ReporterBuilds(string machine) =>
        (ExpectedReporters.GetValueOrDefault(machine) ?? []).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => _reporters.GetValueOrDefault((machine, id)).Build, StringComparer.Ordinal);

    private async Task<(string? Revision, string[]? Coverage)> CatalogEvidenceAsync(string project, CancellationToken token) {
        try {
            var entry = ProjectContext is null ? null : await ProjectContext.ProjectAsync(project, null, token);
            return (entry?.Revision, entry?.Coverage);
        } catch (AmbiguousProjectException) { return (null, ["ambiguous-project"]); }
        catch (ProjectDirectoryUnavailableException) { return (null, null); }
    }

    internal string? WriterId { get; init; }
    internal long? WriterEpoch { get; init; }

    private FleetDiagnosis Diagnose(CoordinationState state, CoordinationWork[] scoped, DateTimeOffset now,
        string? request, long after, (string? Revision, string[]? Coverage) catalog) {
        const int limit = 32;
        var page = scoped.Where(w => w.Order > after && (request is null || w.Request.Id == request))
            .OrderBy(w => w.Order).Take(limit + 1).ToArray();
        return new(ComponentBuild.Read(ComponentBuild.Describe(), now), 1, catalog.Revision, catalog.Coverage ?? ["catalog-unavailable"],
            page.Take(limit).Select(w => Classify(state, w, now)).ToArray(), page.Length > limit ? page[limit - 1].Order : null) {
                WriterId = WriterId, WriterEpoch = WriterEpoch, ProjectionVersion = Storage.LedgerStore.ProjectionVersion,
                Capabilities = ["inbox-pickups", "recover-ask", "provider-blocks", "close-unverified", "close-paused-unverified", "actions-history"]
            };
    }

    internal static RequestDiagnosis Classify(CoordinationState state, CoordinationWork work, DateTimeOffset now) {
        var id = work.Request.Id;
        var result = state.ResultOutbox.GetValueOrDefault(id);
        var retirement = state.Retirements.GetValueOrDefault(id);
        var cleanup = retirement is null ? null : retirement.CompletedAtUtc.HasValue ? "complete" : retirement.WaitingOn ?? "pending";
        var delivery = CoordinationEngine.ConflictingDisposition(work, result) ? "disposition-conflict" :
            result?.ConsumedAtUtc is not null ? "consumed" :
            work.Stages?.ContainsKey(CoordinationEngine.Unverified) == true ? CoordinationEngine.Unverified : result?.State;
        var evidence = result?.EvidenceRef switch {
            "codex-queued-not-resumed" => "queued-not-resumed",
            "claude-sendmessage-uncertain" => "send-uncertain",
            "claude-hook-prompt" => "hook-attached",
            string tag when tag.StartsWith("codex-queued-", StringComparison.Ordinal) => "queued",
            string tag when tag.StartsWith("codex-steer-", StringComparison.Ordinal) => "steered",
            string tag when tag.StartsWith("codex-turn-", StringComparison.Ordinal) => "turn-observed",
            null => null,
            _ => "recorded"
        };
        var next = delivery switch {
            "disposition-conflict" => "review-close-and-consumption-evidence",
            "sending" or "uncertain" => evidence is "queued-not-resumed" or "queued" or "steered" or "hook-attached"
                ? "verify-original-turn-before-consumption" : "reconcile-original-attempt-without-resend",
            "submitted" => "consume-in-original-requester",
            "held" => "inspect-destination-hold",
            "intent" => "await-destination-host",
            "consumed" or CoordinationEngine.Unverified => "retain-for-archive",
            _ when work.Blocker is { } blocker => blocker.Recovery,
            _ when work.State == "question" => "inspect-open-question",
            _ when work.Stages?.ContainsKey("accepted") == true => "retain-for-archive",
            _ when work.State is "succeeded" or "failed" or "cancelled" => "verify-result-before-acceptance",
            _ => "observe-work"
        };
        return new(id, work.Generation, work.State, work.Machine, work.Provider, Seconds(now - work.RequestedAtUtc),
            delivery, evidence, result?.SendingAtUtc is { } sent ? Seconds((result.ConsumedAtUtc ?? now) - sent) : null,
            cleanup, work.Blocker?.Code, next, cleanup switch {
                null or "complete" => null,
                "workspace-content-review" => "review-workspace-and-preserve-unpublished-content",
                "pending" => "await-retirement-host",
                _ => "resolve-retirement-hold-before-removal"
            });
    }
}
