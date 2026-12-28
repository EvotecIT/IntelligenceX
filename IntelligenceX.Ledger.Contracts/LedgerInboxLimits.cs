namespace IntelligenceX.Ledger.Contracts;

/// <summary>How long one inbox hook run may spend on each part. The hook always uses <see cref="Default"/>, which fits in
/// the time Claude gives it. Tests pass their own when what the hook does matters and the computer's speed does not.</summary>
internal sealed record LedgerInboxLimits {
    internal static LedgerInboxLimits Default { get; } = new();

    /// <summary>Everything up to the printed text.</summary>
    internal TimeSpan Collect { get; init; } = LedgerInbox.CollectBudget;

    /// <summary>Reading and claiming from the stores, which leaves time to print.</summary>
    internal TimeSpan Stores { get; init; } = LedgerInbox.CollectBudget - LedgerInbox.OutputReserve;

    /// <summary>Checking for and claiming wakes.</summary>
    internal TimeSpan Wakes { get; init; } = LedgerInbox.CollectBudget - LedgerInbox.WakeReserve;

    /// <summary>Recording what was printed, or releasing it.</summary>
    internal TimeSpan Record { get; init; } = LedgerInbox.RecordBudget;

    internal LedgerTransportLimits Transport { get; init; } = LedgerTransportLimits.Default;
}
