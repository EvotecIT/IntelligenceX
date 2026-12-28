using IntelligenceX.Desktop.Model;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Puts the Ledger's own state and its sign-in facts into words.</summary>
internal static class LedgerFacts {
    private const int ChangesListed = 8;

    public static LedgerDesk Describe(LedgerHealth health, AuthStateView? auth, GitHubBudgetView? budget, string? thisMachine, DateTimeOffset now) {
        var good = health.Status == "ok";
        var detail = new[] {
            health.StartedAtUtc is { } started ? "up " + Wording.Elapsed(started, now) : null,
            health.Commit is { Length: >= 7 } commit ? "build " + commit[..7] : null
        };
        var core = budget?.Windows.FirstOrDefault(window => window.Resource == "core" && window.Limit > 0);
        var low = core is not null && core.Remaining < core.Limit / 10;
        return new(!good ? MachineHealth.Bad : low ? MachineHealth.Warn : MachineHealth.Good, good ? "Working" : "Can't reach its database") {
            Detail = string.Join(" · ", detail.OfType<string>()),
            Problem = low ? "Only " + core!.Remaining.ToString("N0") + " GitHub requests are left until " + Wording.When(core.ResetAtUtc, now) + "." : null,
            SignIns = (auth?.Machines ?? []).OrderByDescending(machine => machine.Machine == thisMachine).ThenBy(machine => machine.Machine, StringComparer.OrdinalIgnoreCase)
                .SelectMany(machine => new[] { "github", "codex", "claude" }.Select(provider => SignIn(machine, provider, now)).OfType<SignInItem>()).ToArray(),
            Changes = (auth?.Changes ?? []).OrderByDescending(change => change.AtUtc).Select(Change).OfType<LedgerChange>().Take(ChangesListed).ToArray()
        };
    }

    private static SignInItem? SignIn(AuthMachine machine, string provider, DateTimeOffset now) {
        var fact = machine.Providers.FirstOrDefault(item => item.Provider == provider);
        var agent = machine.SignIn.FirstOrDefault(item => item.Provider == provider);
        // The Claude app can work through jobs without the CLI, and says itself how it is.
        var app = provider == "claude" ? machine.ClaudeApp : null;
        if (app is null && (fact is null && agent is null || fact?.State == "not-installed")) return null;
        var facts = fact?.Facts ?? [];
        var (state, health) = (fact?.State, agent) switch {
            (_, { Reason: "refresh-failed" }) => ("sign-in needs a look", MachineHealth.Warn),
            ("signed-out", _) or (_, { Reason: "signed-out" }) => ("signed out", MachineHealth.Bad),
            // "Required" only means the agent can't work now. A limit or a closed chat is no missing sign-in.
            (_, { Reason: "usage-limit" }) => ("at its limit", MachineHealth.Warn),
            (_, { Reason: "app-chat-closed" }) => ("chat closed", MachineHealth.Warn),
            (_, { Required: true }) => ("needs a new sign-in", MachineHealth.Bad),
            ("signed-in", _) or (null, { Reason: not "unknown" }) => ("signed in", MachineHealth.Good),
            _ => ("can't tell", MachineHealth.Warn)
        };
        // The app's own sign-in answers for Claude where the Ledger works through the app.
        if (app is not null) (state, health) = app == "ready" ? ("app ready", MachineHealth.Good) : app == "waiting" ? ("waiting for a chat", MachineHealth.Warn) : ("chat closed", MachineHealth.Warn);
        var detail = new List<string>();
        if (app is null && fact is not null && machine.Reporter != "healthy") { detail.Add("last checked " + Wording.Ago(fact.CheckedAtUtc, now)); health = Worse(health); }
        if (facts.GetValueOrDefault("account") is { Length: > 0 } account) detail.Add(account);
        if (facts.GetValueOrDefault("version") is { Length: > 0 } version) detail.Add(version);
        if (facts.GetValueOrDefault("env-override") is { Length: > 0 } token) { detail.Add(token.Split(' ')[0] + " overrides the sign-in"); health = Worse(health); }
        if (facts.GetValueOrDefault("versions") is { Length: > 0 } versions) { detail.Add(versions.Split(',').Length + " versions installed"); health = Worse(health); }
        if (machine.Blocked?.FirstOrDefault(queue => queue.Provider == provider) is { } blocked) {
            detail.Insert(0, Wording.Count(blocked.Count, "job") + " waiting for " + Wording.Elapsed(blocked.OldestUtc, now));
            health = MachineHealth.Bad;
        }
        return new(machine.Machine, Providers.Name(provider), state, health) { Detail = detail.Count == 0 ? null : string.Join(" · ", detail) };
    }

    private static MachineHealth Worse(MachineHealth health) => health == MachineHealth.Good ? MachineHealth.Warn : health;

    /// <summary>A change worth reading about, or null for a detail such as a file time that goes with one.</summary>
    private static LedgerChange? Change(AuthChange change) {
        var name = Providers.Name(change.Provider);
        var (text, health) = change.Field switch {
            "state" => change.After switch {
                "signed-in" => (name + (change.Before == "signed-out" ? " signed in again" : " signed in"), MachineHealth.Good),
                "signed-out" => (name + " signed out", MachineHealth.Bad),
                "not-installed" => (name + " was removed", MachineHealth.Warn), _ => (name + " can't be checked", MachineHealth.Warn)
            },
            "account" => (name + " now uses " + (change.After ?? "no account"), MachineHealth.Warn),
            "scopes" => (name + Scopes(change.Before, change.After), MachineHealth.Warn),
            "token-source" => (name + " takes its token from " + (change.After ?? "nowhere"), MachineHealth.Warn),
            "env-override" => change.After is { } set ? (name + " token set in " + set, MachineHealth.Warn) : (name + " token variable removed", MachineHealth.Good),
            "versions" => change.After is { } many ? (name + " versions installed: " + many, MachineHealth.Warn) : (name + " is down to one version", MachineHealth.Good),
            "version" => (name + " updated to " + change.After, MachineHealth.Good),
            "credentials" => change.After == "none" ? (name + " sign-in file removed", MachineHealth.Bad) : (name + " sign-in file is back", MachineHealth.Good),
            "credential-store" => (name + " keeps its sign-in in " + (change.After ?? "the default store"), MachineHealth.Warn),
            "check" when change.After == "token-unreadable" => (name + " sign-in couldn't be read", MachineHealth.Warn),
            _ => ((string?)null, MachineHealth.Good)
        };
        return text is null ? null : new(change.AtUtc, change.Machine, text.Replace("; ", ", ", StringComparison.Ordinal), health);
    }

    private static string Scopes(string? before, string? after) {
        static string[] Set(string? value) => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var (lost, gained) = (Set(before).Except(Set(after)).ToArray(), Set(after).Except(Set(before)).ToArray());
        var parts = new[] { lost.Length > 0 ? " lost " + string.Join(", ", lost) : null, gained.Length > 0 ? " gained " + string.Join(", ", gained) : null }.OfType<string>().ToArray();
        return parts.Length == 0 ? " permissions changed" : string.Join(" and", parts);
    }
}
