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
        if (OpenLedger(settings.LedgerConfig ?? LedgerLocalFiles.ClientConfig(ledger)) is { } client)
            sources.Add(new LedgerSource(client, name, OpenOwner(LedgerLocalFiles.OwnerConfig(ledger)), LocalActions.Instance));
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

    private static LedgerReadClient? OpenLedger(string config) => Open(config, file => new LedgerReadClient(LedgerClientSettings.Load(file)));

    /// <summary>Reading a Ledger doesn't include answering its questions. That takes the person's own credential, which is
    /// there only when this PC was set up for it.</summary>
    private static LedgerReadClient? OpenOwner(string config) => Open(config, file => LedgerReadClient.ForOwner(LedgerOwnerSettings.Load(file)));

    private static LedgerReadClient? Open(string config, Func<string, LedgerReadClient> open) {
        if (!File.Exists(config)) return null;
        try { return open(config); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) {
            DeskLog.Write("Ledger settings not usable: " + error.Message);
            return null;
        }
    }
}
