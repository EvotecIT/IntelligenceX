using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Hands Ledger jobs to a Claude chat the user keeps open, so they run on the app's own sign-in. The agent
/// service and the chat's hook share this folder: the hook notes that the chat is alive, claims waiting jobs and gives
/// them to the chat as background subagents; each subagent leaves its answer in the job's folder.</summary>
public static class ClaudeAppJobs {
    /// <summary>What the user types in a chat, as the whole prompt, to make it run this machine's jobs, or to stop.</summary>
    public const string On = "Ledger jobs: on", Off = "Ledger jobs: off";
    public const string Trigger = "Ledger job signal: start the jobs the Ledger hook adds to this turn. If it adds none, stop.";

    public const string JobFile = "job.json", PromptFile = "prompt.md", SchemaFile = "schema.json", ClaimFile = "claimed", AnswerFile = "answer.json";
    /// <summary>Written once the chat has the job; a claim alone only reserves it.</summary>
    public const string StartedFile = "started";
    /// <summary>The agent asks for a running job to be stopped with the first, and removes it once the job has ended; the hook notes it told the chat with the second.</summary>
    public const string StopFile = "stop", StopSentFile = "stop-sent";
    /// <summary>The answer of a job that was stopped.</summary>
    public const string Stopped = "{\"stopped\":true}";

    /// <summary>The agent asks the chat for a sign of life when the last is older than this; no model runs for it.</summary>
    public static readonly TimeSpan PingAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AliveFor = TimeSpan.FromMinutes(12);
    /// <summary>The agent refreshes a waiting job's file; one it stopped refreshing (cancelled, service down) isn't started.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OfferAgainAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StopAgainAfter = TimeSpan.FromMinutes(10);

