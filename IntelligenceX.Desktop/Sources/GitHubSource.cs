using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Desktop.Sources;

/// <summary>One read of GitHub. Notifications are apart, because a sign-in may not be allowed to see them.</summary>
internal sealed record GitHubReading(GitHubPullRequestInbox Inbox, IReadOnlyList<GitHubNotificationThread>? Notifications);

internal interface IGitHubReader : IDisposable {
    Task<GitHubReading> ReadAsync(CancellationToken token);
}

/// <summary>Reads GitHub with the sign-in of the GitHub CLI, or a token in the environment.</summary>
internal sealed class GitHubReader(string token) : IGitHubReader {
    private readonly GitHubDashboardService _pulls = new(token);
    private readonly GitHubNotificationService _notifications = new(token);

    /// <summary>Null when there is no sign-in on this PC.</summary>
    public static async Task<IGitHubReader?> ConnectAsync(CancellationToken token) =>
        (await GitHubCredentialResolver.ResolveAsync(token).ConfigureAwait(false)).Token is { Length: > 0 } secret ? new GitHubReader(secret) : null;

    public async Task<GitHubReading> ReadAsync(CancellationToken token) {
        var inbox = await _pulls.FetchPullRequestInboxAsync(token).ConfigureAwait(false);
        try { return new(inbox, (await _notifications.FetchAsync(new() { IncludeRead = true, Limit = 30 }, token).ConfigureAwait(false)).Threads); }
        catch (Exception error) when (error is GitHubNotificationApiException or HttpRequestException or System.Text.Json.JsonException) {
            DeskLog.Write("Notifications not read: " + error.Message);
            return new(inbox, null);
        }
    }

    public void Dispose() { _pulls.Dispose(); _notifications.Dispose(); }
}

/// <summary>The person's pull requests and activity. It asks GitHub nothing until they allow it on the page; a small file
/// remembers that.</summary>
internal sealed class GitHubSource(string file, Func<CancellationToken, Task<IGitHubReader?>> connect, ILocalActions actions, TimeProvider? time = null)
    : PolledSource(TimeSpan.FromMinutes(3), time) {
    private const int Listed = 15;
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private IGitHubReader? _reader;
    private GitHubDesk _desk = new(GitHubState.Off);
    private volatile bool _allowed = File.Exists(file);

    protected override async Task<DeskPart> ReadAsync(CancellationToken token) {
        if (!_allowed) { Forget(); return Show(new(GitHubState.Off)); }
        try {
            _reader ??= await connect(token).ConfigureAwait(false);
            if (_reader is null) return Show(new(GitHubState.SignedOut));
            var read = await _reader.ReadAsync(token).ConfigureAwait(false);
            // Turned off while GitHub was answering.
            if (!_allowed) { Forget(); return Show(new(GitHubState.Off)); }
            return Show(new(GitHubState.Ready) {
                Inbox = read.Inbox, ReadAtUtc = _clock.GetUtcNow(), Events = Events(read),
                EventsProblem = read.Notifications is null ? "Notifications aren't shown: this sign-in couldn't read them." : null
            });
        } catch (Exception error) when (!token.IsCancellationRequested && error is not OutOfMemoryException) {
            DeskLog.Write("GitHub not read: " + (error.Message.Length > 300 ? error.Message[..300] : error.Message));
            // The sign-in may have been renewed since, so the next read looks for it again.
            Forget();
            return error.Message.Contains("(401)", StringComparison.Ordinal) ? Show(new(GitHubState.SignedOut))
                : Show((_desk.State == GitHubState.Ready ? _desk : new(GitHubState.Reading)) with { Problem = "GitHub couldn't be read." });
        }
    }

    /// <summary>What happened lately: pull requests that were merged, and what GitHub told the person.</summary>
    internal static GitHubEvent[] Events(GitHubReading read) => [.. read.Inbox.Merged.Select(pull => new GitHubEvent(pull.Title, pull.Repository + " #" + pull.Number, "Merged", pull.MergedAtUtc ?? pull.UpdatedAtUtc ?? default, pull.Url))
        .Concat((read.Notifications ?? []).Select(item => new GitHubEvent(item.Title, item.RepositoryNameWithOwner, Reason(item.Reason), item.UpdatedAtUtc, item.OpenUrl)))
        // A merged pull request also sends a notification.
        .DistinctBy(item => item.Url ?? item.Title, StringComparer.OrdinalIgnoreCase).OrderByDescending(item => item.AtUtc).Take(Listed)];

    private static string Reason(string reason) => reason switch {
        "review_requested" => "Review asked", "mention" or "team_mention" => "You were mentioned", "comment" => "New comment", "author" => "News on your thread",
        "assign" => "Assigned to you", "ci_activity" => "Workflow finished", "state_change" => "Changed state", "security_alert" => "Security alert",
        "approval_requested" => "Approval asked", "invitation" => "Invitation", _ => "Update"
    };

    private DeskPart Show(GitHubDesk desk) => new() { GitHub = _desk = desk with { Allow = Allow, Again = ReadNow, SignIn = () => actions.SignIn("github") } };

    private void Allow(bool on) {
        try {
            if (on) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, "{ \"read\": true }"); } else File.Delete(file);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { DeskLog.Write("GitHub choice not saved: " + error.Message); }
        _allowed = on;
        ReadNow();
    }

    private void Forget() { _reader?.Dispose(); _reader = null; }

    protected override string Explain(Exception error) => "GitHub couldn't be read.";

    public override ValueTask DisposeAsync() { Forget(); return ValueTask.CompletedTask; }
}
