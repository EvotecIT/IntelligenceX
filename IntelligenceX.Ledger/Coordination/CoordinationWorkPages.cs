using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

internal static class CoordinationWorkPages {
    // Leave room under the read client's 2 MiB response limit for the page envelope and summary metadata.
    private const int MaximumWorkBytes = 1024 * 1024;

    internal static CoordinationWorkPage Create(IEnumerable<CoordinationWork> ordered, int limit = 16) {
        var items = new List<CoordinationWork>();
        var bytes = 0;
        foreach (var work in ordered) {
            if (items.Count == limit) return new(items.ToArray(), items[^1].Order);
            var size = JsonSerializer.SerializeToUtf8Bytes(work, LedgerJson.Options).Length;
            if (items.Count > 0 && bytes + size > MaximumWorkBytes)
                return new(items.ToArray(), items[^1].Order);
            items.Add(work);
            bytes += size;
        }
        return new(items.ToArray(), null);
    }
}
