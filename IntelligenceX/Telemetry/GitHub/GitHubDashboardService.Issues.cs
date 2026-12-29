using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.GitHub;

public sealed partial class GitHubDashboardService {
    /// <summary>Opens an issue and returns its number.</summary>
    internal async Task<int> CreateIssueAsync(string repository, string title, string body, string[] labels, CancellationToken token) {
        using var request = JsonRequest(HttpMethod.Post, "/repos/" + repository + "/issues", new { title, body, labels });
        using var document = await GetJsonAsync(request, token).ConfigureAwait(false);
        return document.RootElement.GetProperty("number").GetInt32();
    }

    /// <summary>Adds a comment to an issue.</summary>
    internal async Task CommentOnIssueAsync(string repository, int number, string body, CancellationToken token) {
        using var request = JsonRequest(HttpMethod.Post, "/repos/" + repository + "/issues/" + number + "/comments", new { body });
        (await GetJsonAsync(request, token).ConfigureAwait(false)).Dispose();
    }

    /// <summary>The open issue with this label whose body contains the marker, other than the excluded one. Reads up to
    /// ten pages of 100; a lookup past that throws rather than reporting the marker absent.</summary>
    internal async Task<int?> FindIssueAsync(string repository, string label, string marker, int? excluded, CancellationToken token) {
        for (var page = 1; page <= 10; page++) {
            using var document = await GetJsonAsync("/repos/" + repository + "/issues?state=open&per_page=100&page=" + page + "&labels=" +
                System.Uri.EscapeDataString(label), token).ConfigureAwait(false);
            var count = 0;
            foreach (var item in document.RootElement.EnumerateArray()) {
                count++;
                var number = item.GetProperty("number").GetInt32();
                if (number != excluded && item.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String &&
                    body.GetString()!.IndexOf(marker, System.StringComparison.Ordinal) >= 0) return number;
            }
            if (count < 100) return null;
        }
        throw new System.InvalidOperationException("Too many open issues to check for an existing one.");
    }

    /// <summary>Open returns null. A close event can name the commit that closed the issue.</summary>
    internal async Task<(System.DateTimeOffset At, string? Commit)?> IssueClosureAsync(string repository, int number, CancellationToken token) {
        using var document = await GetJsonAsync("/repos/" + repository + "/issues/" + number, token).ConfigureAwait(false);
        var state = document.RootElement.GetProperty("state").GetString();
        if (state == "open") return null;
        if (state != "closed" || !document.RootElement.GetProperty("closed_at").TryGetDateTimeOffset(out var at))
            throw new JsonException("Unknown issue state.");
        // Closure is authoritative even when the optional history is inaccessible or spans more than one page.
        try {
            using var events = await GetJsonAsync("/repos/" + repository + "/issues/" + number + "/events?per_page=100", token)
                .ConfigureAwait(false);
            foreach (var entry in events.RootElement.EnumerateArray()) {
                if (entry.TryGetProperty("event", out var kind) && kind.GetString() == "closed" &&
                    entry.TryGetProperty("created_at", out var time) && time.TryGetDateTimeOffset(out var stamp) && stamp == at &&
                    entry.TryGetProperty("commit_id", out var sha) && sha.GetString() is { Length: 40 } commit &&
                    System.Linq.Enumerable.All(commit, System.Uri.IsHexDigit)) return (at, commit);
            }
        } catch (System.Exception e) when (e is HttpRequestException or JsonException or System.InvalidOperationException) { }
        catch (System.OperationCanceledException) when (!token.IsCancellationRequested) { }
        return (at, null);
    }

    private static HttpRequestMessage JsonRequest(HttpMethod method, string path, object value) => new(method, path) {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
