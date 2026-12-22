using System.Globalization;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Names and identities shared by the sources.</summary>
internal static class Providers {
    public static string Name(string provider) =>
        UsageTelemetryProviderCatalog.ResolveDisplayTitle(provider) is { Length: > 0 } name ? name : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(provider);

    public static string SessionKey(string provider, string sessionId) => provider.ToLowerInvariant() + ":" + sessionId.ToLowerInvariant();

    /// <summary>The last part of a repository or folder path. A generated folder, named by a long hex id, is no project.</summary>
    public static string? Leaf(string? path) {
        var leaf = path?.TrimEnd('/', '\\').Split('/', '\\')[^1];
        return string.IsNullOrWhiteSpace(leaf) || leaf.Length >= 16 && leaf.All(char.IsAsciiHexDigit) ? null : leaf;
    }
}
