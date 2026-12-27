using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.GitHub;

internal sealed record GitHubActionRun(long Id, string Name, int Attempt, string Branch, string Sha, string Event,
    string Status, string? Conclusion, DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Updated) {
    internal long? WorkflowId { get; init; }
}

internal sealed record GitHubStepTiming(int Number, string Name, string Status, string? Conclusion,
    DateTimeOffset? Started, DateTimeOffset? Completed);

internal sealed record GitHubJobTiming(long Id, string Name, int? Attempt, string Status, string? Conclusion,
    DateTimeOffset? Created, DateTimeOffset? Started, DateTimeOffset? Completed, GitHubStepTiming[]? Steps, int Omitted);

internal sealed record GitHubActionsPage<T>(int Total, int Page, int? Next, T[] Items, bool Truncated);

public sealed partial class GitHubDashboardService {
    private static DateTimeOffset? ActionTime(JsonElement value, string name) =>
        value.TryGetProperty(name, out var time) && time.ValueKind == JsonValueKind.String &&
        time.TryGetDateTimeOffset(out var observed) ? observed : null;

    private static GitHubJobTiming JobTiming(JsonElement job) {
        const int maxSteps = 100;
        var hasSteps = job.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array;
        var timings = hasSteps ? steps.EnumerateArray().Take(maxSteps).Select(step => new GitHubStepTiming(
            step.GetProperty("number").GetInt32(), ActionName(step), ReadString(step, "status"),
            NormalizeOptional(ReadString(step, "conclusion")), ActionTime(step, "started_at"), ActionTime(step, "completed_at"))).ToArray() : null;
        return new(job.GetProperty("id").GetInt64(), ActionName(job),
            job.TryGetProperty("run_attempt", out var attempt) && attempt.ValueKind == JsonValueKind.Number ? attempt.GetInt32() : null,
            ReadString(job, "status"), NormalizeOptional(ReadString(job, "conclusion")), ActionTime(job, "created_at"),
            ActionTime(job, "started_at"), ActionTime(job, "completed_at"), timings, hasSteps ? Math.Max(0, steps.GetArrayLength() - maxSteps) : 0);
    }

    private static string ActionName(JsonElement row) {
        var name = ReadString(row, "name");
        return name.Length <= 256 ? name : name.Substring(0, char.IsHighSurrogate(name[254]) ? 254 : 255) + "\u2026";
    }

    internal Task<GitHubActionsPage<GitHubActionRun>> FetchRunsAsync(string repository, int page, string? branch,
        string? sha, string? status, string? trigger, CancellationToken token, long? workflow = null) {
        var filters = new Dictionary<string, string?> { ["branch"] = branch, ["head_sha"] = sha, ["status"] = status, ["event"] = trigger };
        var query = string.Concat(filters.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => "&" + p.Key + "=" + Uri.EscapeDataString(p.Value!)));
        if (workflow <= 0) throw new ArgumentOutOfRangeException(nameof(workflow));
        var path = ActionsRepositoryPath(repository) + (workflow.HasValue ? "/workflows/" + workflow.Value.ToString(CultureInfo.InvariantCulture) : "");
        return ActionPageAsync(path + "/runs", "workflow_runs", page, 25, query, ParseActionRun, token, filteredRuns: query.Length > 0);
    }

    private static GitHubActionRun ParseActionRun(JsonElement row) =>
        new(row.GetProperty("id").GetInt64(), ActionName(row), row.GetProperty("run_attempt").GetInt32(),
            ReadString(row, "head_branch"), ReadString(row, "head_sha"), ReadString(row, "event"), ReadString(row, "status"),
            NormalizeOptional(ReadString(row, "conclusion")), ActionTime(row, "created_at"), ActionTime(row, "run_started_at"),
            ActionTime(row, "updated_at")) {
                WorkflowId = row.TryGetProperty("workflow_id", out var workflow) ? workflow.GetInt64() : null
            };

    internal async Task<GitHubActionRun> FetchRunAsync(string repository, long run, int? attempt, CancellationToken token) {
        if (run <= 0 || attempt <= 0) throw new ArgumentOutOfRangeException(nameof(run));
        var path = ActionsRepositoryPath(repository) + "/runs/" + run.ToString(CultureInfo.InvariantCulture) +
            (attempt.HasValue ? "/attempts/" + attempt.Value.ToString(CultureInfo.InvariantCulture) : "");
        using var response = await _http.GetAsync(path, token).ConfigureAwait(false);
        if (await ActionsAccessUnavailableAsync(response).ConfigureAwait(false)) throw new GitHubActionsAccessException();
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var row = ParseActionRun(document.RootElement);
        if (row.Id != run || row.Attempt <= 0 || attempt.HasValue && row.Attempt != attempt)
            throw new InvalidOperationException("GitHub returned a different run or attempt.");
        return row;
    }

    internal Task<GitHubActionsPage<GitHubJobTiming>> FetchRunJobsAsync(string repository, long run, int? attempt, int page,
        CancellationToken token) {
        if (run <= 0 || attempt <= 0) throw new ArgumentOutOfRangeException(nameof(run));
        var path = ActionsRepositoryPath(repository) + "/runs/" + run.ToString(CultureInfo.InvariantCulture) +
            (attempt.HasValue ? "/attempts/" + attempt.Value.ToString(CultureInfo.InvariantCulture) : "") + "/jobs";
        return ActionPageAsync(path, "jobs", page, 8, attempt.HasValue ? "" : "&filter=latest", row => {
            var job = JobTiming(row);
            if (row.GetProperty("run_id").GetInt64() != run || attempt.HasValue && job.Attempt.HasValue && job.Attempt != attempt)
                throw new InvalidOperationException("GitHub returned a different run or attempt.");
            return job;
        }, token);
    }

    private async Task<GitHubActionsPage<T>> ActionPageAsync<T>(string path, string field, int page, int size, string query,
        Func<JsonElement, T> parse, CancellationToken token, bool filteredRuns = false) {
        if (page is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(page));
        using var response = await _http.GetAsync(path + "?per_page=" + size.ToString(CultureInfo.InvariantCulture) +
            "&page=" + page.ToString(CultureInfo.InvariantCulture) + query, token).ConfigureAwait(false);
        if (await ActionsAccessUnavailableAsync(response).ConfigureAwait(false)) throw new GitHubActionsAccessException();
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var root = document.RootElement;
        var total = root.GetProperty("total_count").GetInt32();
        var rows = root.GetProperty(field);
        if (rows.GetArrayLength() > size || total < 0) throw new InvalidOperationException("Invalid Actions page.");
        var items = rows.EnumerateArray().Select(parse).ToArray();
        // Filtered workflow searches expose at most 1,000 results. A full last page cannot prove completeness.
        const int searchLimit = 1000;
        var capped = filteredRuns && total >= searchLimit;
        var more = response.Headers.Contains("Link") ? AgentHasNext(response) :
            items.Length == size && page * size < total && (!filteredRuns || page * size < searchLimit);
        return new(total, page, page < 10000 && more ? page + 1 : null, items, capped || page == 10000 && more);
    }
}
