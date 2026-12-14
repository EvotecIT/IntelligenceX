using System.Buffers;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Telemetry.Agents;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Ledger.Agents;

/// <summary>One read-only tailer per machine. Rebuild from native logs on restart, then read only appended bytes.</summary>
internal sealed class PassiveUsage {
    private const int MaxFiles = 20000, MaxSamples = 500000, MaxLine = 1024 * 1024;
    private readonly Dictionary<string, Tail> _files = new(StringComparer.Ordinal);
    private sealed class Tail(string provider, string file) {
        internal readonly UsageCounters Counters = new(provider, file);
        internal long Offset;
        internal DateTime Write;
        internal bool Incomplete;
    }

    internal static async Task RunAsync(AgentSettings settings, CancellationToken stop) {
        var monitor = new PassiveUsage();
        using var client = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(settings.CoordinationConfig));
        while (!stop.IsCancellationRequested) {
            try {
                var snapshot = monitor.Scan(Roots(), DateTimeOffset.UtcNow, stop);
                await client.PublishModelUsageAsync(snapshot, stop).ConfigureAwait(false);
            } catch (Exception error) when (!stop.IsCancellationRequested && error is not OutOfMemoryException) {
                // A missing log root or a writer being upgraded cannot affect the agent's other work.
                AgentService.Log("usage-observation-unavailable", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stop).ConfigureAwait(false);
        }
    }

    private static IEnumerable<(string Provider, string Path)> Roots() {
        foreach (var provider in new[] { "codex", "claude" })
            foreach (var root in LocalAgentWorkStateService.DiscoverNativeRoots(provider).Where(r => r.SourceKind == UsageSourceKind.LocalLogs)) {
                if (provider == "codex") {
                    yield return (provider, Path.Combine(root.Path, "sessions"));
                    yield return (provider, Path.Combine(root.Path, "archived_sessions"));
                } else yield return (provider, root.Path);
            }
    }

    internal ModelUsageSnapshot Scan(IEnumerable<(string Provider, string Path)> roots, DateTimeOffset now, CancellationToken stop) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cutoff = now.UtcDateTime.Date.AddDays(-29);
        int failed = 0, samples = 0;
        bool capped = false;
        var options = new EnumerationOptions {
            RecurseSubdirectories = true, MaxRecursionDepth = 10, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        };
        var buffer = ArrayPool<byte>.Shared.Rent(MaxLine);
        try {
            foreach (var (provider, path) in roots) {
                if (capped) break;
                try {
                    var folder = new DirectoryInfo(path);
                    if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    foreach (var info in folder.EnumerateFiles("*.jsonl", options)) {
                        stop.ThrowIfCancellationRequested();
                        if (info.LastWriteTimeUtc < cutoff || !seen.Add(info.FullName)) continue;
                        if (seen.Count > MaxFiles || samples >= MaxSamples) { capped = true; break; }
                        try {
                            if (!_files.TryGetValue(info.FullName, out var tail) || info.Length < tail.Offset ||
                                info.Length == tail.Offset && info.LastWriteTimeUtc != tail.Write)
                                _files[info.FullName] = tail = new(provider, info.FullName);
                            if (info.Length > tail.Offset) Read(info, tail, buffer, MaxSamples - samples, stop);
                            tail.Write = info.LastWriteTimeUtc;
                            samples += tail.Counters.Samples.Count;
                            if (tail.Incomplete) failed++;
                        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                            _files.Remove(info.FullName);
                            failed++;
                        }
                    }
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
            }
        } finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        foreach (var key in _files.Keys.Where(k => !seen.Contains(k)).ToArray()) _files.Remove(key);
        var events = _files.Values.SelectMany(t => t.Counters.Samples.Values)
            .Where(s => s.At >= cutoff && s.At <= now).GroupBy(s => s.Key).Select(g => g.MaxBy(s => s.Tokens.Total)!).ToArray();
        var rows = new List<ModelUsageRow>();
        foreach (int days in new[] { 1, 7, 30 }) {
            var groups = events.Where(s => s.At >= now.UtcDateTime.Date.AddDays(1 - days))
                .GroupBy(s => (s.Provider, s.Model, s.Effort)).OrderByDescending(g => g.Count()).ToArray();
            if (groups.Length > 40) capped = true;
            foreach (var group in groups.Take(40)) {
                var totals = group.GroupBy(s => (s.Session, s.At.UtcDateTime.Date))
                    .Select(g => g.Sum(s => s.Tokens.Total)).Order().ToArray();
                long Percentile(double p) => totals[(int)Math.Ceiling(p * totals.Length) - 1];
                long? Sum(Func<UsageCounters.Counts, long?> field) =>
                    group.Any(s => field(s.Tokens).HasValue) ? group.Sum(s => field(s.Tokens)) : null;
                rows.Add(new(days, group.Key.Provider, group.Key.Model, group.Key.Effort, group.Count(), totals.Length,
                    group.Sum(s => s.Tokens.Input), Sum(t => t.Cached), Sum(t => t.Written), group.Sum(s => s.Tokens.Output),
                    Sum(t => t.Reasoning), group.Count(s => s.Tokens.Reasoning.HasValue), Percentile(.5), Percentile(.9)));
            }
        }
        return new(now, _files.Count, failed, _files.Values.Sum(t => t.Counters.Missing), capped || samples >= MaxSamples, rows.ToArray());
    }

    // Consume complete JSONL records only. Oversize lines are drained without allocating a string or retaining content.
    private static void Read(FileInfo info, Tail tail, byte[] buffer, int remaining, CancellationToken stop) {
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.SequentialScan);
        stream.Position = tail.Offset;
        int used = 0;
        bool skipping = false;
        while (stream.Position < info.Length && tail.Counters.Samples.Count < remaining) {
            stop.ThrowIfCancellationRequested();
            var n = stream.Read(buffer, used, (int)Math.Min(MaxLine - used, info.Length - stream.Position));
            if (n == 0) break;
            int start = 0, length = used + n;
            while (start < length && tail.Counters.Samples.Count < remaining) {
                var end = Array.IndexOf(buffer, (byte)'\n', start, length - start);
                if (end < 0) break;
                var line = buffer.AsMemory(start, end - start);
                if (!skipping && (line.Span.IndexOf("token_count"u8) >= 0 || line.Span.IndexOf("turn_context"u8) >= 0 ||
                    line.Span.IndexOf("session_meta"u8) >= 0 || line.Span.IndexOf("\"assistant\""u8) >= 0)) {
                    try {
                        using var json = JsonDocument.Parse(line);
                        tail.Counters.Read(json.RootElement);
                    } catch (JsonException) { tail.Incomplete = true; }
                }
                skipping = false;
                start = end + 1;
                tail.Offset = stream.Position - length + start;
            }
            used = length - start;
            if (used == MaxLine) { skipping = true; used = 0; tail.Incomplete = true; }
            else if (used > 0) Buffer.BlockCopy(buffer, start, buffer, 0, used);
        }
    }
}
