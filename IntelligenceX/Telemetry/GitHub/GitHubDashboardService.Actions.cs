using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.GitHub;

internal sealed record GitHubActionsJob(long RunId, string Name, string Status, string? RunnerName,
    string[] Labels, DateTimeOffset ObservedAtUtc, GitHubJobTiming Timing);

internal sealed record GitHubRunnerInventory(string State, DateTimeOffset ObservedAtUtc,
    int? OnlineBusy = null, int? OnlineIdle = null, int? Offline = null, int? Unknown = null);

/// <summary>The signed-in identity can't see the repository (GitHub reports that like one that doesn't exist) or lacks a
/// permission the read needs.</summary>
internal sealed class GitHubRepositoryAccessException(string message) : InvalidOperationException(message);

internal sealed class GitHubActionsAccessException() : HttpRequestException("GitHub Actions access is unavailable.");

public sealed partial class GitHubDashboardService {
    internal async Task<GitHubActionsJob> FetchActionsJobAsync(string repository, long jobId, CancellationToken token) {
        var path = ActionsRepositoryPath(repository);
        using var response = await _http.GetAsync(path + "/jobs/" + jobId.ToString(CultureInfo.InvariantCulture), token).ConfigureAwait(false);
        if (await ActionsAccessUnavailableAsync(response).ConfigureAwait(false)) throw new GitHubActionsAccessException();
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var job = document.RootElement;
        if (job.GetProperty("id").GetInt64() != jobId) throw new InvalidOperationException("GitHub returned a different job.");
        var labels = ActionsLabels(job.GetProperty("labels"));
        return new(job.GetProperty("run_id").GetInt64(), ReadString(job, "name"), ReadString(job, "status"),
            NormalizeOptional(ReadString(job, "runner_name")), labels, DateTimeOffset.UtcNow, JobTiming(job));
    }

    /// <summary>Counts label matches in one inventory. Runner groups and workflow eligibility are outside this read.</summary>
    internal async Task<GitHubRunnerInventory> FetchRunnerInventoryAsync(string repository, string[] labels,
        bool organization, CancellationToken token) {
        var (owner, _) = SplitRepositoryNameWithOwner(repository);
        var path = organization ? "/orgs/" + Uri.EscapeDataString(owner) + "/actions/runners"
            : ActionsRepositoryPath(repository) + "/runners";
        var seen = new HashSet<long>();
        var busy = 0;
        var idle = 0;
        var offline = 0;
        var unknown = 0;
        try {
            for (var page = 1; page <= 5; page++) {
                using var response = await _http.GetAsync(path + "?per_page=100&page=" + page.ToString(CultureInfo.InvariantCulture), token)
                    .ConfigureAwait(false);
                if (await ActionsAccessUnavailableAsync(response).ConfigureAwait(false))
                    return new("access-unavailable", DateTimeOffset.UtcNow);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                var root = document.RootElement;
                var total = root.GetProperty("total_count").GetInt32();
                var runners = root.GetProperty("runners");
                foreach (var runner in runners.EnumerateArray()) {
                    if (!seen.Add(runner.GetProperty("id").GetInt64()))
                        return new("inventory-changed", DateTimeOffset.UtcNow);
                    var advertised = ActionsLabels(runner.GetProperty("labels"), objects: true);
                    if (labels.Except(advertised, StringComparer.OrdinalIgnoreCase).Any()) continue;
                    switch (ReadString(runner, "status")) {
                        case "online":
                            if (!runner.TryGetProperty("busy", out var value)) unknown++;
                            else if (value.ValueKind == JsonValueKind.True) busy++;
                            else if (value.ValueKind == JsonValueKind.False) idle++;
                            else unknown++;
                            break;
                        case "offline": offline++; break;
                        default: unknown++; break;
                    }
                }
                if (seen.Count == total) return new("observed", DateTimeOffset.UtcNow, busy, idle, offline, unknown);
                if (seen.Count > total || runners.GetArrayLength() < 100) return new("inventory-changed", DateTimeOffset.UtcNow);
            }
            return new("page-limit", DateTimeOffset.UtcNow);
        } catch (HttpRequestException) {
            return new("read-failed", DateTimeOffset.UtcNow);
        } catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) {
            return new("invalid-response", DateTimeOffset.UtcNow);
        }
    }

    private static async Task<bool> ActionsAccessUnavailableAsync(HttpResponseMessage response) {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound) return true;
        if (response.StatusCode != HttpStatusCode.Forbidden || response.Headers.RetryAfter is not null ||
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")) return false;

        // A secondary limit can leave primary quota available and omit Retry-After.
        if (response.Content is not { } content) return true;
        var body = await content.ReadAsStringAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)) return true;
        try {
            using var error = JsonDocument.Parse(body);
            return ReadString(error.RootElement, "message").IndexOf("secondary rate limit", StringComparison.OrdinalIgnoreCase) < 0;
        } catch (JsonException) {
            return true;
        }
    }

    private static string[] ActionsLabels(JsonElement labels, bool objects = false) => labels.EnumerateArray()
        .Select(label => objects ? ReadString(label, "name") : label.GetString() ?? string.Empty)
        .Select(label => label.Length is > 0 and <= 256 ? label : throw new InvalidOperationException("Invalid GitHub Actions label."))
        .ToArray();

    private static string ActionsRepositoryPath(string repository) {
        var (owner, name) = SplitRepositoryNameWithOwner(repository);
        return "/repos/" + Uri.EscapeDataString(owner) + "/" + Uri.EscapeDataString(name) + "/actions";
    }
}
