using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Runs helper turns in the Claude chat the user chose for them (<see cref="ClaudeAppJobs"/>) instead of starting
/// the CLI. One turn is one folder, found again after a restart of this service, so a running turn is never started twice.</summary>
internal sealed class ClaudeAppRunner(string stateDirectory, TimeSpan? poll = null) {
    /// <summary>How long an open chat may leave a job unclaimed.</summary>
    internal TimeSpan PickupLimit { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>How long the chat must look closed before its running turn counts as lost; covers a Mac waking from sleep.</summary>
    internal static readonly TimeSpan ClosedLimit = TimeSpan.FromMinutes(3);
    /// <summary>How long an answer may stay incomplete before the job is stopped.</summary>
    internal TimeSpan InvalidLimit { get; init; } = TimeSpan.FromMinutes(1);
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
        string? invalid = null;
        TimeSpan waiting = default, unclaimed = default, nextSignal = default, closed = default, unreadable = default;
        try {
            while (true) {
                var now = DateTimeOffset.UtcNow;
                var claimed = File.Exists(claim);
                // A hook that died between reserving the job and noting the start may have started it, so it counts as started.
                if (!started && claimed && (File.Exists(Path.Combine(folder, ClaudeAppJobs.StartedFile)) ||
                    now.UtcDateTime - File.GetLastWriteTimeUtc(claim) > TimeSpan.FromMinutes(1))) {
                    started = true;
                    await accepted().ConfigureAwait(false);
                }
                if (started) {
                    if (LocalFiles.ReadShared(Path.Combine(folder, ClaudeAppJobs.AnswerFile)) is { } answer) {
                        if (Ended(folder, answer, schema)) {
                            if (!IsStopped(answer)) return Outcome("completed", answer);
                            return invalid is null ? Outcome("timed-out", null, "It was stopped in the Claude chat, or that chat was closed.")
                                : Outcome("failed", invalid, "Its answer wasn't in the requested format.");
                        }
                        // It may still be being written. After a minute it's wrong, but whoever wrote it may still be working.
                        // An empty file caught mid-rewrite doesn't replace a wrong answer already seen, but one that stays
                        // empty past the limit counts as wrong too.
                        if ((unreadable += _poll) > InvalidLimit && (invalid is null || !string.IsNullOrWhiteSpace(answer))) invalid = answer;
                    }
                    // The chat that took the job, whichever chat new jobs go to now.
                    var claimer = ClaudeAppJobs.Claimer(folder);
                    PingWhenQuiet(claimer, now);
                    closed = ClaudeAppJobs.Alive(stateDirectory, claimer, now) ? default : closed + _poll;
                    if (closed > ClosedLimit) End(folder);
                    // Returns only once the chat confirms the stop, so nothing else starts in the same workspace before that.
                    else if (invalid is not null || now.UtcDateTime - File.GetLastWriteTimeUtc(claim) > limit) RequestStop(folder);
                } else if (!claimed) {
                    File.SetLastWriteTimeUtc(job, now.UtcDateTime);
                    var host = ClaudeAppJobs.Host(stateDirectory);
                    var alive = ClaudeAppJobs.Alive(stateDirectory, host, now);
                    waiting += _poll;
                    if (alive) {
                        if (waiting >= nextSignal) {
                            nextSignal = waiting + TimeSpan.FromMinutes(1);
                            Ping(stateDirectory, host);
                        }
                        // A chat in the middle of the user's own work takes the job after that.
                        if (!ClaudeAppJobs.Busy(stateDirectory, host)) unclaimed += _poll;
                    }
                    if ((unclaimed > PickupLimit || waiting > limit) && Withdraw(folder))
                        return Outcome("rejected", null, alive ? "the Claude chat for Ledger jobs is open but didn't start it (it may be at its usage limit)"
                            : "the Claude chat for Ledger jobs is closed; open it, or type \"" + ClaudeAppJobs.On + "\" in another chat");
                }
                await Task.Delay(_poll, token).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            // Nobody waits for it any more. After a restart of this service the turn is offered again.
            if (!File.Exists(claim)) Withdraw(folder);
            throw;
        }
    }

    /// <summary>Stops whatever the chat still runs for a job. True once nothing does: the chat confirmed it or is closed.</summary>
    internal bool Stop(string session, DateTimeOffset now) {
        var root = Path.Combine(ClaudeAppJobs.Root(stateDirectory), session);
        if (!Directory.Exists(root)) return true;
        var stopped = true;
        foreach (var folder in Directory.EnumerateDirectories(root)) {
            if (!File.Exists(Path.Combine(folder, ClaudeAppJobs.JobFile)) || Ended(folder) || Withdraw(folder)) continue;
            var claimer = ClaudeAppJobs.Claimer(folder);
            if (ClaudeAppJobs.Alive(stateDirectory, claimer, now)) {
                _closedSince.TryRemove(folder, out _);
                RequestStop(folder);
                stopped = false;
            } else if (now - _closedSince.GetOrAdd(folder, now) <= ClosedLimit) {
                // A Mac that just woke up needs a moment to answer.
                PingWhenQuiet(claimer, now);
                stopped = false;
            } else {
                End(folder);
                _closedSince.TryRemove(folder, out _);
            }
        }
        return stopped;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _closedSince = new();
    private DateTimeOffset _pingedAt = DateTimeOffset.MinValue;

    private static bool Withdraw(string folder) {
        if (!ClaudeAppJobs.TryClaim(folder)) return false;
        Directory.Delete(folder, recursive: true);
        return true;
    }

    private static void End(string folder) {
        LocalFiles.WriteAtomic(Path.Combine(folder, ClaudeAppJobs.AnswerFile), ClaudeAppJobs.Stopped);
        File.Delete(Path.Combine(folder, ClaudeAppJobs.StopFile));
    }

    private static bool Ended(string folder) {
        var schema = LocalFiles.ReadShared(Path.Combine(folder, ClaudeAppJobs.SchemaFile));
        return LocalFiles.ReadShared(Path.Combine(folder, ClaudeAppJobs.AnswerFile)) is { } answer && schema is not null &&
            Ended(folder, answer, JsonNode.Parse(schema)!.AsObject());
    }

    /// <summary>Whether this is a job's final answer or its confirmed stop. Anything else, such as half a file, proves nothing.</summary>
    private static bool Ended(string folder, string answer, JsonObject schema) {
        if (!IsStopped(answer) && !Matches(answer, schema)) return false;
        File.Delete(Path.Combine(folder, ClaudeAppJobs.StopFile));
        return true;
    }

    private void RequestStop(string folder) {
        var stop = Path.Combine(folder, ClaudeAppJobs.StopFile);
        // Asked again now and then; the hook decides whether that starts another turn.
        if (File.Exists(stop) && DateTimeOffset.UtcNow - _pingedAt < TimeSpan.FromMinutes(1)) return;
        if (!File.Exists(stop)) File.WriteAllText(stop, "");
        _pingedAt = DateTimeOffset.UtcNow;
        Ping(stateDirectory, ClaudeAppJobs.Claimer(folder));
    }

    private void PingWhenQuiet(string? session, DateTimeOffset now) {
        if (session is null || now - ClaudeAppJobs.LastSeen(stateDirectory, session) < ClaudeAppJobs.PingAfter || now - _pingedAt < TimeSpan.FromMinutes(1)) return;
        _pingedAt = now;
        Ping(stateDirectory, session);
    }

    /// <summary>Changes the file the chat's hook watches. The hook notes the chat is open and starts a turn only for waiting jobs.</summary>
    internal static void Ping(string stateDirectory, string? host) {
        if (host is null || LedgerInbox.WakeSignalPath(stateDirectory, host) is not { } path || !File.Exists(path)) return;
        try { LocalFiles.WriteAtomic(path, Guid.NewGuid().ToString("N")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AgentService.Log("claude-signal-failed", host + " " + error.GetType().Name); }
    }

    private static bool IsStopped(string answer) {
        try { using var json = JsonDocument.Parse(answer); return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("stopped", out var stopped) && stopped.ValueKind == JsonValueKind.True; }
        catch (JsonException) { return false; }
    }

    private static bool Matches(string answer, JsonObject schema) {
        try { using var json = JsonDocument.Parse(answer); return Matches(json.RootElement, schema); }
        catch (JsonException) { return false; }
    }

    /// <summary>The CLI enforces the answer's schema; a chat only promises it. Covers what our schemas use.</summary>
    private static bool Matches(JsonElement value, JsonObject schema) {
        var kind = value.ValueKind;
        if (schema["type"] is JsonValue type && type.GetValue<string>() switch {
            "object" => kind != JsonValueKind.Object, "array" => kind != JsonValueKind.Array, "string" => kind != JsonValueKind.String,
            "integer" => kind != JsonValueKind.Number || !value.TryGetInt64(out _), "number" => kind != JsonValueKind.Number,
            "boolean" => kind is not (JsonValueKind.True or JsonValueKind.False), _ => false
        }) return false;
        if (schema["enum"] is JsonArray allowed && !allowed.Any(item => item is JsonValue text && kind == JsonValueKind.String &&
            text.TryGetValue<string>(out var option) && option == value.GetString())) return false;
        if (kind == JsonValueKind.Object) {
            if (schema["required"] is JsonArray required && required.Any(name => !value.TryGetProperty(name!.GetValue<string>(), out _))) return false;
            if (schema["properties"] is JsonObject properties && value.EnumerateObject().Any(property =>
                properties[property.Name] is JsonObject inner && !Matches(property.Value, inner))) return false;
        }
        return kind != JsonValueKind.Array || schema["items"] is not JsonObject items || value.EnumerateArray().All(item => Matches(item, items));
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
        var host = ClaudeAppJobs.Host(stateDirectory);
        foreach (var file in Directory.EnumerateFiles(root, "*-*")) {
            if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - age && (host is null || !file.EndsWith(host, StringComparison.OrdinalIgnoreCase))) File.Delete(file);
        }
        foreach (var job in Directory.EnumerateDirectories(root)) {
            try {
                if (Guid.TryParse(Path.GetFileName(job), out _) && Directory.EnumerateFiles(job, "*", SearchOption.AllDirectories)
                        .Select(File.GetLastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(job)).Max() < DateTime.UtcNow - age)
                    Directory.Delete(job, recursive: true);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AgentService.Log("claude-job-not-removed", error.GetType().Name); }
        }
    }
}
