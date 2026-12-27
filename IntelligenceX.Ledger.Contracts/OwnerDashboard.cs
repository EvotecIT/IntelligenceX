namespace IntelligenceX.Ledger.Contracts;

/// <summary>A submitted checkpoint. Evidence records are assertions by the topic operator, never authority to run an action.</summary>
public sealed record TopicUpdate(string Id, string? ExpectedRevision, string Repo, string Title, string Kind,
    string Status, string Reason, string? NextAction = null, string? ParentId = null, string? Url = null,
    string? SessionId = null, string[]? PullRequests = null, string[]? Steps = null, string[]? Evidence = null,
    string[]? Answers = null, string? GoalId = null, string? RequestId = null, string? ConsumedAnswer = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TopicAutoClose? AutoClose = null);

/// <summary>Opt in to verifying the final deployment step of a single-PR internal work topic.</summary>
public sealed record TopicAutoClose(string HeadSha, string Environment);

/// <summary>One revision of a shared topic. A response never grants execution permission.</summary>
public sealed record OwnerCard(string Id, string Revision, string Title, string Repo, string Kind, string Status,
    string Reason, string? Url, DateTimeOffset? UpdatedAtUtc, string? ParentId, string? NextAction,
    int CompletedSteps, int TotalSteps) {
    public string? Receipt { get; init; }
    public DateTimeOffset? SnoozeUntilUtc { get; init; }
    public DateTimeOffset? ReceivedAtUtc { get; init; }
    public string? Answer { get; init; }
    public string[] Answers { get; init; } = [];
    public string? SessionId { get; init; }
    public string? GoalId { get; init; }
    public string? RequestId { get; init; }
    public string[] PullRequests { get; init; } = [];
    /// <summary>Every linked pull request is finished and at least one merged, yet the board still names a person.
    /// The card stays listed after open requests and is not counted as waiting. Worked out for each read, never stored.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Merged { get; init; }
    /// <summary>Whether this attention row contributes to the owner's waiting count.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WaitingOnOwner => Status == "waiting" && Kind is "decision" or "question" or "acceptance" &&
        !Merged && Receipt is null or "displayed";
    public string[] Steps { get; init; } = [];
    public string[] Evidence { get; init; } = [];
}

/// <summary>One immutable attention response on a named device.</summary>
public sealed record OwnerReceipt(string Id, string Revision, string Action, string Device,
    DateTimeOffset? SnoozeUntilUtc = null, string? Answer = null);

/// <summary>Separate human requests, work tracking and results. Empty sections are conclusive only with fresh coverage.</summary>
public sealed record OwnerDashboard(DateTimeOffset AsOfUtc, DateTimeOffset? CatalogAtUtc, string[] Coverage,
    bool Truncated, OwnerCard[] Attention, OwnerCard[] Roadmap, OwnerCard[] Outcomes, Dictionary<string, int> Metrics);

public sealed partial class LedgerReadClient {
    /// <summary>Gets the human-facing task view, optionally scoped to one repository.</summary>
    public Task<OwnerDashboard> OwnerDashboardAsync(string? repo = null, CancellationToken token = default, string? id = null) =>
        GetAsync("api/ledger/v1/owner-dashboard?" + (repo is null ? "" : "repo=" + Uri.EscapeDataString(repo)) +
            (id is null ? "" : "&id=" + Uri.EscapeDataString(id)),
            LedgerReadJson.Default.OwnerDashboard, token);
}
