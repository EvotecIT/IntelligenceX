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

/// <summary>Limit resets an account has saved up. Using one stays with the provider's own app. <see cref="Key"/> is the key of
/// the account's limits; two accounts can share a name. A count of zero says the account has none, which is not the same as not knowing.</summary>
internal sealed record ResetItem(string Key, string Account, long Count) {
    /// <summary>When they expire, for those that say so.</summary>
    public IReadOnlyList<DateTimeOffset> Expires { get; init; } = [];
    /// <summary>When the first of them expires.</summary>
    public DateTimeOffset? ExpiresAtUtc => Expires.Count == 0 ? null : Expires.Min();
    public string? Note { get; init; }

    /// <summary>What is left of them: each one leaves at its own time.</summary>
    public ResetItem At(DateTimeOffset now) => this with { Count = Count - Expires.Count(at => at <= now), Expires = Expires.Where(at => at > now).ToArray() };
}
