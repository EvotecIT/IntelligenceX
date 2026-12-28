using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using IntelligenceX.Json;

namespace IntelligenceX.Telemetry.Usage;

internal static class UsageTelemetryQuickReportSupport {
    public static string? NormalizeOptional(string? value) {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    /// <summary>
    /// Adds usage to its quarter of an hour. Every time zone's days start on one, so readers can still group by local day.
    /// The identity names this usage in every file that holds a copy of it.
    /// </summary>
    public static void AddAggregate(
        Dictionary<string, UsageAggregateBucket> aggregates,
        string providerId,
        string sourceRootId,
        DateTimeOffset timestampUtc,
        string model,
        string surface,
        string? machineId,
        string? accountLabel,
        long inputTokens,
        long cachedInputTokens,
        long outputTokens,
        long reasoningTokens,
        long totalTokens,
        string identity) {
        var normalizedModel = NormalizeOptional(model) ?? "unknown-model";
        var normalizedSurface = NormalizeOptional(surface) ?? "unknown-surface";
        var startUtc = new DateTime(timestampUtc.UtcTicks - timestampUtc.UtcTicks % TimeSpan.FromMinutes(15).Ticks, DateTimeKind.Utc);
        var key = string.Join("|", providerId, sourceRootId, FormatStart(startUtc), normalizedModel, normalizedSurface, NormalizeOptional(accountLabel) ?? string.Empty);
        if (!aggregates.TryGetValue(key, out var bucket)) {
            bucket = new UsageAggregateBucket(providerId, sourceRootId, startUtc, timestampUtc, normalizedModel, normalizedSurface, machineId, accountLabel);
            aggregates[key] = bucket;
        }

        if (timestampUtc > bucket.LatestTimestampUtc) {
            bucket.LatestTimestampUtc = timestampUtc;
        }

        bucket.Parts.Add(new UsageEventPart(UsageTelemetryIdentity.ComputeStableHash(identity, 8), Math.Max(0L, inputTokens), Math.Max(0L, cachedInputTokens),
            Math.Max(0L, outputTokens), Math.Max(0L, reasoningTokens), Math.Max(0L, totalTokens)));
    }

    private static string FormatStart(DateTime startUtc) => startUtc.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// Turns one file's buckets into records. The file is part of their identity, because two sessions with the same model at
    /// the same time are separate usage. Copied messages are left out later, when all files are known.
    /// </summary>
    public static IReadOnlyList<UsageEventRecord> FinalizeAggregates(
        Dictionary<string, UsageAggregateBucket> aggregates,
        string adapterId,
        string filePath) {
        var file = UsageTelemetryIdentity.NormalizePath(filePath);
        return aggregates.Values
            .OrderBy(static value => value.StartUtc)
            .ThenBy(static value => value.Model, StringComparer.OrdinalIgnoreCase)
            .Select(bucket => new UsageEventRecord(
                "uev_" + UsageTelemetryIdentity.ComputeStableHash(
                    bucket.ProviderId + "|" +
                    bucket.SourceRootId + "|" +
                    file + "|" +
                    FormatStart(bucket.StartUtc) + "|" +
                    bucket.Model + "|" +
                    bucket.Surface + "|" +
                    (bucket.AccountLabel ?? string.Empty)),
                bucket.ProviderId,
                adapterId,
                bucket.SourceRootId,
                bucket.LatestTimestampUtc) {
                AccountLabel = bucket.AccountLabel,
                MachineId = bucket.MachineId,
                Model = bucket.Model,
                Surface = bucket.Surface,
                InputTokens = bucket.Parts.Sum(static part => part.Input),
                CachedInputTokens = bucket.Parts.Sum(static part => part.CachedInput),
                OutputTokens = bucket.Parts.Sum(static part => part.Output),
                ReasoningTokens = bucket.Parts.Sum(static part => part.Reasoning),
                TotalTokens = bucket.Parts.Sum(static part => part.Total),
                Parts = bucket.Parts,
                TruthLevel = UsageTruthLevel.Exact
            })
            .ToArray();
    }

    /// <summary>
    /// Leaves out messages that another file holds as well, such as the history a continued session starts with. Where the
    /// copies differ, the fuller one counts. Events that don't add messages up pass through unchanged.
    /// </summary>
    public static IEnumerable<UsageEventRecord> WithoutCopies(IEnumerable<UsageEventRecord> records) {
        var seen = new Dictionary<string, UsageEventPart>(StringComparer.Ordinal);
        // The same files give the same result in whatever order they were read.
        foreach (var record in records.OrderBy(static record => record.Parts is null ? string.Empty : record.EventId, StringComparer.Ordinal)) {
            if (record.Parts is null) {
                yield return record;
                continue;
            }

            long input = 0, cached = 0, output = 0, reasoning = 0, total = 0;
            foreach (var part in record.Parts) {
                var key = record.ProviderId + "|" + part.Identity;
                seen.TryGetValue(key, out var known);
                var most = new UsageEventPart(part.Identity, Math.Max(known.Input, part.Input), Math.Max(known.CachedInput, part.CachedInput),
                    Math.Max(known.Output, part.Output), Math.Max(known.Reasoning, part.Reasoning), Math.Max(known.Total, part.Total));
                input += most.Input - known.Input;
                cached += most.CachedInput - known.CachedInput;
                output += most.Output - known.Output;
                reasoning += most.Reasoning - known.Reasoning;
                total += most.Total - known.Total;
                seen[key] = most;
            }
            if (total == 0 && input == 0 && cached == 0 && output == 0 && reasoning == 0) {
                continue;
            }

            yield return new UsageEventRecord(record.EventId, record.ProviderId, record.AdapterId, record.SourceRootId, record.TimestampUtc) {
                AccountLabel = record.AccountLabel, MachineId = record.MachineId, Model = record.Model, Surface = record.Surface,
                InputTokens = input, CachedInputTokens = cached, OutputTokens = output, ReasoningTokens = reasoning, TotalTokens = total,
                TruthLevel = record.TruthLevel
            };
        }
    }

    /// <summary>Writes parts for the cache, short because there is one for every message.</summary>
    public static string FormatParts(IEnumerable<UsageEventPart> parts) => string.Join(";", parts.Select(static part => string.Join(",", new[] {
        part.Identity, Number(part.Input), Number(part.CachedInput), Number(part.Output), Number(part.Reasoning), Number(part.Total) })));

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads what <see cref="FormatParts"/> wrote; null when there is none.</summary>
    public static IReadOnlyList<UsageEventPart>? ParseParts(string? text) => string.IsNullOrEmpty(text) ? null : text!.Split(';').Select(static item => {
        var fields = item.Split(',');
        long At(int index) => long.Parse(fields[index], CultureInfo.InvariantCulture);
        return new UsageEventPart(fields[0], At(1), At(2), At(3), At(4), At(5));
    }).ToArray();

    public static IEnumerable<string> ReadLinesShared(string filePath) {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        while (true) {
            var line = reader.ReadLine();
            if (line is null) {
                yield break;
            }

            yield return line;
        }
    }

    public static bool TryParseTimestampUtc(string? value, out DateTimeOffset timestampUtc) {
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out timestampUtc)) {
            timestampUtc = timestampUtc.ToUniversalTime();
            return true;
        }

