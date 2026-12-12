using System.Net.Http.Json;
using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Separate operator transport for bounded, on-demand excerpts. Never sends a reader or lease token.</summary>
public sealed class SessionContextClient : IDisposable {
    private readonly HttpClient _client;

    private SessionContextClient(LedgerClientSettings settings) {
        _client = LedgerReadClient.Create(settings, TimeSpan.FromSeconds(25), pooled: false, checkCertificateLifetime: true);
        _client.MaxResponseContentBufferSize = 1_048_576;
    }

    /// <summary>Checks an operator enrollment beside a lease-enabled MCP configuration.</summary>
    public static SessionContextClient? LoadAdjacent(string path, LeaseClientSettings leases) =>
        LoadAdjacent(path, new LedgerClientSettings {
            Endpoint = leases.Endpoint, CertificateSha256 = leases.CertificateSha256, ReadToken = leases.ReadToken
        }, leases.WriteToken);

    /// <summary>Context access does not require granting lease write access.</summary>
    public static SessionContextClient? LoadAdjacent(string path, LedgerClientSettings reader, string? writeToken = null) {
        var file = new FileInfo(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "session-context.json"));
        if (!file.Exists) return null;
        if (file.Length > 65_536) throw new InvalidDataException("Session context settings exceed their bound.");
        using var document = JsonDocument.Parse(File.ReadAllText(file.FullName));
        var root = document.RootElement;
        string? Value(string key) => root.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
            Value("endpoint") != reader.Endpoint || !reader.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            reader.CertificateSha256 is null || !string.Equals(Value("certificateSha256"), reader.CertificateSha256, StringComparison.OrdinalIgnoreCase) ||
            Value("contextToken") is not { } token || token == reader.ReadToken || token == writeToken)
            throw new InvalidDataException("Session context requires a separate credential and the same pinned HTTPS origin.");

        // Do not inherit alternate routes. An interrupted read may already have reached the source machine.
        var settings = new LedgerClientSettings { Endpoint = reader.Endpoint, CertificateSha256 = reader.CertificateSha256, ReadToken = token };
        settings.Validate();
        return new SessionContextClient(settings);
    }

    /// <summary>Requests one exact session. The deadline covers the response body as well as connection setup.</summary>
    public async Task<SessionContextResult> ReadAsync(SessionContextQuery query, CancellationToken token = default) {
        if (!query.Valid()) throw new ArgumentException("Invalid session context selector.", nameof(query));
        using var response = await _client.PostAsJsonAsync("api/ledger/v1/session-context", query,
            LedgerReadJson.Default.SessionContextQuery, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(LedgerReadJson.Default.SessionContextResult, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Empty session context response.");
    }

    public void Dispose() => _client.Dispose();
}
