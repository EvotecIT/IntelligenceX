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

    /// <summary>The agent asks the chat for a sign of life when the last is older than this; no model runs for it.</summary>
    public static readonly TimeSpan PingAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AliveFor = TimeSpan.FromMinutes(12);
    /// <summary>The agent refreshes a waiting job's file; one it stopped refreshing (cancelled, service down) isn't started.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OfferAgainAfter = TimeSpan.FromMinutes(5);

    public static string Root(string stateDirectory) => Path.Combine(Path.GetFullPath(stateDirectory), "claude-jobs");
    private static string HostFile(string stateDirectory) => Path.Combine(Root(stateDirectory), "host");
    private static string SeenFile(string stateDirectory) => Path.Combine(Root(stateDirectory), "seen");
    private static string OfferedFile(string stateDirectory) => Path.Combine(Root(stateDirectory), "offered");

    /// <summary>The chat that runs this machine's jobs, or null when none was chosen.</summary>
    public static string? Host(string stateDirectory) {
        try { return File.Exists(HostFile(stateDirectory)) && File.ReadAllText(HostFile(stateDirectory)).Trim() is { Length: > 0 } session ? session : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>When the chat's hook last ran.</summary>
    public static DateTimeOffset LastSeen(string stateDirectory) =>
        File.Exists(SeenFile(stateDirectory)) ? File.GetLastWriteTimeUtc(SeenFile(stateDirectory)) : DateTimeOffset.MinValue;

    public static bool Alive(string stateDirectory, DateTimeOffset now) =>
        Host(stateDirectory) is not null && now - LastSeen(stateDirectory) < AliveFor;

    /// <summary>Notes that the chat is open. False when this session isn't the one that runs jobs.</summary>
    internal static bool Seen(string stateDirectory, string session) {
        if (!string.Equals(Host(stateDirectory), session, StringComparison.OrdinalIgnoreCase)) return false;
        // Two hook runs can overlap; either one is the sign of life.
        try { File.WriteAllText(SeenFile(stateDirectory), ""); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return true;
    }

    /// <summary>Handles the on and off lines. Returns what the chat should tell the user, or null for any other prompt.</summary>
    internal static string? Switch(string stateDirectory, string session, string prompt, string? permissionMode) {
        prompt = prompt.Trim();
        if (string.Equals(prompt, Off, StringComparison.OrdinalIgnoreCase)) {
            if (string.Equals(Host(stateDirectory), session, StringComparison.OrdinalIgnoreCase)) File.Delete(HostFile(stateDirectory));
            return Host(stateDirectory) is null
                ? "This chat doesn't run Ledger jobs any more. Tell the user that in one sentence. Jobs already started here should still finish."
                : "Another chat runs this machine's Ledger jobs, so nothing changed. Tell the user to type \"" + Off + "\" there.";
        }
        if (!string.Equals(prompt, On, StringComparison.OrdinalIgnoreCase)) return null;
        // The agent reaches the chat through this file, which the session start hook creates.
        if (LedgerInbox.WakeSignalPath(stateDirectory, session) is not { } signal || !File.Exists(signal))
            return "The Ledger can't reach this chat yet. Tell the user to start a new Claude Code chat and type \"" + On + "\" there.";
        Directory.CreateDirectory(Root(stateDirectory));
        File.WriteAllText(HostFile(stateDirectory), session);
        Seen(stateDirectory, session);
        return "The user chose this chat to run the Ledger's Claude jobs on this machine. Jobs arrive here by themselves through the " +
            "Ledger hook, each with its own instructions. Nothing needs doing now. Tell the user in two short sentences that jobs will run " +
            "here while this chat and the app stay open, and that typing \"" + Off + "\" stops it." +
            (permissionMode is null or "bypassPermissions" ? "" : " Also tell them that this chat's permission mode is " + permissionMode +
                ", so a job may stop to wait for their approval; changing that is their choice.");
    }

    /// <summary>Whether a turn should be started for waiting jobs. One offer covers every job waiting at that moment.</summary>
    internal static bool Offer(string stateDirectory, DateTimeOffset now) {
        var waiting = Waiting(stateDirectory, now);
        if (waiting.Length == 0) return false;
        var offered = OfferedFile(stateDirectory);
        var last = File.Exists(offered) ? File.GetLastWriteTimeUtc(offered) : DateTime.MinValue;
        if (now.UtcDateTime - last < OfferAgainAfter && waiting.All(job => File.GetLastWriteTimeUtc(Path.Combine(job, PromptFile)) <= last)) return false;
        File.WriteAllText(offered, "");
        return true;
    }

    private static string[] Waiting(string stateDirectory, DateTimeOffset now) => !Directory.Exists(Root(stateDirectory)) ? [] :
        Directory.EnumerateDirectories(Root(stateDirectory)).SelectMany(job => Directory.EnumerateDirectories(job))
            .Where(job => File.Exists(Path.Combine(job, JobFile)) && !File.Exists(Path.Combine(job, ClaimFile)) &&
                now.UtcDateTime - File.GetLastWriteTimeUtc(Path.Combine(job, JobFile)) < FreshFor)
            .Order(StringComparer.Ordinal).ToArray();

    /// <summary>Claims the waiting jobs that fit and returns the instructions that start them.</summary>
    internal static List<(string Folder, string Text)> Claim(string stateDirectory, DateTimeOffset now, Func<string, bool> reserve, Action<string> release) {
        var claimed = new List<(string, string)>();
        foreach (var job in Waiting(stateDirectory, now)) {
            string text;
            try { text = Instructions(job); }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { continue; }
            if (!reserve(text)) continue;
            if (TryClaim(job)) claimed.Add((job, text));
            else release(text);
        }
        return claimed;
    }

    /// <summary>Takes a job for good: the chat to start it, or the agent to withdraw it. Only one of them can.</summary>
    public static bool TryClaim(string job) {
        try { using var claim = File.Open(Path.Combine(job, ClaimFile), FileMode.CreateNew, FileAccess.Write); return true; }
        catch (IOException) { return false; }
    }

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
