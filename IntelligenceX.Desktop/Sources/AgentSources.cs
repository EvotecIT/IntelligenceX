using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Limits;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Where the coding agents use case reads from: this PC always, a Ledger and provider limits when set up.</summary>
internal static class AgentSources {
    public static IReadOnlyList<IDeskSource> Create(DeskSettings settings, DeskPaths paths) {
        var ledger = LedgerLocalFiles.DefaultDirectory();
        // With a Ledger this PC goes by its Ledger name, so both sources describe one machine.
        var name = LedgerLocalFiles.MachineId(ledger);
        var cache = OpenCache(paths);
        var usage = new UsageTelemetrySnapshotService(cache);
        var sources = new List<IDeskSource> {
            new LocalAgentsSource(name ?? Environment.MachineName, cache, LocalActions.Instance),
            new UsageSource((progress, token) => usage.ScanAsync(token, progress), Path.Combine(paths.Directory, "usage.json")),
            new GitHubSource(Path.Combine(paths.Directory, "github.json"), GitHubReader.ConnectAsync, LocalActions.Instance)
        };
        if (settings.ReadProviderLimits && settings.LimitProviders.Length > 0) sources.Add(new ProviderLimitsSource(new ProviderLimitSnapshotService(), settings.LimitProviders));
        if (Load(settings.LedgerConfig ?? LedgerLocalFiles.ClientConfig(ledger), LedgerClientSettings.Load) is { } connection)
            sources.Add(new LedgerSource(new LedgerReadClient(connection), name, OpenOwner(LedgerLocalFiles.OwnerConfig(ledger), connection), LocalActions.Instance));
        return sources;
    }

    /// <summary>Remembers what was already read, so a restart doesn't parse gigabytes of logs again. Optional.</summary>
    private static IRawArtifactStore? OpenCache(DeskPaths paths) {
        try {
            Directory.CreateDirectory(paths.Directory);
            return new SqliteRawArtifactStore(paths.WorkCache);
        } catch (Exception error) {
            DeskLog.Write("Work cache not available: " + error.Message);
            return null;
        }
    }

    /// <summary>Reading a Ledger doesn't include answering its questions. That takes the person's own credential, which is
    /// there only when this PC was set up for it, and it counts only for the Ledger that asked.</summary>
    internal static LedgerReadClient? OpenOwner(string config, LedgerClientSettings reader) {
        if (Load(config, LedgerOwnerSettings.Load) is not { } owner) return null;
        // An answer carries the person's credential, so it trusts no more servers than reading does.
        if (SameLedger(owner, reader)) return LedgerReadClient.ForOwner(Pinned(owner, reader));
        DeskLog.Write("Answers are off: the sign-in for answering belongs to another Ledger than the one shown.");
        return null;
    }

    internal static LedgerOwnerSettings Pinned(LedgerOwnerSettings owner, LedgerClientSettings reader) => owner with { CertificateSha256 = owner.CertificateSha256 ?? reader.CertificateSha256 };

    private static bool SameLedger(LedgerOwnerSettings owner, LedgerClientSettings reader) =>
        (reader.AlternateEndpoints ?? []).Prepend(reader.Endpoint).Any(endpoint => new Uri(endpoint) == new Uri(owner.Endpoint)) &&
        (owner.CertificateSha256 is null || reader.CertificateSha256 is null || owner.CertificateSha256.Equals(reader.CertificateSha256, StringComparison.OrdinalIgnoreCase));

    private static T? Load<T>(string config, Func<string, T> load) where T : class {
        if (!File.Exists(config)) return null;
        try { return load(config); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) {
            DeskLog.Write("Ledger settings not usable: " + error.Message);
            return null;
        }
    }
}
