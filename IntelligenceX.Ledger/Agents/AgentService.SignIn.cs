using System.Diagnostics;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Whether a provider's CLI on this machine can be used right now, and how its user signs in.</summary>
internal sealed record ProviderSignIn(string Provider, bool Ready, string Reason, DateTimeOffset SinceUtc, long RecoveryRevision);

internal sealed partial class AgentService {
    private readonly Dictionary<string, ProviderSignIn> _signIn = new(StringComparer.Ordinal);
    private object _signInGate => _codexRefresh.Gate;
    private readonly Dictionary<string, DateTimeOffset> _signInCheckedAt = new(StringComparer.Ordinal);

    /// <summary>Consecutive signed-out status checks per provider; one alone is not enough to ask for sign-in.</summary>
    private readonly Dictionary<string, int> _signedOutChecks = new(StringComparer.Ordinal);
    private const int SignedOutConfirmations = 2;
    private long _codexProbeRevision;

    /// <summary>The one-step sign-in for a provider, as its user would type it.</summary>
    internal static string SignInCommand(string provider) => provider == "claude" ? "claude auth login" : "codex login";

    private bool Ready(string provider) {
        lock (_signInGate) return !_signIn.TryGetValue(provider, out var state) || state.Ready;
    }

    /// <summary>A confirmed stored sign-in can admit a new authorized helper while the prior runtime failure stays visible.</summary>
    internal bool CanCreateHelper(string provider) {
        lock (_signInGate) {
            var state = _signIn.GetValueOrDefault(provider);
            if (provider == "codex") {
                if (_codexRefresh.SinceUtc is not null)
                    return _codexRefresh.ProbeConfirmed && state?.Reason != "usage-limit";
                if ((state?.RecoveryRevision ?? 0) < _codexRefresh.RecoveryRevision)
                    return true;
            }
            // The first negative probe is still awaiting confirmation. Do not spend a grant on it.
            return state is { Ready: true, Reason: not "unknown" };
        }
    }

    /// <summary>The user chose a chat for Claude jobs, and it has been closed.</summary>
    internal const string AppChatClosed = "app-chat-closed";
    private DateTimeOffset _appChatPingAt = DateTimeOffset.MinValue;
    private bool _appChatChosen;

    /// <summary>While a chat runs the Claude jobs, Claude is ready when that chat is open; the CLI's sign-in doesn't matter.</summary>
    internal void CheckAppChat(DateTimeOffset now) {
        if (ClaudeAppJobs.Host(_settings.HookState) is not { } host) {
            if (!_appChatChosen) return;
            // The app's sign-in says nothing about the CLI, which runs the jobs again: not ready until its own check passes.
            _appChatChosen = false;
            Observe("claude", false, "signed-out");
            lock (_signInGate) _signInCheckedAt.Remove("claude");
            return;
        }
        _appChatChosen = true;
        if (now - ClaudeAppJobs.LastSeen(_settings.HookState, host) > ClaudeAppJobs.PingAfter && now - _appChatPingAt > TimeSpan.FromMinutes(1)) {
            _appChatPingAt = now;
            ClaudeAppRunner.Ping(_settings.HookState, host);
        }
        var open = ClaudeAppJobs.Alive(_settings.HookState, host, now);
        Observe("claude", open, open ? "app-chat" : AppChatClosed);
    }

    // A closed Claude chat or a second negative check must not force a healthy Codex CLI to start every minute.
    internal bool TryScheduleProbe(string provider, DateTimeOffset now) {
        lock (_signInGate) {
            var state = _signIn.GetValueOrDefault(provider);
            var waiting = (provider == "codex" && _codexRefresh.SinceUtc is not null) ||
                state is { Ready: false } or { Reason: "unknown" } || _signedOutChecks.GetValueOrDefault(provider) > 0;
            if (now - _signInCheckedAt.GetValueOrDefault(provider) < TimeSpan.FromMinutes(waiting ? 1 : 5)) return false;
            _signInCheckedAt[provider] = now;
            return true;
        }
    }