    public static string Root(string stateDirectory) => Path.Combine(Path.GetFullPath(stateDirectory), "claude-jobs");
    private static string HostFile(string stateDirectory) => Path.Combine(Root(stateDirectory), "host");
    private static string SeenFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "seen-" + FileName(session));
    private static string OfferedFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "offered-" + FileName(session));
    private static string FileName(string session) => string.Concat(session.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')).ToLowerInvariant();

    /// <summary>The chat that runs this machine's jobs, or null when none was chosen.</summary>
    public static string? Host(string stateDirectory) {
        try { return File.Exists(HostFile(stateDirectory)) && File.ReadAllText(HostFile(stateDirectory)).Trim() is { Length: > 0 } session ? session : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The chat that took a job, or null when none did.</summary>
    public static string? Claimer(string job) {
        try { return File.ReadAllText(Path.Combine(job, ClaimFile)).Trim() is { Length: > 0 } session ? session : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>When a chat's hook last ran. Kept for every chat that was chosen once, because its jobs may still run.</summary>
    public static DateTimeOffset LastSeen(string stateDirectory, string session) =>
        File.Exists(SeenFile(stateDirectory, session)) ? File.GetLastWriteTimeUtc(SeenFile(stateDirectory, session)) : DateTimeOffset.MinValue;

    public static bool Alive(string stateDirectory, string? session, DateTimeOffset now) =>
        session is not null && now - LastSeen(stateDirectory, session) < AliveFor;

    /// <summary>Notes that the chat is open. False when this session never ran jobs.</summary>
    internal static bool Seen(string stateDirectory, string session) {
        if (!IsHost(stateDirectory, session) && !File.Exists(SeenFile(stateDirectory, session))) return false;
        // Two hook runs can overlap; either one is the sign of life.
        try { File.WriteAllText(SeenFile(stateDirectory, session), ""); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return true;
    }

    private static bool IsHost(string stateDirectory, string session) =>
        string.Equals(Host(stateDirectory), session, StringComparison.OrdinalIgnoreCase);

    /// <summary>Handles the on and off lines. Returns what the chat should tell the user, or null for any other prompt.</summary>
    internal static string? Switch(string stateDirectory, string session, string prompt, string? permissionMode) {
        prompt = Typed(prompt, out var scheduled);
        if (string.Equals(prompt, Off, StringComparison.OrdinalIgnoreCase)) {
            if (IsHost(stateDirectory, session)) File.Delete(HostFile(stateDirectory));
            return Host(stateDirectory) is null
                ? "This chat doesn't run Ledger jobs any more. Tell the user that in one sentence. Jobs already started here should still finish."
                : "Another chat runs this machine's Ledger jobs, so nothing changed. Tell the user to type \"" + Off + "\" there.";
        }
        if (!string.Equals(prompt, On, StringComparison.OrdinalIgnoreCase)) return null;
        // A scheduled task only fills the gap when no open chat runs the jobs, such as after a restart of the app.
        if (scheduled && !IsHost(stateDirectory, session) && Alive(stateDirectory, Host(stateDirectory), DateTimeOffset.UtcNow))
            return "Another open chat already runs this machine's Ledger jobs, so nothing changed. Nothing needs doing. Reply with just: already on.";
        // The agent reaches the chat through this file, which the session start hook creates.
        if (LedgerInbox.WakeSignalPath(stateDirectory, session) is not { } signal || !File.Exists(signal))
            return "The Ledger can't reach this chat yet. Tell the user to start a new Claude Code chat and type \"" + On + "\" there.";
        Directory.CreateDirectory(Root(stateDirectory));
        // Replaced in one step: a half-written file would look like no chat was chosen.
        var next = HostFile(stateDirectory) + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(next, session);
        File.Move(next, HostFile(stateDirectory), overwrite: true);
        Seen(stateDirectory, session);
        return "The user chose this chat to run the Ledger's Claude jobs on this machine. Jobs arrive here by themselves through the " +
            "Ledger hook, each with its own instructions. Nothing needs doing now. Tell the user in two short sentences that jobs will run " +
            "here while this chat and the app stay open, and that typing \"" + Off + "\" stops it." +
            (permissionMode is null or "bypassPermissions" ? "" : " Also tell them that this chat's permission mode is " + permissionMode +
                ", so a job may stop to wait for their approval; changing that is their choice.");
    }

    /// <summary>What the user typed. The app puts its own notes before the first message of a chat without a project folder, and
    /// wraps a scheduled task's instructions in a block with notes of its own; there the last line is what counts.</summary>
    private static string Typed(string prompt, out bool scheduled) {
        const string open = "<system-reminder>", close = "</system-reminder>";
        prompt = prompt.Trim();
        while (prompt.StartsWith(open, StringComparison.Ordinal) && prompt.IndexOf(close, StringComparison.Ordinal) is > 0 and var end)
            prompt = prompt[(end + close.Length)..].Trim();
        const string task = "</scheduled-task>";
        scheduled = prompt.StartsWith("<scheduled-task ", StringComparison.Ordinal) && prompt.EndsWith(task, StringComparison.Ordinal);
        return scheduled ? prompt[..^task.Length].TrimEnd().Split('\n')[^1].Trim() : prompt;
    }

    /// <summary>Whether a turn should be started for jobs to start or stop. One offer covers everything there at that moment.</summary>
    internal static bool Offer(string stateDirectory, string session, DateTimeOffset now) {
        var pending = (IsHost(stateDirectory, session) ? Waiting(stateDirectory, now).Select(job => Path.Combine(job, PromptFile)) : [])
            .Concat(ToStop(stateDirectory, session, now).Select(job => Path.Combine(job, StopFile))).ToArray();
        if (pending.Length == 0) return false;
        var offered = OfferedFile(stateDirectory, session);
        var last = File.Exists(offered) ? File.GetLastWriteTimeUtc(offered) : DateTime.MinValue;
        if (now.UtcDateTime - last < OfferAgainAfter && pending.All(file => File.GetLastWriteTimeUtc(file) <= last)) return false;
        File.WriteAllText(offered, "");
        return true;
    }

    private static IEnumerable<string> Jobs(string stateDirectory) => !Directory.Exists(Root(stateDirectory)) ? [] :
        Directory.EnumerateDirectories(Root(stateDirectory)).SelectMany(job => Directory.EnumerateDirectories(job));

    /// <summary>The jobs this chat runs that the agent wants stopped. Asked again when the chat didn't confirm it.</summary>
    private static string[] ToStop(string stateDirectory, string session, DateTimeOffset now) =>
        Jobs(stateDirectory).Where(job => File.Exists(Path.Combine(job, StopFile)) &&
            string.Equals(Claimer(job), session, StringComparison.OrdinalIgnoreCase) &&
            now.UtcDateTime - File.GetLastWriteTimeUtc(Path.Combine(job, StopSentFile)) > StopAgainAfter).ToArray();

    private static string[] Waiting(string stateDirectory, DateTimeOffset now) =>
        Jobs(stateDirectory).Where(job => File.Exists(Path.Combine(job, JobFile)) && !File.Exists(Path.Combine(job, ClaimFile)) &&
                now.UtcDateTime - File.GetLastWriteTimeUtc(Path.Combine(job, JobFile)) < FreshFor)
            .Order(StringComparer.Ordinal).ToArray();

    /// <summary>Takes what fits for this chat: jobs to stop, then waiting jobs to start. <see cref="Delivered"/> settles them.</summary>
    internal static List<(string Folder, string Text, bool Stop)> Claim(string stateDirectory, string session, DateTimeOffset now,
        Func<string, bool> reserve, Action<string> release) {
        var claimed = new List<(string, string, bool)>();
        foreach (var job in ToStop(stateDirectory, session, now)) {
            var text = StopInstructions(job);
            if (reserve(text)) claimed.Add((job, text, true));
        }
        foreach (var job in IsHost(stateDirectory, session) ? Waiting(stateDirectory, now) : []) {
            string text;
            try { text = Instructions(job); }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { continue; }
            if (!reserve(text)) continue;
            if (TryClaim(job, session)) claimed.Add((job, text, false));
            else release(text);
        }
        return claimed;
    }

    /// <summary>Records whether the chat got what <see cref="Claim"/> took for it; what it didn't get waits again.</summary>
    internal static void Delivered(List<(string Folder, string Text, bool Stop)> jobs, bool printed) {
        foreach (var (folder, _, stop) in jobs) {
            if (printed) File.WriteAllText(Path.Combine(folder, stop ? StopSentFile : StartedFile), "");
            else if (!stop) File.Delete(Path.Combine(folder, ClaimFile));
        }
    }

    /// <summary>Takes a job for good: a chat to start it, or the agent (no session) to withdraw it. Only one of them can.</summary>
    public static bool TryClaim(string job, string? session = null) {
        try {
            using var claim = new StreamWriter(File.Open(Path.Combine(job, ClaimFile), FileMode.CreateNew, FileAccess.Write));
            claim.Write(session);
            return true;
        } catch (IOException) { return false; }
    }

    private static string StopInstructions(string job) =>
        "Ledger job to stop. The job in " + job + " was cancelled or ran too long. If the background subagent you started for it still runs, " +
        "stop it, and any command it left running. Once you have checked that nothing of it runs any more, write exactly " + Stopped + " to " +
        Path.Combine(job, AnswerFile) + ", unless that file already holds a complete answer that matches " + Path.Combine(job, SchemaFile) + ". If you can't stop it, don't write the file; tell the user instead.";

    private static string Instructions(string job) {
        var details = JsonNode.Parse(File.ReadAllText(Path.Combine(job, JobFile)))!.AsObject();
        string? Value(string name) => details[name]?.GetValue<string>();
        return "Ledger job. The user chose this chat to run these jobs by typing \"" + On + "\". Start one background subagent for it now " +
            "(general-purpose" + (Value("model") is { } model ? ", model " + model : "") + (Value("effort") is { } effort ? ", effort " + effort : "") +
            ") and don't do the work in this chat. Give the subagent exactly this prompt:\n\n" +
            "Read " + Path.Combine(job, PromptFile) + " and do that task. Work in " + Value("workspace") + " and leave other folders alone unless the task " +
            "names them. Nobody can answer you while you work; if you need a decision, the answer format has a way to ask. As your last step, write " +
            "your final answer to " + Path.Combine(job, AnswerFile) + " as one JSON object that matches " + Path.Combine(job, SchemaFile) +
            ", then reply with just: done.\n\n" +
            "Reply here with one short line. When the subagent finishes without writing that file, write it yourself from what it reported.";
    }
}
