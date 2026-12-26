using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Stateless, per-section change detection. A cursor only suppresses identical visible data.</summary>
internal static class ProjectBrief {
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static object Render(string project, CoordinationSummary summary, string? since,
        object? knowledge = null, object? activity = null) {
        var sections = new Dictionary<string, object> {
            ["queue"] = new { summary.Counts, summary.Truncated, summary.PolicyRevision, route = summary.Route ?? "ledger", summary.LocalStatus },
            ["machines"] = summary.Machines.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => new {
                m.Id, m.Fresh, m.Capacity.Enabled, agents = m.Used.AgentSlots, slots = m.Capacity.AgentSlots,
                builds = m.Used.BuildSlots, buildSlots = m.Capacity.BuildSlots, m.Used.Exclusive
            }).ToArray(),
            ["items"] = summary.Items.Select(w => new {
                w.Request.Id, w.State, w.Machine, w.Provider, w.Generation, w.Route,
                blocker = w.Blocker?.Code, next = Next(w)
            }).ToArray()
        };
        if (knowledge is not null) sections["knowledge"] = knowledge;
        if (activity is not null) sections["activity"] = activity;
        return Delta(project, sections, since, summary.AsOfUtc);
    }

    internal static object Delta(string project, Dictionary<string, object> sections, string? since, DateTimeOffset asOf) {
        var previous = since is { Length: <= 256 } ? since.Split('.') : [];
        var revisions = new List<string>();
        var output = new Dictionary<string, object>();
        foreach (var (name, value) in sections) {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { project, name, value }, Json);
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 12));
            if (previous.Length != sections.Count || previous[revisions.Count] != fingerprint)
                output[name] = JsonSerializer.SerializeToElement(value, Json);
            revisions.Add(fingerprint);
        }
        if (output.Count == 0) return new { unchanged = true };
        output["revision"] = string.Join('.', revisions);
        output["asOfUtc"] = asOf;
        return output;
    }

    private static string Next(CoordinationWork work) {
        if (work.State == "question") return "inspect-question";
        if (work.Blocker is { } blocker) return blocker.Recovery;
        if (work.State is "succeeded" or "failed" or "cancelled")
            return work.Stages?.ContainsKey("accepted") == true ? "check-cleanup" : "inspect-result";
        return "wait";
    }
}