    private async Task CheckSignInAsync(string provider, CancellationToken stop) {
        if (provider == "claude") {
            if (ClaudeAppJobs.Host(_settings.HookState) is null && TryScheduleProbe(provider, DateTimeOffset.UtcNow) &&
                await ClaudeStatusAsync(stop).ConfigureAwait(false) is { } claude &&
                ClaudeAppJobs.Host(_settings.HookState) is null) ObserveCheck(provider, claude);
            return;
        }
        long revision;
        lock (_signInGate) {
            _codexRefresh.PersistPending();
            if (!TryScheduleProbe(provider, DateTimeOffset.UtcNow)) return;
            revision = _codexRefresh.Revision;
        }
        if (await CodexStatusAsync(stop).ConfigureAwait(false) is { } codex) ObserveCheck(provider, codex, revision);
    }

    /// <summary>Applies a status check. A check that timed out or failed is inconclusive and never changes whether the
    /// provider is usable. A signed-out answer counts only when the next check agrees. An inconclusive check, or a
    /// signed-out answer still waiting for its confirmation, keeps the state already known, so one slow or failed check
    /// on a busy machine publishes nothing and the sign-in state doesn't flap; "unknown" is shown only while no check
    /// has given an answer yet. The decision and the state change share one lock, so a send failure recorded meanwhile
    /// is never overwritten.</summary>
    internal void ObserveCheck(string provider, string result, long? codexRevision = null) {
        ProviderSignIn? changed;
        lock (_signInGate) {
            if (provider == "codex") {
                if (codexRevision is { } checkedRevision && checkedRevision != _codexRefresh.Revision) return;
                // Confirmations from before a shared incident or recovery no longer apply.
                if (_codexProbeRevision != _codexRefresh.Revision) {
                    _codexProbeRevision = _codexRefresh.Revision;
                    _signedOutChecks.Remove(provider);
                }
                if (_codexRefresh.SinceUtc is not null) {
                    if (result != "unknown") _codexRefresh.ProbeConfirmed = result == "signed-in";
                    if (result == "signed-in") Apply(provider, true, "status");
                    return;
                }
            }
            var signedOut = result is "signed-out" or "expired";
            var count = signedOut ? _signedOutChecks[provider] = _signedOutChecks.GetValueOrDefault(provider) + 1 : 0;
            if (!signedOut) _signedOutChecks.Remove(provider);
            if (signedOut && count < SignedOutConfirmations || result == "unknown") {
                if (_signIn.ContainsKey(provider)) return;
                result = "unknown";
            }
            changed = result switch {
                "signed-in" => Apply(provider, true, "status"),
                "unknown" => Apply(provider, true, "unknown"),
                _ => Apply(provider, false, result)
            };
        }
        Changed(changed);
    }

    // Use the owning Codex turn error, rather than a shell command's output or a generic 401.
    internal bool ObserveCodexRefreshFailure(TurnOutcome outcome) {
        if (!outcome.RefreshFailed) return false;
        lock (_signInGate) _codexRefresh.Failed();
        Log("sign-in-required", "codex refresh-failed");
        return true;
    }

    /// <summary>Records a provider's state and publishes it when it changes; a newly required sign-in prompts the user.
    /// "unknown" allows existing session delivery without offering new helpers or prompting.</summary>
    internal void Observe(string provider, bool ready, string reason) {
        ProviderSignIn? changed;
        lock (_signInGate) {
            changed = Apply(provider, ready, reason);
        }
        Changed(changed);
    }

    internal void ObserveCodexTurnSuccess(long startRevision) {
        ProviderSignIn? changed;
        lock (_signInGate) {
            if (startRevision != _codexRefresh.Revision) return;
            changed = Apply("codex", true, "turn");
            _codexRefresh.Recovered();
        }
        Changed(changed);
    }

