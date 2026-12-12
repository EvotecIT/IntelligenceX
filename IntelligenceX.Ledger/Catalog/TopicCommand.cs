using System.Net.Http.Json;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Catalog;

internal static class TopicCommand {
    internal const string Usage = "topic-update <topic.json> --config <topic-client.json>";
    private sealed record Credentials(string Endpoint, string TopicToken, string? CertificateSha256);

    internal static async Task<int> RunAsync(string[] args) {
        try {
            if (args is not [var file, "--config", var config]) { Console.Error.WriteLine(Usage); return 2; }
            var key = Load<Credentials>(config);
            var input = Load<TopicUpdate>(file);
            var settings = new LedgerClientSettings {
                Endpoint = key.Endpoint, ReadToken = key.TopicToken, CertificateSha256 = key.CertificateSha256
            };
            settings.Validate();
            if (!new Uri(key.Endpoint).IsLoopback && string.IsNullOrEmpty(key.CertificateSha256))
                throw new InvalidDataException("A remote writer requires a pinned certificate.");
            using var client = LedgerReadClient.Create(settings, TimeSpan.FromSeconds(20), pooled: false);
            using var response = await client.PostAsJsonAsync("api/ledger/v1/topics", input, LedgerJson.Options);
            if (!response.IsSuccessStatusCode) {
                Console.Error.WriteLine($"Checkpoint refused ({(int)response.StatusCode}). Read the current topic before retrying.");
                return 1;
            }
            Console.WriteLine(await response.Content.ReadAsStringAsync());
            return 0;
        } catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or
            OperationCanceledException or JsonException or UnauthorizedAccessException or ArgumentException) {
            Console.Error.WriteLine($"Checkpoint not confirmed ({e.GetType().Name}). Read the current topic before retrying.");
            return 1;
        }
    }

    private static T Load<T>(string file) where T : class {
        if (new FileInfo(file).Length > 65536) throw new InvalidDataException();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(file), LedgerJson.Options) ?? throw new InvalidDataException();
    }
}
