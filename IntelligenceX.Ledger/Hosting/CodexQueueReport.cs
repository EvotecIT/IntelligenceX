using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Ephemeral operator metadata. Deliberately separate from the durable v1 event journal.</summary>
internal sealed record CodexQueueReport(string MachineId, string ReporterId, Dictionary<Guid, CodexQueueStatus> Queues) {
    internal const int MaximumSessions = 12;

    internal bool Valid(LedgerSettings settings, DateTimeOffset now) =>
        MachineId is not null && ReporterId is not null && settings.ExpectedReporters.TryGetValue(MachineId, out var reporters) &&
        reporters.Contains(ReporterId) && Queues is { Count: > 0 and <= MaximumSessions } &&
        Queues.All(row => row.Key != Guid.Empty && row.Value is { } queue && queue.ObservedAtUtc.Offset == TimeSpan.Zero &&
            queue.ObservedAtUtc >= now.AddDays(-1) && queue.ObservedAtUtc <= now.AddMinutes(2) &&
            (queue.State == "known" && queue.Pending is >= 0 and <= CodexQueueStatus.MaximumPending && (queue.Complete || queue.Pending > 0) ||
             queue.State is "unsupported" or "unavailable" && queue.Pending is null && !queue.Complete));
}
