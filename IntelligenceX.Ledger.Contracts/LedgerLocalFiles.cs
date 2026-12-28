using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Where the Ledger installers put this machine's settings, for the apps that read them.</summary>
public static class LedgerLocalFiles {
    /// <summary>%LOCALAPPDATA%\IntelligenceX\Ledger on Windows and ~/.local/share/intelligencex-ledger elsewhere.</summary>
    public static string DefaultDirectory() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntelligenceX", "Ledger")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "intelligencex-ledger");

    /// <summary>The read settings an app uses unless told otherwise.</summary>
    public static string ClientConfig(string directory) => Path.Combine(directory, "client.json");

    /// <summary>The settings of a display on which a person answers; there only when this computer was set up as one.</summary>
    public static string OwnerConfig(string directory) => Path.Combine(directory, "owner.json");

    /// <summary>This machine's Ledger name, from the reporter's settings beside the read settings; null when none is installed.</summary>
    public static string? MachineId(string directory) {
        foreach (var name in new[] { "reporter.json", "mac-reporter.json", "agent.json" }) {
            var path = Path.Combine(directory, name);
            try {
                if (!File.Exists(path) || new FileInfo(path).Length > 65_536) continue;
                using var json = JsonDocument.Parse(File.ReadAllText(path));
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("machineId", out var id) && id.ValueKind == JsonValueKind.String) return id.GetString();
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return null;
    }
}
