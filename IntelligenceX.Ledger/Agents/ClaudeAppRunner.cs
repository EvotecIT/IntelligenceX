using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Runs helper turns in the Claude chat the user chose for them (<see cref="ClaudeAppJobs"/>) instead of starting
/// the CLI. One turn is one folder, found again after a restart of this service, so a running turn is never started twice.</summary>
internal sealed class ClaudeAppRunner(string stateDirectory, TimeSpan? poll = null) {
    /// <summary>How long an open chat may leave a job unclaimed.</summary>
    internal static readonly TimeSpan PickupLimit = TimeSpan.FromMinutes(10);
    /// <summary>How long the chat must look closed before its running turn counts as lost; covers a Mac waking from sleep.</summary>
    internal static readonly TimeSpan ClosedLimit = TimeSpan.FromMinutes(3);
    private readonly TimeSpan _poll = poll ?? TimeSpan.FromSeconds(2);

    private string Folder(string session, string turn) => Path.Combine(ClaudeAppJobs.Root(stateDirectory), session, turn);

    /// <summary>Whether this turn belongs here: a chat runs the jobs, or the turn was already handed to one.</summary>
    internal bool Handles(string session, string turn) =>
        ClaudeAppJobs.Host(stateDirectory) is not null || File.Exists(Path.Combine(Folder(session, turn), ClaudeAppJobs.JobFile));

    /// <summary>Same contract as <see cref="ClaudeRunner.RunTurnAsync"/>, except that the limit runs from the moment the chat
    /// starts the turn, since a subagent's activity isn't visible here.</summary>
    internal async Task<TurnOutcome> RunTurnAsync(string session, string turn, bool resume, string workspace, string prompt, JsonObject schema,
        string? model, string? effort, TimeSpan limit, Func<Task> accepted, CancellationToken token) {
        TurnOutcome Outcome(string status, string? text, string? error = null) =>
            new("claude-" + session, status, text, TurnTokens.None, model ?? "claude", error);
        var folder = Folder(session, turn);
        var job = Path.Combine(folder, ClaudeAppJobs.JobFile);
        var claim = Path.Combine(folder, ClaudeAppJobs.ClaimFile);
        if (!File.Exists(job)) {
            var earlier = Earlier(session);
            if (resume && earlier.Length == 0) return Outcome("rejected", null, ClaudeRunner.NoSession);
            LocalFiles.WriteAtomic(Path.Combine(folder, ClaudeAppJobs.SchemaFile), schema.ToJsonString());
            LocalFiles.WriteAtomic(Path.Combine(folder, ClaudeAppJobs.PromptFile), resume ? Continue(earlier) + prompt : prompt);
            // Last, because the chat may start a job as soon as this file exists.
            LocalFiles.WriteAtomic(job, new JsonObject { ["workspace"] = workspace, ["model"] = model, ["effort"] = effort }.ToJsonString());
        }
        var started = false;
        TimeSpan waiting = default, unclaimed = default, nextSignal = default, closed = default, unreadable = default;
        while (true) {
            var claimed = File.Exists(claim);
            if (claimed && !started) {
                started = true;
                await accepted().ConfigureAwait(false);
            }
            // An answer that doesn't parse may still be being written.
            if (claimed && LocalFiles.ReadShared(Path.Combine(folder, ClaudeAppJobs.AnswerFile)) is { } answer &&
                (Complete(answer) || (unreadable += _poll) > TimeSpan.FromMinutes(1))) return Outcome("completed", answer);
            var now = DateTimeOffset.UtcNow;
            var alive = ClaudeAppJobs.Alive(stateDirectory, now);
            if (claimed) {
                closed = alive ? default : closed + _poll;
                if (closed > ClosedLimit) return Outcome("failed", null, "The Claude chat that ran it was closed.");
                if (now.UtcDateTime - File.GetLastWriteTimeUtc(claim) > limit)
                    return Outcome("timed-out", null, "The Claude chat gave no answer for " + (int)limit.TotalMinutes + " minutes.");
            } else {
                File.SetLastWriteTimeUtc(job, now.UtcDateTime);
                waiting += _poll;
                if (alive) {
                    if (unclaimed >= nextSignal) {
                        nextSignal = unclaimed + TimeSpan.FromMinutes(1);
                        Ping(stateDirectory);
                    }
                    unclaimed += _poll;
                }
                if ((unclaimed > PickupLimit || waiting > limit) && ClaudeAppJobs.TryClaim(folder)) {
                    Directory.Delete(folder, recursive: true);
                    return Outcome("rejected", null, alive ? "the Claude chat for Ledger jobs is open but didn't start it (it may be at its usage limit)"
                        : "the Claude chat for Ledger jobs is closed; open it, or type \"" + ClaudeAppJobs.On + "\" in another chat");
                }
            }
            await Task.Delay(_poll, token).ConfigureAwait(false);
        }
    }

    /// <summary>Changes the file the chat's hook watches. The hook notes the chat is open and starts a turn only for waiting jobs.</summary>
    internal static void Ping(string stateDirectory) {
        if (ClaudeAppJobs.Host(stateDirectory) is not { } host || LedgerInbox.WakeSignalPath(stateDirectory, host) is not { } path || !File.Exists(path)) return;
        try { LocalFiles.WriteAtomic(path, Guid.NewGuid().ToString("N")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AgentService.Log("claude-signal-failed", host + " " + error.GetType().Name); }
    }

    private static bool Complete(string answer) {
        try { using var json = JsonDocument.Parse(answer); return json.RootElement.ValueKind == JsonValueKind.Object; }
        catch (JsonException) { return false; }
    }

    private string[] Earlier(string session) {
        var job = Path.Combine(ClaudeAppJobs.Root(stateDirectory), session);
        return !Directory.Exists(job) ? [] : Directory.EnumerateDirectories(job).Where(turn => File.Exists(Path.Combine(turn, ClaudeAppJobs.ClaimFile)))
            .OrderBy(turn => File.GetLastWriteTimeUtc(Path.Combine(turn, ClaudeAppJobs.PromptFile))).ToArray();
    }

    /// <summary>Every turn is a new subagent, so it reads what the earlier ones were asked and answered.</summary>
    private static string Continue(string[] earlier) =>
        "This continues a task that was started earlier; you don't have that conversation. First read, in this order:\n" +
        string.Join("\n", earlier.Select(turn => "- " + Path.Combine(turn, ClaudeAppJobs.PromptFile) +
            (File.Exists(Path.Combine(turn, ClaudeAppJobs.AnswerFile)) ? " and its answer " + Path.Combine(turn, ClaudeAppJobs.AnswerFile) : " (ended without an answer)"))) +
        "\nThen check what is already done in your working directory before you go on.\n\n";

    /// <summary>Removes the folders of jobs nothing has touched for <paramref name="age"/>.</summary>
    internal static void Prune(string stateDirectory, TimeSpan age) {
        var root = ClaudeAppJobs.Root(stateDirectory);
        if (!Directory.Exists(root)) return;
        foreach (var job in Directory.EnumerateDirectories(root)) {
            try {
                if (Guid.TryParse(Path.GetFileName(job), out _) && Directory.EnumerateFiles(job, "*", SearchOption.AllDirectories)
                        .Select(File.GetLastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(job)).Max() < DateTime.UtcNow - age)
                    Directory.Delete(job, recursive: true);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AgentService.Log("claude-job-not-removed", error.GetType().Name); }
        }
    }
}
