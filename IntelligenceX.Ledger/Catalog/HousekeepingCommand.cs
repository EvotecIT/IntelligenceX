using System.Globalization;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Catalog;

internal static class HousekeepingCommand {
    internal const string Usage = "housekeeping --config <agent.json> [--day yyyy-MM-dd | --local-only]";

    // Coordinator totals are scoped to this caller. They need not be limited to this machine.
    internal sealed record DailyUsage(string Day, string State, int? Records = null, long? TotalTokens = null,
        int? Synthetic = null, int? UnknownCosts = null, double? KnownCostUsd = null, bool ObservedCostsComplete = false) {
        public int ArchivedRequestLimit => CoordinationStore.ArchivePageSize;
        public string Scope => "visible-coordination-records-utc";
    }

    internal static DailyUsage UsageSummary(string day, CoordinationUsageReport report) {
        if (report.Date != day || report.Total is not { } total || total.Count < 0 || total.TotalTokens < 0 ||
            !double.IsFinite(total.CostUsd) || total.CostUsd < 0 || total.UnknownCostCount is < 0 ||
            total.SyntheticCount is < 0 || total.UnknownCostCount > total.Count || total.SyntheticCount > total.Count)
            return new(day, "aggregate-unavailable");
        return new(day, "observed", total.Count, total.TotalTokens, total.SyntheticCount, total.UnknownCostCount,
            total.UnknownCostCount < total.Count ? total.CostUsd : null,
            total.Count > 0 && total.UnknownCostCount == 0 && total.SyntheticCount == 0);
    }

    internal static async Task<int> RunAsync(string[] args) {
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        if (args is not (["--config", _] or ["--config", _, "--local-only"] or ["--config", _, "--day", _]) ||
            args.Length == 4 && !DateOnly.TryParseExact(args[3], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out day)) {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        try {
            var config = Path.GetFullPath(args[1]);
            var agent = AgentHost.Load(config);
            if (!Path.IsPathFullyQualified(agent.StateDirectory) || !Directory.Exists(agent.StateDirectory))
                throw new InvalidDataException("Agent state unavailable.");
            var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            DailyUsage usage = new(date, "local-only");
            if (args.Length != 3) {
                try {
                    using var client = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(agent.CoordinationConfig));
                    usage = UsageSummary(date, await client.UsageReportAsync(day));
                } catch (Exception ex) when (LocalError(ex) || ex is HttpRequestException or OperationCanceledException) {
                    usage = new(date, "unavailable");
                }
            }
            var pulls = HousekeepingMetrics.Delivery(agent.StateDirectory, config);
            var topics = HousekeepingMetrics.Topics(agent.StateDirectory, config);
            var scratch = HousekeepingMetrics.Scratch(agent);
            var archives = HousekeepingMetrics.Archives(agent);
            var partial = pulls.Partial || topics.Partial || scratch.Partial || archives.Partial ||
                usage.State is "unavailable" or "aggregate-unavailable";
            Console.WriteLine(JsonSerializer.Serialize(new {
                asOfUtc = DateTimeOffset.UtcNow, machine = agent.MachineId, scope = "local-retained-records",
                partial, pulls, topics, archives, scratch, usage, savings = "unmeasured"
            }, LedgerJson.Options));
            return partial ? 1 : 0;
        } catch (Exception ex) when (LocalError(ex)) {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { state = "unavailable", reason = ex.GetType().Name }));
            return 1;
        }
    }

    internal static bool LocalError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException
        or JsonException or InvalidOperationException or ArgumentException or NotSupportedException;
}