    /// <summary>The state change itself; callers hold <see cref="_signInGate"/>.</summary>
    private ProviderSignIn? Apply(string provider, bool ready, string reason) {
        var prior = _signIn.GetValueOrDefault(provider);
        // A send or turn that worked is proof of sign-in, so earlier signed-out checks no longer count towards a prompt.
        if (ready && reason is not ("status" or "unknown")) _signedOutChecks.Remove(provider);
        // A status check can't see a usage limit, so it doesn't clear one; a successful turn does. Nothing else tries
        // Claude, so after the policy's interval a signed-in Claude may be tried again by the next helper.
        if (prior is { Ready: false, Reason: "usage-limit" } && ready && reason is "status" or "unknown" &&
            (provider != "claude" || reason != "status" || DateTimeOffset.UtcNow - prior.SinceUtc < TimeSpan.FromMinutes(_policy.UsageLimitProbeMinutes))) return null;
        var shown = !ready ? reason : reason == "unknown" ? "unknown" : "signed-in";
        var recoveryRevision = provider == "codex" ? _codexRefresh.RecoveryRevision : 0;
        if (prior is not null && prior.Ready == ready && prior.Reason == shown && prior.RecoveryRevision == recoveryRevision) return null;
        var changed = _signIn[provider] = new(provider, ready, shown, DateTimeOffset.UtcNow, recoveryRevision);
        // Inside the lock, so the publisher sees states in the order they changed.
        if (provider != "codex" || _codexRefresh.SinceUtc is null) Publish(changed);
        return changed;
    }

    private void Changed(ProviderSignIn? changed) {
        if (changed is null) return;
        Log(!changed.Ready ? "sign-in-required" : changed.Reason == "unknown" ? "sign-in-unknown" : "sign-in-ok",
            changed.Provider + " " + changed.Reason);
        // A usage cap can clear on its own, and the user may already have addressed a
        // refresh incident. Reserve sign-in dialogs for actual signed-out or expired states.
        bool runtimeIncident;
        lock (_signInGate) runtimeIncident = changed.Provider == "codex" && _codexRefresh.SinceUtc is not null;
        // Claude's CLI sign-in is shown in the status only: the app is signed in separately, and its chat can run the jobs.
        if (changed.Provider == "codex" && !changed.Ready && !runtimeIncident && changed.Reason is "signed-out" or "expired" && OperatingSystem.IsMacOS()) {
            var prompt = SignInPrompt ?? PromptSignInAsync;
            Start("prompt:" + changed.Provider, () => prompt(changed.Provider, _life));
        }
    }

    /// <summary>Replaces the macOS sign-in notification and dialog; tests pass a no-op so no real dialog opens.</summary>
    internal Func<string, CancellationToken, Task>? SignInPrompt { get; init; }

    private void Publish(ProviderSignIn state) {
        try {
            _publishSignIn(new SignInFact(state.Provider, !state.Ready, state.Reason,
                state.Reason == AppChatClosed ? "Open the Claude chat that runs Ledger jobs" : SignInCommand(state.Provider), state.SinceUtc,
                DateTimeOffset.UtcNow));
        } catch (Exception error) when (error is IOException or InvalidOperationException) {
            Log("sign-in-unpublished", state.Provider + " " + error.Message);
        }
    }

    /// <summary>`claude auth status --json`. Null when the Claude CLI isn't installed here.</summary>
    private async Task<string?> ClaudeStatusAsync(CancellationToken stop) {
        var run = await RunAsync(_settings.ClaudeExecutable, ["auth", "status", "--json"], stop).ConfigureAwait(false);
        return run.Missing ? null : Inconclusive("claude", run.Code, ClaudeStatus(run.Code, run.Output, DateTimeOffset.UtcNow));
    }

    /// <summary>Logs why a status check gave no answer, so the cause shows up without a sign-in state change.</summary>
    private static string Inconclusive(string provider, int? code, string result) {
        if (result == "unknown") Log("sign-in-check-inconclusive", provider + (code is null ? " timed out" : " exit " + code));
        return result;
    }

    /// <summary>"signed-in", "signed-out", "expired", or "unknown" when the check timed out or its answer can't be read.</summary>
    internal static string ClaudeStatus(int? code, string output, DateTimeOffset now) {
        if (code is null) return "unknown";
        try {
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("loggedIn", out var loggedIn) ||
                loggedIn.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return code == 0 ? "signed-in" : "unknown";
            if (loggedIn.ValueKind == JsonValueKind.False) return "signed-out";
            if (root.TryGetProperty("loginExpiresAt", out var expires) && expires.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(expires.GetString(), out var at) && at <= now) return "expired";
            return "signed-in";
        } catch (JsonException) {
            return code == 0 ? "signed-in" : "unknown";
        }
    }

