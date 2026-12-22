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
        var sources = new List<IDeskSource> { new LocalAgentsSource(name ?? Environment.MachineName, OpenCache(paths)) };
        if (settings.ReadProviderLimits && settings.LimitProviders.Length > 0) sources.Add(new ProviderLimitsSource(new ProviderLimitSnapshotService(), settings.LimitProviders));
        if (OpenLedger(settings.LedgerConfig ?? LedgerLocalFiles.ClientConfig(ledger)) is { } client) sources.Add(new LedgerSource(client, name));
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

    private static LedgerReadClient? OpenLedger(string config) {
        if (!File.Exists(config)) return null;
        try { return new LedgerReadClient(LedgerClientSettings.Load(config)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) {
            DeskLog.Write("Ledger settings not usable: " + error.Message);
            return null;
        }
    }
}
