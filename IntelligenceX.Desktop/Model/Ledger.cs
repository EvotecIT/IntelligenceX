namespace IntelligenceX.Desktop.Model;

/// <summary>How one provider is signed in on one machine.</summary>
internal sealed record SignInItem(string Machine, string Provider, string State, MachineHealth Health) {
    public string? Detail { get; init; }
}

/// <summary>A change to a sign-in or a tool the Ledger noticed.</summary>
internal sealed record LedgerChange(DateTimeOffset AtUtc, string Machine, string Text, MachineHealth Health);

/// <summary>The Ledger itself and what it knows about sign-ins.</summary>
internal sealed record LedgerDesk(MachineHealth Health, string State) {
    public string? Detail { get; init; }
    public IReadOnlyList<SignInItem> SignIns { get; init; } = [];
    public IReadOnlyList<LedgerChange> Changes { get; init; } = [];
    /// <summary>Set when sign-ins and changes couldn't be read; the last known ones stay.</summary>
    public string? Problem { get; init; }
}
