namespace IntelligenceX.Desktop.Model;

/// <summary>What one model used on one day. <see cref="Estimated"/> is the part of the cost worked out from list prices, and
/// <see cref="Unpriced"/> the tokens without a known price.</summary>
internal sealed record UsageSlice(DateOnly Day, string Provider, string Model, long Tokens, decimal Cost, decimal Estimated, long Unpriced);

/// <summary>Usage over days, read from the logs on this PC.</summary>
internal sealed record UsageHistory(IReadOnlyList<UsageSlice> Slices) {
    /// <summary>When the logs were last read to the end; null before the first time.</summary>
    public DateTimeOffset? ReadAtUtc { get; init; }
    /// <summary>What is being read right now.</summary>
    public string? Reading { get; init; }
    public string? Problem { get; init; }
}

/// <summary>Limit resets an account has saved up. Using one stays with the provider's own app.</summary>
internal sealed record ResetItem(string Account, long Count) {
    /// <summary>When the first of them expires.</summary>
    public DateTimeOffset? ExpiresAtUtc { get; init; }
    public string? Note { get; init; }
}
