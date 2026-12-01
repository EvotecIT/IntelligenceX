namespace IntelligenceX.Ledger.Contracts;

/// <summary>Count-only observation of the exact Codex chat's native input queue.</summary>
public sealed record CodexQueueStatus(string State, int? Pending, bool Complete, DateTimeOffset ObservedAtUtc) {
    public const int MaximumPending = 100;
}
