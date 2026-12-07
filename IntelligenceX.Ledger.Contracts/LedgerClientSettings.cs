using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Explicit local read credentials shared by CLI, MCP, tray and tile clients.</summary>
public sealed record LedgerClientSettings {
    public required string Endpoint { get; init; }
    public required string ReadToken { get; init; }
    public string? CertificateSha256 { get; init; }
    /// <summary>Up to two other HTTPS addresses of the same writer. Every connection must present the configured pin.</summary>
    public string[]? AlternateEndpoints { get; init; }
    /// <summary>What to do instead when the Ledger can't be reached, for example another route to the same agents. Clients
    /// return it with an unreachable result. At most <see cref="MaximumFallbackLength"/> characters.</summary>
    public string? Fallback { get; init; }

    /// <summary>The longest <see cref="Fallback"/> accepted.</summary>
    public const int MaximumFallbackLength = 2000;

    /// <summary>Loads a bounded machine-local file and validates its transport and credentials.</summary>
    public static LedgerClientSettings Load(string path) {
        if (new FileInfo(path).Length > 65_536) throw new InvalidDataException("Ledger client settings exceed their bound.");
        var settings = JsonSerializer.Deserialize<LedgerClientSettings>(File.ReadAllText(path), LedgerReadJson.Default.LedgerClientSettings)
            ?? throw new InvalidDataException("Ledger client settings are missing.");
        settings.Validate();
        return settings;
    }

    /// <summary>Permits HTTPS or loopback HTTP and rejects ambiguous endpoint components.</summary>
    public void Validate() {
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/" ||
            ReadToken is null || ReadToken.Length < 32 || ReadToken.Any(char.IsWhiteSpace) ||
            CertificateSha256 is not null && (CertificateSha256.Length != 64 || !CertificateSha256.All(Uri.IsHexDigit)) ||
            Fallback is not null && (Fallback.Length is 0 or > MaximumFallbackLength || Fallback.Any(c => char.IsControl(c) && c != '\n')))
            throw new InvalidDataException("Invalid Ledger read settings.");
        _ = AlternateRoutes(uri);
    }

    internal Uri[] AlternateRoutes(Uri primary) {
        if (AlternateEndpoints is null or { Length: 0 }) return [];
        if (AlternateEndpoints.Length > 2)
            throw new InvalidDataException("Invalid Ledger alternate endpoints.");
        if (primary.Scheme != "https" || CertificateSha256 is not { Length: 64 } || !CertificateSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Ledger alternate endpoints require HTTPS and one shared certificate pin.");
        var distinct = new HashSet<Uri> { primary };
        var routes = new List<Uri>(AlternateEndpoints.Length);
        foreach (var address in AlternateEndpoints) {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var route) || route.Scheme != "https" ||
                route.AbsolutePath != "/" || route.UserInfo.Length != 0 || route.Query.Length != 0 || route.Fragment.Length != 0 ||
                !distinct.Add(route))
                throw new InvalidDataException("Invalid or duplicate Ledger alternate endpoint.");
            routes.Add(route);
        }
        return routes.ToArray();
    }
}