        timestampUtc = default;
        return false;
    }

    public static long? ReadInt64(JsonObject? obj, params string[] keys) {
        if (obj is null || keys is null || keys.Length == 0) {
            return null;
        }

        foreach (var key in keys) {
            var value = obj.GetInt64(key);
            if (value.HasValue) {
                return value.Value;
            }

            var asDouble = obj.GetDouble(key);
            if (asDouble.HasValue) {
                return (long)Math.Round(asDouble.Value);
            }

            var asText = obj.GetString(key);
            if (long.TryParse(asText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) {
                return parsed;
            }
        }

        return null;
    }

    public static IEnumerable<string> EnumerateFilesSafe(string directory, string searchPattern, SearchOption searchOption) {
        try {
            return Directory.EnumerateFiles(directory, searchPattern, searchOption);
        } catch {
            return Array.Empty<string>();
        }
    }

    public static IEnumerable<string> EnumerateDirectoriesSafe(string directory) {
        try {
            return Directory.EnumerateDirectories(directory);
        } catch {
            return Array.Empty<string>();
        }
    }

    public static bool IsIntegerPathSegment(string? value, int expectedLength) {
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }

        var normalized = value ?? string.Empty;
        if (normalized.Length != expectedLength) {
            return false;
        }

        for (var i = 0; i < normalized.Length; i++) {
            if (!char.IsDigit(normalized[i])) {
                return false;
            }
        }

        return true;
    }

    public static long GetNumericPathSegment(string path) {
        return long.TryParse(
            Path.GetFileName(path),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : long.MinValue;
    }

    public static IEnumerable<string> OrderPathsByDirection<TOrder>(
        IEnumerable<string> source,
        bool descending,
        Func<string, TOrder> orderSelector) where TOrder : IComparable<TOrder> {
        return descending
            ? source.OrderByDescending(orderSelector).ThenBy(static value => value, StringComparer.OrdinalIgnoreCase)
            : source.OrderBy(orderSelector).ThenBy(static value => value, StringComparer.OrdinalIgnoreCase);
    }

    public static DateTime GetLastWriteTimeUtcSafe(string path) {
        try {
            return File.GetLastWriteTimeUtc(path);
        } catch {
            return DateTime.MinValue;
        }
    }

    internal sealed class UsageAggregateBucket {
        public UsageAggregateBucket(
            string providerId,
            string sourceRootId,
            DateTime startUtc,
            DateTimeOffset latestTimestampUtc,
            string model,
            string surface,
            string? machineId,
            string? accountLabel) {
            ProviderId = providerId;
            SourceRootId = sourceRootId;
            StartUtc = startUtc;
            LatestTimestampUtc = latestTimestampUtc;
            Model = model;
            Surface = surface;
            MachineId = machineId;
            AccountLabel = accountLabel;
        }

        public string ProviderId { get; }
        public string SourceRootId { get; }
        public DateTime StartUtc { get; }
        public DateTimeOffset LatestTimestampUtc { get; set; }
        public string Model { get; }
        public string Surface { get; }
        public string? MachineId { get; }
        public string? AccountLabel { get; }
        public List<UsageEventPart> Parts { get; } = new();
    }
}
