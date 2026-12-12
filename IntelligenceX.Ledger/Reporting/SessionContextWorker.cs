using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>Optional local source. This lane never writes excerpts to the normal reporter spool.</summary>
internal static class SessionContextWorker {
    private sealed record Source(string Machine, string Endpoint, string CertificateSha256, string SourceToken);

    internal static async Task RunAsync(string configPath, ReporterSettings settings, CancellationToken stop) {
        try {
            var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "session-context-source.json");
            if (!File.Exists(path)) return;
            var source = JsonSerializer.Deserialize<Source>(await File.ReadAllTextAsync(path, stop), LedgerJson.Options);
            if (source == null || !string.Equals(source.Machine, settings.MachineId, StringComparison.Ordinal) ||
                !SessionContextQuery.ValidMachine(source.Machine) ||
                source.Endpoint != settings.Endpoint || new Uri(source.Endpoint).Scheme != "https" ||
                source.CertificateSha256 is not { Length: 64 } || !source.CertificateSha256.All(char.IsAsciiHexDigit) ||
                !source.CertificateSha256.Equals(settings.CertificateSha256, StringComparison.OrdinalIgnoreCase) ||
                source.SourceToken is not { Length: >= 32 } || source.SourceToken == settings.Token ||
                source.SourceToken.Any(char.IsWhiteSpace)) throw new InvalidDataException();
            using var client = LocalReporter.CreateClient(settings with { Token = source.SourceToken, AlternateEndpoints = null });
            client.Timeout = TimeSpan.FromSeconds(35);
            client.MaxResponseContentBufferSize = 16384;
            while (!stop.IsCancellationRequested) {
                try {
                    await ReceiveAsync(client, source.Machine, stop);
                } catch (Exception ex) when (ex is not OutOfMemoryException && !stop.IsCancellationRequested) {
                    // A timed-out job is discarded. Never replay a previous result into another request.
                    await Task.Delay(TimeSpan.FromSeconds(5), stop);
                }
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
        } catch (Exception ex) when (ex is not OutOfMemoryException) {
            Console.Error.WriteLine("Session context reporting disabled. Check the source enrollment.");
        }
    }

    private static async Task ReceiveAsync(HttpClient client, string machine, CancellationToken stop) {
        var prefix = "api/ledger/v1/session-context/" + machine;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var response = await client.PostAsync(prefix + "/take", null, stop);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent) {
            // Another source process can win the assignment. Avoid polling a busy slot.
            var delay = TimeSpan.FromSeconds(1) - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, stop);
            return;
        }
        var job = await response.Content.ReadFromJsonAsync<SessionContextJob>(LedgerJson.Options, stop);
        if (job?.Query == null || !job.Query.Valid() || job.Query.Machine != machine || job.Id == Guid.Empty)
            throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        SessionContextResult result;
        try {
            result = await SessionContextSource.ReadAsync(job.Query, deadline.Token);
        } catch (Exception ex) when (ex is not OutOfMemoryException && !stop.IsCancellationRequested) {
            result = new("unavailable", []);
        }
        using var sent = await client.PostAsJsonAsync(prefix + "/reply", new SessionContextReply(job.Id, result), LedgerJson.Options, stop);
        sent.EnsureSuccessStatusCode();
    }
}
