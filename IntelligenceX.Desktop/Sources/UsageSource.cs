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
    /// <summary>False while there is a saved file that couldn't be read or set aside, which a save would write over.</summary>
    private bool _maySave;

    public async Task RunAsync(Action<DeskPart> report, CancellationToken token) {
        var known = Load();
        void Report(UsageHistory history) => report(new() { Usage = history });
        Report(known with { Reading = "Reading the logs on this PC" });
        while (true) {
            try {
                var before = known;
                var snapshot = await scan(new Steps(text => Report(before with { Reading = text }), _time), token).ConfigureAwait(false);
                if (!_maySave && Load() is var saved && _maySave) known = known with { Slices = Most(saved.Slices.Concat(known.Slices)) };
                known = Combine(known, snapshot, _time.GetUtcNow());
                if (_maySave) Save(known);
            } catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) {
                DeskLog.Write("Usage not read: " + error.Message);
                known = known with { Problem = "The logs couldn't be read." + (known.ReadAtUtc is null ? " IntelligenceX tries again in a few minutes." : " The last known usage is shown.") };
            }
            Report(known);
            await Task.Delay(Every, _time, token).ConfigureAwait(false);
        }
    }

    /// <summary>Adds the events up by local day. A read never makes a day smaller: logs get deleted, a folder can be
    /// away, and sometimes only the newest logs are read.</summary>
    internal static UsageHistory Combine(UsageHistory known, UsageTelemetrySnapshot snapshot, DateTimeOffset now) {
        var first = DateOnly.FromDateTime(now.ToLocalTime().DateTime).AddDays(1 - Days);
        var slices = snapshot.RawEvents.GroupBy(item => (Day: DateOnly.FromDateTime(item.TimestampUtc.ToLocalTime().DateTime), item.ProviderId, Model: item.Model is { Length: > 0 } model ? model : "unknown model"))
            .Where(group => group.Key.Day >= first)
            .Select(group => {
                var cost = UsageTelemetryApiPricing.BuildDisplayCost(group);
                return new UsageSlice(group.Key.Day, Providers.Name(group.Key.ProviderId), group.Key.Model, group.Sum(Tokens), cost.TotalCostUsd, cost.EstimatedFallbackCostUsd, cost.UncoveredTokens);
            }).Where(slice => slice.Tokens > 0 || slice.Cost > 0).ToList();
        var failed = snapshot.Errors.Select(error => Providers.Name(error.Split(':')[0].Trim())).Distinct().Order(StringComparer.Ordinal).ToArray();
        var partial = snapshot.Health?.IsPartialScan == true;
        foreach (var error in snapshot.Errors) DeskLog.Write("Usage: " + error);
        return new(Most(slices.Concat(known.Slices.Where(old => old.Day >= first)))) {
            ReadAtUtc = partial ? known.ReadAtUtc : now,
            Problem = failed.Length > 0 ? "Some logs couldn't be read: " + string.Join(", ", failed) + ". Their usage may be out of date."
                : partial ? "Only the newest logs could be read, so some usage may be missing." : null
        };
    }

    /// <summary>The most that was read for each day and model.</summary>
    private static UsageSlice[] Most(IEnumerable<UsageSlice> slices) => [.. slices.GroupBy(slice => (slice.Day, slice.Provider, slice.Model)).Select(group => {
        // More tokens can still cost less: one read may hold other calls than another.
        var dearest = group.MaxBy(slice => slice.Cost)!;
        return group.MaxBy(slice => slice.Tokens)! with { Cost = dearest.Cost, Estimated = dearest.Estimated };
    }).OrderBy(slice => slice.Day)];

    private static long Tokens(UsageEventRecord item) => item.TotalTokens ?? (item.InputTokens ?? 0) + (item.OutputTokens ?? 0);

    private UsageHistory Load() {
        _maySave = false;
        try {
            // File.Exists also says no when the folder can't be reached, so the read itself tells.
            var saved = JsonSerializer.Deserialize<UsageHistory>(File.ReadAllText(file));
            _maySave = true;
            if (saved is { Slices: not null }) return saved;
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            _maySave = true;
        } catch (JsonException error) {
            DeskLog.Write("Saved usage is damaged: " + error.Message);
            try { File.Move(file, file + ".unreadable", overwrite: true); _maySave = true; } catch (Exception move) when (move is IOException or UnauthorizedAccessException) { DeskLog.Write("It couldn't be set aside: " + move.Message); }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { DeskLog.Write("Saved usage not read: " + error.Message); }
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
