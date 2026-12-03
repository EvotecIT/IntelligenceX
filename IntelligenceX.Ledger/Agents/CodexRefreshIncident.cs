using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>The outstanding native Codex refresh error, shared by the central and local agents on one host.
/// Admission probes and other runtime states never replace this evidence.</summary>
internal sealed class CodexRefreshIncident {
    private readonly string _file;
    private readonly Action<SignInFact> _publish;
    private bool _savePending;
    public object Gate { get; } = new();
    public DateTimeOffset? SinceUtc { get; private set; }
    public long RecoveryRevision { get; private set; }
    public long Revision { get; private set; }
    public bool ProbeConfirmed { get; set; }

    public CodexRefreshIncident(string directory, Action<SignInFact> publish) {
        _file = Path.Combine(directory, "codex-refresh-incident.json");
        _publish = publish;
        try {
            if (LocalFiles.ReadShared(_file) is { } stored)
                SinceUtc = JsonSerializer.Deserialize<DateTimeOffset?>(stored);
        } catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) {
            AgentService.Log("sign-in-incident-read-failed", error.GetType().Name);
        }
        if (SinceUtc is { } since) Report(true, since);
    }

    // Mutations run under Gate, with the agents' sign-in observations.
    public void Failed() {
        Revision++;
        ProbeConfirmed = false;
        if (SinceUtc is not null) return;
        SinceUtc = DateTimeOffset.UtcNow;
        _savePending = true;
        PersistPending();
        Report(true, SinceUtc.Value);
    }

    public void Recovered() {
        if (SinceUtc is null) return;
        Revision++;
        SinceUtc = null;
        ProbeConfirmed = false;
        _savePending = true;
        PersistPending();
        RecoveryRevision = Revision;
        Report(false, DateTimeOffset.UtcNow);
    }

    // Called with Gate held. Retry the latest value, including a cleared incident.
    public void PersistPending() {
        if (!_savePending) return;
        try {
            LocalFiles.WriteAtomic(_file, JsonSerializer.Serialize(SinceUtc));
            _savePending = false;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            AgentService.Log("sign-in-incident-write-failed", error.GetType().Name);
        }
    }

    private void Report(bool required, DateTimeOffset since) {
        try {
            _publish(new("codex", required, required ? "refresh-failed" : "signed-in", AgentService.SignInCommand("codex"),
                since, DateTimeOffset.UtcNow));
        } catch (Exception error) when (error is IOException or InvalidOperationException) {
            AgentService.Log("sign-in-incident-unpublished", error.GetType().Name);
        }
    }
}
