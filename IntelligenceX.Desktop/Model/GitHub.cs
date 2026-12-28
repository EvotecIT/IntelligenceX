using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Desktop.Model;

internal enum GitHubState {
    /// <summary>Nobody allowed reading GitHub yet, so nothing was asked.</summary>
    Off,
    Reading,
    /// <summary>Allowed, but there is no usable sign-in on this PC.</summary>
    SignedOut,
    Ready
}

/// <summary>Something that happened on GitHub.</summary>
internal sealed record GitHubEvent(string Title, string Repository, string What, DateTimeOffset AtUtc, string? Url);

/// <summary>What the GitHub page shows. <see cref="Allow"/> turns reading on or off, <see cref="Again"/> reads now and
/// <see cref="SignIn"/> starts GitHub's own sign-in.</summary>
internal sealed record GitHubDesk(GitHubState State) {
    public GitHubPullRequestInbox Inbox { get; init; } = new();
    public IReadOnlyList<GitHubEvent> Events { get; init; } = [];
    public string? EventsProblem { get; init; }
    public DateTimeOffset? ReadAtUtc { get; init; }
    public string? Problem { get; init; }
    /// <summary>GitHub refused a token set in the environment, which no sign-in replaces.</summary>
    public bool TokenRefused { get; init; }
    public Action<bool>? Allow { get; init; }
    public Action? Again { get; init; }
    public Func<bool>? SignIn { get; init; }

    /// <summary>What a pull request waits for from the person, or null when it waits for someone else.</summary>
    public static string? WaitsFor(GitHubInboxPullRequest pull) => pull switch {
        { ReviewRequested: true } => "Your review is asked for",
        { IsDraft: true } => null,
        { HasConflicts: true } => "Conflicts with its target branch",
        { Checks: AgentCheckState.Failure } => "Checks failed",
        { Review: GitHubReviewState.ChangesRequested } => "Changes were asked for",
        { Review: GitHubReviewState.Approved, Checks: AgentCheckState.Success or AgentCheckState.Unknown } => "Approved, ready to merge",
        _ => null
    };
}
