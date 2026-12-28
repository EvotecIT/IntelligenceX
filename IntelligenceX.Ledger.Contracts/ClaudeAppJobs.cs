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
    /// <summary>A turn asked for while the chat works starts when that work ends, so asking again soon only adds empty turns.</summary>
    private static readonly TimeSpan OfferBusyAgainAfter = TimeSpan.FromMinutes(30);

    public static string Root(string stateDirectory) => Path.Combine(Path.GetFullPath(stateDirectory), "claude-jobs");
    private static string HostFile(string stateDirectory) => Path.Combine(Root(stateDirectory), "host");
    private static string SeenFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "seen-" + FileName(session));
    private static string OfferedFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "offered-" + FileName(session));
    private static string BusyFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "busy-" + FileName(session));
    private static string OffFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "off-" + FileName(session));
    /// <summary>Present while a chat runs jobs without having been chosen, so it has to keep qualifying.</summary>
    private static string AdoptedFile(string stateDirectory, string session) => Path.Combine(Root(stateDirectory), "adopted-" + FileName(session));
    /// <summary>App readiness is independent of CLI authentication. A null result means no app route is configured.</summary>
    public static string? Route(string stateDirectory, DateTimeOffset now) {
        var host = Host(stateDirectory);
        if (host is null) return AnyChat(stateDirectory) ? "waiting" : null;
        return Alive(stateDirectory, host, now) ? "ready" : "closed";
    }

    private static bool AnyChat(string stateDirectory) => File.Exists(Path.Combine(Root(stateDirectory), "any"));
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

    /// <summary>Held while a hook changes which chat runs the jobs or whether it is busy, so two chats' hooks can't undo each
    /// other's change. Waits briefly; a hook that can't get it changes nothing, and the next prompt tries again.</summary>
    private static FileStream? Gate(string stateDirectory) {
        Directory.CreateDirectory(Root(stateDirectory));
        for (var attempt = 0; ; attempt++) {
            try { return new FileStream(Path.Combine(Root(stateDirectory), "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(20); }
            catch (IOException) { return null; }
        }
    }

    /// <summary>Handles the on and off lines. Returns what the chat should tell the user, or null for any other prompt.</summary>
    internal static string? Switch(string stateDirectory, string session, string prompt, string? permissionMode) {
        prompt = Typed(prompt);
        var off = string.Equals(prompt, Off, StringComparison.OrdinalIgnoreCase);
        if (!off && !string.Equals(prompt, On, StringComparison.OrdinalIgnoreCase)) return null;
        using var gate = Gate(stateDirectory);
        if (gate is null) return "The Ledger was busy and nothing changed. Tell the user to send the same line again.";
        if (off) {
            if (IsHost(stateDirectory, session)) File.Delete(HostFile(stateDirectory));
            // Kept even while no chat may take jobs by itself, in case that is allowed later.
            File.WriteAllText(OffFile(stateDirectory, session), "");
            if (AnyChat(stateDirectory)) {
                return "This chat doesn't take Ledger jobs any more. Tell the user that in one sentence, and that another open chat on this " +
                    "machine can still take them. Jobs already started here should still finish.";
            }
            return Host(stateDirectory) is null
                ? "This chat doesn't run Ledger jobs any more. Tell the user that in one sentence. Jobs already started here should still finish."
                : "Another chat runs this machine's Ledger jobs, so nothing changed. Tell the user to type \"" + Off + "\" there.";
        }
        if (!Reachable(stateDirectory, session))
            return "The Ledger can't reach this chat yet. Tell the user to start a new Claude Code chat and type \"" + On + "\" there.";
        File.Delete(OffFile(stateDirectory, session));
        File.Delete(AdoptedFile(stateDirectory, session));
        SetHost(stateDirectory, session);
        return "The user chose this chat to run the Ledger's Claude jobs on this machine. Jobs arrive here by themselves through the " +
            "Ledger hook, each with its own instructions. Nothing needs doing now. Tell the user in two short sentences that jobs will run " +
            "here while this chat and the app stay open, and that typing \"" + Off + "\" stops it." +
            (permissionMode is null or "bypassPermissions" ? "" : " Also tell them that this chat's permission mode is " + permissionMode +
                ", so a job may stop to wait for their approval; changing that is their choice.");
    }

    /// <summary>Makes this chat run the jobs when the machine allows any chat to and no open one does. True when it now does.
    /// A chat that asks for approvals would leave a job waiting, a scheduled task's chat closes soon after its run, and a
    /// command line session ends with its own work, so those don't qualify.</summary>
    internal static bool Adopt(string stateDirectory, string session, string prompt, string? permissionMode, string? entryPoint, DateTimeOffset now) {
        if (!IsHost(stateDirectory, session) && !AnyChat(stateDirectory)) return false;
        using var gate = Gate(stateDirectory);
        if (gate is null) return false;
        if (IsHost(stateDirectory, session)) {
            // Its next jobs would wait for approvals, so another chat may take them. Jobs it already runs stay with it.
            if (permissionMode != "bypassPermissions" && File.Exists(AdoptedFile(stateDirectory, session))) File.Delete(HostFile(stateDirectory));
            return false;
        }
        if (!AnyChat(stateDirectory)) return false;
        if (File.Exists(OffFile(stateDirectory, session))) {
            File.SetLastWriteTimeUtc(OffFile(stateDirectory, session), now.UtcDateTime);
            return false;
        }
        if (entryPoint != "claude-desktop" || permissionMode != "bypassPermissions" || !Reachable(stateDirectory, session) ||
            Typed(prompt).StartsWith("<scheduled-task ", StringComparison.Ordinal) || Alive(stateDirectory, Host(stateDirectory), now)) return false;
        File.WriteAllText(AdoptedFile(stateDirectory, session), "");
        SetHost(stateDirectory, session);
        return true;
    }

    /// <summary>The agent reaches a chat through its signal file, which the session start hook creates.</summary>
    private static bool Reachable(string stateDirectory, string session) =>
        LedgerInbox.WakeSignalPath(stateDirectory, session) is { } signal && File.Exists(signal);

    private static void SetHost(string stateDirectory, string session) {
        // Replaced in one step: a half-written file would look like no chat was chosen.
        var next = HostFile(stateDirectory) + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(next, session);
        File.Move(next, HostFile(stateDirectory), overwrite: true);
        Seen(stateDirectory, session);
    }

    /// <summary>Notes that a chat that runs jobs started a turn. An interrupted turn leaves it busy until the next one ends.</summary>
    internal static void TurnStarted(string stateDirectory, string session) {
        using var gate = Gate(stateDirectory);
        File.WriteAllText(BusyFile(stateDirectory, session), "");
    }

    /// <summary>Notes that the turn ended. The hook for that runs in the background, so a note newer than its start belongs to the next turn.</summary>
    internal static void TurnEnded(string stateDirectory, string session, DateTimeOffset hookStarted) {
        var busy = BusyFile(stateDirectory, session);
        if (!File.Exists(busy)) return;
        using var gate = Gate(stateDirectory);
        if (gate is not null && File.Exists(busy) && File.GetLastWriteTimeUtc(busy) <= hookStarted.UtcDateTime) File.Delete(busy);
    }

    /// <summary>Whether the chat is in the middle of a turn, so a waiting job starts only after it.</summary>
    public static bool Busy(string stateDirectory, string? session) => session is not null && File.Exists(BusyFile(stateDirectory, session));

    /// <summary>What the user typed. The app puts its own notes before the first message of a chat without a project folder.</summary>
    private static string Typed(string prompt) {
        const string open = "<system-reminder>", close = "</system-reminder>";
        prompt = prompt.Trim();
        while (prompt.StartsWith(open, StringComparison.Ordinal) && prompt.IndexOf(close, StringComparison.Ordinal) is > 0 and var end)
            prompt = prompt[(end + close.Length)..].Trim();
        return prompt;
    }

    /// <summary>Whether a turn should be started for jobs to start or stop. One offer covers everything there at that moment.</summary>
    internal static bool Offer(string stateDirectory, string session, DateTimeOffset now) {
        var pending = (IsHost(stateDirectory, session) ? Waiting(stateDirectory, now).Select(job => Path.Combine(job, PromptFile)) : [])
            .Concat(ToStop(stateDirectory, session, now).Select(job => Path.Combine(job, StopFile))).ToArray();
        if (pending.Length == 0) return false;
        var offered = OfferedFile(stateDirectory, session);
        var last = File.Exists(offered) ? File.GetLastWriteTimeUtc(offered) : DateTime.MinValue;
        if (now.UtcDateTime - last < (Busy(stateDirectory, session) ? OfferBusyAgainAfter : OfferAgainAfter) && pending.All(file => File.GetLastWriteTimeUtc(file) <= last)) return false;
        File.WriteAllText(offered, "");
        return true;
    }

    /// <summary>A background job shares its hosting chat's MCP identity until it returns an answer.</summary>
    public static bool SharesInbox(string stateDirectory, string session) => SharesInbox(stateDirectory, session, null);

    /// <summary>Check both the supplied address and the native host in one pass over current claims.</summary>
    public static bool SharesInbox(string stateDirectory, string? session, string? nativeSession, bool unidentifiedClaude = false) {
        foreach (var job in Jobs(stateDirectory, verifyOwner: true)) {
            string owner;
            try { owner = File.ReadAllText(Path.Combine(job, ClaimFile)).Trim(); }
            catch (FileNotFoundException) { continue; }
            // With a Claude launcher but no trusted session ID, any current job might share this inbox.
            if (owner.Length == 0 || !unidentifiedClaude && !StringComparer.OrdinalIgnoreCase.Equals(owner, session) &&
                !StringComparer.OrdinalIgnoreCase.Equals(owner, nativeSession)) continue;
            var answerFile = Path.Combine(job, AnswerFile);
            if (!File.Exists(answerFile)) return true;
            var answer = File.ReadAllText(answerFile);
            if (IsStopped(answer)) continue;
            var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(job, SchemaFile)))?.AsObject();
            if (schema is null || !Matches(answer, schema)) return true;
        }
        return false;
    }

    public static bool IsStopped(string answer) {
        try { using var json = JsonDocument.Parse(answer); return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("stopped", out var stopped) && stopped.ValueKind == JsonValueKind.True; }
        catch (JsonException) { return false; }
    }

    public static bool Matches(string answer, JsonObject schema) {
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

    private static IEnumerable<string> Jobs(string stateDirectory, bool verifyOwner = false) {
        // An unreadable job folder must block new follow-ups, but the hook can still deliver other inbox items.
        string[] Folders(string directory) {
            try { return Directory.GetDirectories(directory); }
            catch (DirectoryNotFoundException) { return []; }
            catch (UnauthorizedAccessException) when (!verifyOwner) { return []; }
        }
        return Folders(Root(stateDirectory)).SelectMany(Folders);
    }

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
            try { text = Instructions(job, AnyChat(stateDirectory)); }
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

    private static string Instructions(string job, bool anyChat) {
        var details = JsonNode.Parse(File.ReadAllText(Path.Combine(job, JobFile)))!.AsObject();
        string? Value(string name) => details[name]?.GetValue<string>();
        return "Ledger job. " + (anyChat ? "The user set up this machine so that an open Claude chat runs these jobs, and this is that chat"
                : "The user chose this chat to run these jobs by typing \"" + On + "\"") + ". Start one background subagent for it now " +
            "(general-purpose" + (Value("model") is { } model ? ", model " + model : "") + (Value("effort") is { } effort ? ", effort " + effort : "") +
            ") and don't do the work in this chat. Give the subagent exactly this prompt:\n\n" +
            "Read " + Path.Combine(job, PromptFile) + " and do that task. Work in " + Value("workspace") + " and leave other folders alone unless the task " +
            "names them. This job shares the host inbox. Return follow-ups in your answer instead of registering wakes or messages. Nobody can answer you while you work; if you need a decision, the answer format has a way to ask. As your last step, write " +
            "your final answer to " + Path.Combine(job, AnswerFile) + " as one JSON object that matches " + Path.Combine(job, SchemaFile) +
            ", then reply with just: done.\n\n" +
            "Say in one short line that it started, then answer anything else in this message and carry on with the user's own work. When the subagent finishes without writing that file, write it yourself from what it reported.";
    }
}