    /// <summary>`codex login status`. Null when Codex isn't installed here.</summary>
    private async Task<string?> CodexStatusAsync(CancellationToken stop) {
        var run = await RunAsync(CodexCli.Resolve(_settings.CodexExecutable), ["login", "status"], stop).ConfigureAwait(false);
        return run.Missing ? null : Inconclusive("codex", run.Code, CodexStatus(run.Code));
    }

    /// <summary>Exit code 0 is signed in and any other finished exit signed out; a check that didn't finish is "unknown".</summary>
    internal static string CodexStatus(int? code) => code switch { null => "unknown", 0 => "signed-in", _ => "signed-out" };

    internal static async Task CheckRemoteQueueCliAsync(string executable, CancellationToken token) {
        var help = await RunAsync(executable, ["queue", "--help"], token).ConfigureAwait(false);
        var options = help.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (help.Code != 0 || !options.Contains("--remote") || !options.Contains("--resume"))
            throw new IOException("A shared Codex server requires a CLI with queue --remote and --resume.");
    }

    /// <summary>Runs a CLI for at most 30 seconds. Code is null when it didn't finish in time; Missing when it isn't installed.</summary>
    private static async Task<(int? Code, string Output, bool Missing)> RunAsync(string executable, string[] arguments, CancellationToken stop) {
        try {
            var start = new ProcessStartInfo(executable) {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return (null, "", true);
            process.StandardInput.Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var end = deadline.Token.Register(() => Stop(process));
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            var output = await process.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            _ = await error.ConfigureAwait(false);
            return (process.ExitCode, output, false);
        } catch (System.ComponentModel.Win32Exception) {
            return (null, "", true);
        } catch (OperationCanceledException) when (!stop.IsCancellationRequested) {
            return (null, "", false);
        }
    }

    /// <summary>On a Mac, asks the signed-in user to sign in: a notification, then a dialog whose "Sign in" button opens
    /// Terminal running the provider's login command. AppleScript notifications can't carry an action of their own, so
    /// the dialog is the one-tap route. It gives up after an hour and isn't shown again until the state changes.</summary>
    private async Task PromptSignInAsync(string provider, CancellationToken stop) {
        var executable = CodexCli.Resolve(_settings.CodexExecutable);
        var script = Path.Combine(_settings.StateDirectory, "sign-in-" + provider + ".command");
        LocalFiles.WriteAtomic(script, "#!/bin/zsh -l\n'" + executable.Replace("'", "'\\''") + "' login\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var message = "Codex on " + _machineId + " needs sign-in before the agent service can use it.";
        await RunAsync("/usr/bin/osascript", ["-e", "display notification \"" + message + "\" with title \"IntelligenceX Ledger\""], stop).ConfigureAwait(false);
        var (code, output) = await RunDialogAsync(message, stop).ConfigureAwait(false);
        if (code == 0 && output.Contains("Sign in", StringComparison.Ordinal))
            await RunAsync("/usr/bin/open", ["-a", "Terminal", script], stop).ConfigureAwait(false);
    }

    /// <summary>Ends a child process that outlived its wait (or the service), with anything it started.</summary>
    internal static void Stop(Process process) {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }

    private static async Task<(int? Code, string Output)> RunDialogAsync(string message, CancellationToken stop) {
        using var hour = CancellationTokenSource.CreateLinkedTokenSource(stop);
        hour.CancelAfter(TimeSpan.FromMinutes(61));
        var start = new ProcessStartInfo("/usr/bin/osascript") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("display dialog \"" + message + "\" buttons {\"Later\", \"Sign in\"} default button \"Sign in\" " +
            "with title \"IntelligenceX Ledger\" giving up after 3600");
        try {
            using var process = Process.Start(start);
            if (process is null) return (null, "");
            using var end = hour.Token.Register(() => Stop(process));
            var output = await process.StandardOutput.ReadToEndAsync(hour.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(hour.Token).ConfigureAwait(false);
            return (process.ExitCode, output);
        } catch (Exception error) when (error is System.ComponentModel.Win32Exception or OperationCanceledException) {
            return (null, "");
        }
    }
}
