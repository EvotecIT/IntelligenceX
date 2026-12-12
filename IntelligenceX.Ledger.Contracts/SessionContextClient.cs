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

    /// <summary>Only a separate operator enrollment beside the lease settings can enable this client.</summary>
    public static SessionContextClient? LoadAdjacent(string leasePath, LeaseClientSettings leases) {
        var file = new FileInfo(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(leasePath))!, "session-context.json"));
        if (!file.Exists) return null;
        if (file.Length > 65_536) throw new InvalidDataException("Session context settings exceed their bound.");
        using var document = JsonDocument.Parse(File.ReadAllText(file.FullName));
        var root = document.RootElement;
        string? Value(string key) => root.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
            Value("endpoint") != leases.Endpoint || !leases.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            leases.CertificateSha256 is null || !string.Equals(Value("certificateSha256"), leases.CertificateSha256, StringComparison.OrdinalIgnoreCase) ||
            Value("contextToken") is not { } token || token == leases.ReadToken || token == leases.WriteToken)
            throw new InvalidDataException("Session context requires a separate credential and the same pinned HTTPS origin.");

        // Do not inherit alternate routes. An interrupted read may already have reached the source machine.
        var settings = new LedgerClientSettings { Endpoint = leases.Endpoint, CertificateSha256 = leases.CertificateSha256, ReadToken = token };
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
