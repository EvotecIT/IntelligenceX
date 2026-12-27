namespace IntelligenceX.Ledger.Contracts;

/// <summary>Operational evidence without task text, local paths, private prompts or native session IDs.</summary>
public sealed record FleetNode(string Id, string Agent, string Reporter, string[]? Providers, string? Hold,
    int Occupied, int Slots, int Builds, int BuildSlots, int? HeartbeatAgeSeconds, int? PeakGapSeconds,
    int? PendingCleanup, string? Version, bool Enabled) {
    public ComponentBuild? AgentBuild { get; init; }
    /// <summary>Populated only when a machine has one enrolled reporter.</summary>
    public ComponentBuild? ReporterBuild { get; init; }
    /// <summary>One entry per enrolled reporter. Null means its build has not been observed.</summary>
    public Dictionary<string, ComponentBuild?> ReporterBuilds { get; init; } = [];
    public Dictionary<string, string>? ProviderBlocks { get; init; }
    public ScratchSummary? Cleanup { get; init; }
}

/// <summary>Only the caller's retained requests in this project, plus aggregate host capacity.</summary>
public sealed record FleetDashboard(DateTimeOffset AsOfUtc, string Project, bool AdmissionEnabled, long PolicyRevision,
    FleetNode[] Machines, Dictionary<string, int> States, int Completed, int MeasuredCompletions, decimal? TokensPerCompletion,
    decimal UncachedInput, decimal Output, decimal WakeTokens, int Rerouted, int? P95QueueSeconds, int? OldestQueuedSeconds,
    int PendingResults, long AnswerHits, long AnswerMisses, long ConflictingAnswers, DateTimeOffset MonitoringSinceUtc) {
    public FleetDiagnosis? Diagnosis { get; init; }
}

public sealed partial class LedgerReadClient {
    public Task<FleetDashboard> DashboardAsync(string project, CancellationToken token = default) =>
        GetAsync("api/coordination/v1/updates/dashboard?project=" + Uri.EscapeDataString(project),
            LedgerReadJson.Default.FleetDashboard, token, readRejection: true);
}
