using System.Text.Json;
using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Usage;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Tokens and cost by day and model, from the providers' own logs on this PC. The first read can take long; its
/// result is kept in a small file, so the next start shows it at once.</summary>
internal sealed class UsageSource(Func<IProgress<UsageTelemetryScanProgress>, CancellationToken, Task<UsageTelemetrySnapshot>> scan, string file, TimeProvider? time = null) : IDeskSource {
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    /// <summary>Days kept, which is also the longest range the page offers.</summary>
    public const int Days = 90;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        var known = Load();
        void Report(UsageHistory history) => report(new() { Usage = history });
        Report(known with { Reading = "Reading the logs on this PC" });
        while (true) {
            try {
                var before = known;
                var snapshot = await scan(new Steps(text => Report(before with { Reading = text }), _time), token).ConfigureAwait(false);
                known = Combine(known, snapshot, _time.GetUtcNow());
                Save(known);
            } catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) {
                DeskLog.Write("Usage not read: " + error.Message);
                known = known with { Problem = "The logs couldn't be read." + (known.ReadAtUtc is null ? " IntelligenceX tries again in a few minutes." : " The last known usage is shown.") };
            }
            Report(known);
            await Task.Delay(Every, _time, token).ConfigureAwait(false);
        }
    }

    /// <summary>Adds the events up by local day. Days before a provider's first log keep what was known, because logs get
    /// deleted or can't be read, and a read of only the newest logs never makes a day smaller.</summary>
    internal static UsageHistory Combine(UsageHistory known, UsageTelemetrySnapshot snapshot, DateTimeOffset now) {
        var first = DateOnly.FromDateTime(now.ToLocalTime().DateTime).AddDays(1 - Days);
        var slices = snapshot.RawEvents.GroupBy(item => (Day: DateOnly.FromDateTime(item.TimestampUtc.ToLocalTime().DateTime), item.ProviderId, Model: item.Model is { Length: > 0 } model ? model : "unknown model"))
            .Where(group => group.Key.Day >= first)
            .Select(group => {
                var cost = UsageTelemetryApiPricing.BuildDisplayCost(group);
                return new UsageSlice(group.Key.Day, Providers.Name(group.Key.ProviderId), group.Key.Model, group.Sum(Tokens), cost.TotalCostUsd, cost.EstimatedFallbackCostUsd, cost.UncoveredTokens);
            }).Where(slice => slice.Tokens > 0 || slice.Cost > 0).ToList();
        var failed = snapshot.Errors.Select(error => Providers.Name(error.Split(':')[0].Trim())).Distinct().Order(StringComparer.Ordinal).ToArray();
        var starts = slices.GroupBy(slice => slice.Provider).ToDictionary(group => group.Key, group => group.Min(slice => slice.Day));
        slices.AddRange(known.Slices.Where(old => old.Day >= first && !(starts.TryGetValue(old.Provider, out var start) && old.Day >= start)));
        var partial = snapshot.Health?.IsPartialScan == true;
        if (partial) slices = [.. slices.Concat(known.Slices.Where(old => old.Day >= first).Except(slices)).GroupBy(slice => (slice.Day, slice.Provider, slice.Model)).Select(group => {
            // More tokens can still cost less: the read may hold other calls than the ones known.
            var dearest = group.MaxBy(slice => slice.Cost)!;
            return group.MaxBy(slice => slice.Tokens)! with { Cost = dearest.Cost, Estimated = dearest.Estimated };
        })];
        foreach (var error in snapshot.Errors) DeskLog.Write("Usage: " + error);
        return new(slices.OrderBy(slice => slice.Day).ToArray()) {
            ReadAtUtc = partial ? known.ReadAtUtc : now,
            Problem = failed.Length > 0 ? "Some logs couldn't be read: " + string.Join(", ", failed) + ". Their usage may be out of date."
                : partial ? "Only the newest logs could be read, so some usage may be missing." : null
        };
    }

    private static long Tokens(UsageEventRecord item) => item.TotalTokens ?? (item.InputTokens ?? 0) + (item.OutputTokens ?? 0);

    private UsageHistory Load() {
        try {
            if (File.Exists(file) && JsonSerializer.Deserialize<UsageHistory>(File.ReadAllText(file)) is { Slices: not null } saved) return saved;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
            DeskLog.Write("Saved usage not read: " + error.Message);
            // The next save would write over it.
            try { File.Move(file, file + ".unreadable", overwrite: true); } catch (Exception move) when (move is IOException or UnauthorizedAccessException) { }
        }
        return new([]);
    }

    private void Save(UsageHistory history) {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(history));
            File.Move(file + ".new", file, overwrite: true);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { DeskLog.Write("Usage not saved: " + error.Message); }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Says how far a read is, at most twice a second.</summary>
    private sealed class Steps(Action<string> say, TimeProvider time) : IProgress<UsageTelemetryScanProgress> {
        private readonly Lock _gate = new();
        private DateTimeOffset _last;

        public void Report(UsageTelemetryScanProgress step) {
            lock (_gate) {
                var now = time.GetUtcNow();
                if (now - _last < TimeSpan.FromMilliseconds(500)) return;
                _last = now;
                say(step.ProviderArtifactProgress is { ArtifactCount: > 0 } at
                    ? "Reading " + Providers.Name(at.ProviderId) + " logs, " + at.ArtifactOrdinal.ToString("N0") + " of " + at.ArtifactCount.ToString("N0") : "Reading the logs on this PC");
            }
        }
    }
}
