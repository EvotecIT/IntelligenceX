namespace IntelligenceX.Ledger.Contracts;

/// <summary>A GitHub job and optional label-match inventory. Job and inventory observations have separate timestamps.</summary>
public sealed record ActionsJobStatus(string Repository, long JobId, string State, DateTimeOffset ObservedAtUtc) {
    public JobTiming? Timing { get; init; }
    public long? RunId { get; init; }
    public string? Name { get; init; }
    public string? JobStatus { get; init; }
    public string? AssignedRunner { get; init; }
    public string[]? Labels { get; init; }
    public ActionsRunnerMatches[]? RunnerLabelMatches { get; init; }
    public string? Coverage { get; init; }
}

/// <summary>Counts label matches only. Null counts indicate unavailable or incomplete inventory evidence.</summary>
public sealed record ActionsRunnerMatches(string Scope, string State, DateTimeOffset ObservedAtUtc,
    int? OnlineBusy, int? OnlineIdle, int? Offline, int? Unknown);
