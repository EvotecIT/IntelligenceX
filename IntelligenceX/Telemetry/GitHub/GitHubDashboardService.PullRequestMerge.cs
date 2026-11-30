using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.GitHub;

public sealed partial class GitHubDashboardService {
    private const HttpStatusCode UnprocessableMergeRequest = (HttpStatusCode)422;

    internal async Task<(string State, string? Commit)> MergePullRequestAtHeadAsync(string repository, int number, string expectedHead,
        string method, CancellationToken token) {
        var (owner, name) = SplitRepositoryNameWithOwner(repository);
        var path = "/repos/" + Uri.EscapeDataString(owner) + "/" + Uri.EscapeDataString(name) + "/pulls/" + number + "/merge";
        using var request = new HttpRequestMessage(HttpMethod.Put, path) {
            Content = new StringContent(JsonSerializer.Serialize(new { sha = expectedHead, merge_method = method }), Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict or UnprocessableMergeRequest)
            return ("rejected", null);
        if (!response.IsSuccessStatusCode) return ("uncertain", null);
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var body = data.RootElement;
        if (!TryGetProperty(body, "merged", out var merged)) return ("uncertain", null);
        if (merged.ValueKind == JsonValueKind.False) return ("rejected", null);
        var commit = ReadString(body, "sha");
        return merged.ValueKind == JsonValueKind.True && commit.Length == 40 ? ("merged", commit) : ("uncertain", null);
    }
}
