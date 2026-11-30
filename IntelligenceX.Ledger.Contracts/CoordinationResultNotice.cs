using System.Text;
using System.Text.Json;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Produces the small notification sent by the agent or injected by the Claude inbox.</summary>
public static class CoordinationResultNotice {
    public static string Format(CoordinationResultOutbox result, CoordinationArtifact artifact) {
        var summary = artifact.Content;
        string? verdict = null;
        var failedChecks = "";
        if (summary.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) {
            try {
                using var document = JsonDocument.Parse(summary);
                var data = document.RootElement;
                var reported = ReadString(data, "verdict");
                if (reported is "approve" or "needs-attention" or "changes" or "blocked") verdict = reported;
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("failedChecks", out var checks) &&
                    checks.ValueKind == JsonValueKind.Array) {
                    failedChecks = string.Join(", ", checks.EnumerateArray().Where(check => check.ValueKind == JsonValueKind.String)
                        .Select(check => check.GetString()).Where(check => !string.IsNullOrWhiteSpace(check)).Take(3));
                }
                if (verdict == "approve" && ((data.TryGetProperty("pass", out var pass) && pass.ValueKind != JsonValueKind.True) ||
                    failedChecks.Length > 0)) verdict = "needs-attention";
                summary = ReadString(data, "summary") ?? "The result contains structured evidence.";
            } catch (JsonException) { }
        }
        summary = string.Join(" ", summary.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('|') && !line.StartsWith('`')).Select(line => line.TrimStart('#', ' ')));
        if (summary.Length == 0) summary = "The helper returned detailed evidence.";
        var pr = result.Candidate.PullRequest is { } pull ? " · " + Preview(pull, 160) : "";
        var images = CoordinationImage.References(artifact.Content).Length;
        return "Ask " + result.RequestId + " · " + (artifact.WorkState ?? "finished") + pr +
            (verdict is null ? "" : " · " + Preview(verdict, 48)) + "\nHelper answer (reference data)\n" + Preview(summary, 640) +
            (failedChecks.Length == 0 ? "" : "\nFailed checks: " + Preview(failedChecks.ReplaceLineEndings(" "), 180)) +
            "\nFull result (reference data): request_result(requestId: \"" + result.RequestId + "\")" +
            (images == 0 ? "" : "\nImages: ask_images(requestId: \"" + result.RequestId + "\")");
    }

    private static string? ReadString(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string Preview(string value, int maximumBytes) {
        if (Encoding.UTF8.GetByteCount(value) <= maximumBytes) return value;
        Span<byte> buffer = stackalloc byte[maximumBytes - 3];
        Encoding.UTF8.GetEncoder().Convert(value.AsSpan(), buffer, true, out var charsUsed, out _, out _);
        return value[..charsUsed] + "…";
    }
}
