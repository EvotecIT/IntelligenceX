namespace IntelligenceX.Ledger.Contracts;

/// <summary>Aggregate only. Machine readers receive no request identifiers, projects or task text.</summary>
public sealed record QueueImpact(string Provider, int Count, DateTimeOffset OldestUtc, string Recovery);

/// <summary>Observed scheduling obstacle. A missing provider alone does not establish a sign-out.</summary>
public sealed record QueueDiagnostic(string Code, string? Machine, string? Provider, string[] AvailableProviders,
    string Recovery, bool NeedsAction) {
    /// <summary>First notice order for an uninterrupted actionable blocker.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long Episode { get; init; }
}

/// <summary>Optional alternate provider approved by the requester before any grant.</summary>
public sealed record ProviderFallback(string Provider, string Model, string Effort);

/// <summary>Explicit consent for one change to an untouched ask, conditional on its observed route.</summary>
public sealed record ProviderReroute(string SessionProvider, string SessionId, string ExpectedProvider,
    long ExpectedRevision, string Provider, string Model, string Effort);

/// <summary>Keep the original ask identity for replay and the latest approval for retry.</summary>
public sealed record ProviderChange(string OriginalProvider, string? OriginalModel, string? OriginalEffort,
    ProviderReroute Approval, DateTimeOffset AtUtc);
