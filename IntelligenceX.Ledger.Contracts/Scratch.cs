namespace IntelligenceX.Ledger.Contracts;

/// <summary>Local session attribution. Never included in the coordination heartbeat.</summary>
public sealed record ScratchOwner(string Provider, Guid SessionId);

/// <summary>Local operations accept ticket identities only. OperationId makes allocation retries safe.</summary>
public sealed record ScratchCommand(string Action, ScratchOwner Owner, Guid? Id = null, Guid? OperationId = null, Guid? After = null);

public sealed record ScratchTicket(Guid Id, string Machine, string Path, string State, string Next, string? Reason,
    ScratchOwner? Owner, DateTimeOffset? CreatedUtc, DateTimeOffset? LastWriteUtc = null, long? Bytes = null, bool Review = false) {
    /// <summary>Advisory observation from inventory, independent of the current cleanup receipt.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MeasurementIssue { get; init; }
}

/// <summary>Only these aggregates leave the host. Review counts are advisory, never permission to delete.</summary>
public sealed record ScratchSummary(DateTimeOffset ObservedAtUtc, int Allocated, int Pending, int Held, int Retained,
    int Review, long ReviewBytes, int Incomplete, bool Unavailable = false);

public sealed record ScratchResult(ScratchTicket[] Items, ScratchSummary? Summary = null, Guid? Next = null);
