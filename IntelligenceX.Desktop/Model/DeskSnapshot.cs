namespace IntelligenceX.Desktop.Model;

/// <summary>What a request for attention is about. It picks the badge, never the wording.</summary>
internal enum NeedKind { Question, Problem, Decision, Ready }

internal enum MachineHealth { Good, Warn, Bad }

/// <summary>One thing waiting on the person. A source fills only what it knows; <see cref="Url"/> is where the action
/// button leads and <see cref="Answers"/> are offered only when the source can deliver one. An action without a link is
/// the source's own: it is sent there like an answer.</summary>
internal sealed record NeedItem(string Key, NeedKind Kind, string Title, string Meta) {
    public string? Why { get; init; }
    public DateTimeOffset? SinceUtc { get; init; }
    public string? Url { get; init; }
    public string? Action { get; init; }
    public IReadOnlyList<string> Answers { get; init; } = [];
    /// <summary>Which version of the request this is, so an answer never lands on one that changed since.</summary>
    public string? Version { get; init; }
}

/// <summary>One agent session. <see cref="Key"/> is the provider and its native session id, so two sources that see the
/// same session describe one row.</summary>
internal sealed record WorkItem(string Key, string Agent, bool Working) {
    public string? Title { get; init; }
    public string? Project { get; init; }
    public string? Machine { get; init; }
    public DateTimeOffset? SinceUtc { get; init; }
    /// <summary>Shows the session, or its folder, on this PC. Null when the source has no way to. False when nothing opened.</summary>
    public Func<Task<bool>>? Open { get; init; }
    /// <summary>What <see cref="Open"/> leads to.</summary>
    public string? OpenHint { get; init; }
}

/// <summary>One provider window. A null <see cref="UsedPercent"/> means no reading, which is not zero.</summary>
internal sealed record LimitItem(string Key, string Name, double? UsedPercent) {
    public TimeSpan? Window { get; init; }
    /// <summary>What the provider calls this window, where its length alone doesn't tell it from the account's others.</summary>
    public string? WindowName { get; init; }
    /// <summary>Set to the provider when this is what a Ledger remembers. It doesn't say which account it means.</summary>
    public string? Remembered { get; init; }
    public DateTimeOffset? ResetsAtUtc { get; init; }
    /// <summary>When the provider said so, if that isn't now.</summary>
    public DateTimeOffset? ObservedAtUtc { get; init; }
    /// <summary>The account's other windows. One of them takes over when this one starts again.</summary>
    public IReadOnlyList<LimitItem> Others { get; init; } = [];
}

internal sealed record MachineItem(string Id, MachineHealth Health) {
    public bool IsThisPc { get; init; }
    public string? Problem { get; init; }
}

/// <summary>What one source knows right now. Sources never see each other; <see cref="DeskMerge"/> combines them.</summary>
internal sealed record DeskPart {
    public static readonly DeskPart Empty = new();
    public IReadOnlyList<NeedItem> Needs { get; init; } = [];
    /// <summary>Requests the source knows about but did not send.</summary>
    public int NeedsNotListed { get; init; }
    public IReadOnlyList<WorkItem> Work { get; init; } = [];
    /// <summary>Open sessions beyond the ones in <see cref="Work"/>.</summary>
    public int IdleNotListed { get; init; }
    public IReadOnlyList<LimitItem> Limits { get; init; } = [];
    public IReadOnlyList<MachineItem> Machines { get; init; } = [];
    public UsageHistory? Usage { get; init; }
    public IReadOnlyList<ResetItem> Resets { get; init; } = [];
    public GitHubDesk? GitHub { get; init; }
    public LedgerDesk? Ledger { get; init; }
    /// <summary>Set when the source can't be read; its last good data stays on screen.</summary>
    public string? Problem { get; init; }
}

/// <summary>Everything the notch, the glance panel and the pages draw. The three show the same snapshot.</summary>
internal sealed record DeskSnapshot(DateTimeOffset AtUtc, bool Ready, IReadOnlyList<NeedItem> Fresh, IReadOnlyList<NeedItem> Older,
    int NeedsNotListed, IReadOnlyList<WorkItem> Working, int Idle, IReadOnlyList<LimitItem> Limits,
    IReadOnlyList<MachineItem> Machines, IReadOnlyList<string> Problems) {
    public static readonly DeskSnapshot Starting = new(DateTimeOffset.MinValue, false, [], [], 0, [], 0, [], [], []);
    public UsageHistory? Usage { get; init; }
    public IReadOnlyList<ResetItem> Resets { get; init; } = [];
    public GitHubDesk? GitHub { get; init; }
    public LedgerDesk? Ledger { get; init; }
}
