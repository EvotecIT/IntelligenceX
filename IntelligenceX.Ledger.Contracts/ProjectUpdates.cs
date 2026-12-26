namespace IntelligenceX.Ledger.Contracts;

/// <summary>One advisory observation. Neither a decision record nor a result confers authority.</summary>
public sealed record ProjectUpdate(string Project, string Key, string Kind, string Text, string Evidence,
    long ExpectedRevision, DateTimeOffset ExpiresAtUtc, string? Commit = null, string? NextAction = null,
    string? BlockedBy = null, string? Question = null, bool Withdraw = false);

public sealed record ProjectEntry(long Revision, string Author, DateTimeOffset AtUtc, ProjectUpdate Update);
public sealed record ProjectFeed(long After, long Next, bool More, ProjectEntry[] Items, long Latest, int Total);
public sealed record ProjectReceipt(string Project, string Consumer, long Revision);

/// <summary>One wake on an update or a requested timeout, whichever comes first.</summary>
public sealed record ProjectWatch(string Project, long After, double TimeoutMinutes, string Provider, string Session,
    string? Key = null, string? Address = null, int Cycle = 0);

public sealed partial class LedgerReadClient {
    public Task<CoordinationWake> WatchProjectAsync(ProjectWatch watch, CancellationToken token = default) =>
        PostAsync("updates/watch", watch, LedgerReadJson.Default.ProjectWatch, LedgerReadJson.Default.CoordinationWake, token);

    public Task<ProjectEntry> UpdateProjectAsync(ProjectUpdate update, CancellationToken token = default) =>
        PostAsync("updates", update, LedgerReadJson.Default.ProjectUpdate, LedgerReadJson.Default.ProjectEntry, token);

    public Task<ProjectReceipt> AcknowledgeProjectAsync(ProjectReceipt receipt, CancellationToken token = default) =>
        PostAsync("updates/ack", receipt, LedgerReadJson.Default.ProjectReceipt, LedgerReadJson.Default.ProjectReceipt, token);

    public Task<ProjectFeed> ProjectFeedAsync(string project, string? consumer = null, string? key = null,
        long after = 0, string? question = null, string? commit = null, CancellationToken token = default) {
        var path = "api/coordination/v1/updates?project=" + Uri.EscapeDataString(project) +
            "&after=" + after.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (name, value) in new[] { ("consumer", consumer), ("key", key), ("question", question), ("commit", commit) })
            if (value is not null) path += "&" + name + "=" + Uri.EscapeDataString(value);
        return GetAsync(path, LedgerReadJson.Default.ProjectFeed, token, readRejection: true);
    }
}
