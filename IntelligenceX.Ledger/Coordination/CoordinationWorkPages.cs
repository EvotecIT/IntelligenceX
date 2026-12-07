using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

internal static class CoordinationWorkPages {
    private const int MaximumWorkBytes = 1024 * 1024;

    internal static CoordinationWorkPage Create(IEnumerable<CoordinationWork> ordered, int limit = 16) {
        var (items, truncated) = Select(ordered, limit, MaximumWorkBytes);
        return new(items, truncated && items.Length > 0 ? items[^1].Order : null);
    }

    internal static CoordinationSummary CompleteSummary(CoordinationSummary envelope, IEnumerable<CoordinationWork> ordered, int limit) {
        var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, LedgerJson.Options).Length;
        var (items, truncated) = Select(ordered, Math.Max(0, limit),
            Math.Min(MaximumWorkBytes, LedgerJson.MaximumResponseBytes - envelopeBytes));
        return envelope with { Items = items, Truncated = truncated };
    }

    private static (CoordinationWork[] Items, bool Truncated) Select(IEnumerable<CoordinationWork> ordered, int limit, int maximumBytes) {
        var items = new List<CoordinationWork>();
        var bytes = 0;
        foreach (var work in ordered) {
            if (items.Count == limit) return (items.ToArray(), true);
            // Count one byte per item for JSON array delimiters beyond the empty envelope.
            var size = JsonSerializer.SerializeToUtf8Bytes(work, LedgerJson.Options).Length + 1;
            if (bytes + size > maximumBytes) return (items.ToArray(), true);
            items.Add(work);
            bytes += size;
        }
        return (items.ToArray(), false);
    }
}
