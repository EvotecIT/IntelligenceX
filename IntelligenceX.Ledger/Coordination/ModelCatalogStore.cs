using System.Collections.Concurrent;
using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationStore {
    /// <summary>A catalog older than this no longer says what a machine offers, so asks for it go unverified.</summary>
    internal static readonly TimeSpan ModelCatalogLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan SessionModelLifetime = TimeSpan.FromDays(3);
    // Agents report every ten minutes; usage totals from a report older than this are no longer the last day's.
    private static readonly TimeSpan UsageReportLifetime = TimeSpan.FromMinutes(30);

    // The latest snapshot per machine. Catalogs are also kept in their own table, so admission can check models as soon
    // as the writer restarts instead of waiting for every agent's next report.
    private readonly ConcurrentDictionary<string, MachineModelSnapshot> _models = new(StringComparer.Ordinal);
    // One report at a time, so an older report can never overwrite a newer one in the table.
    private readonly SemaphoreSlim _modelWrites = new(1, 1);

    internal static bool ValidModels(MachineModelSnapshot value, DateTimeOffset now) =>
        value is not null && value.ObservedAtUtc <= now.AddSeconds(10) && now - value.ObservedAtUtc < TimeSpan.FromMinutes(30) &&
        value.Providers is { Length: <= 4 } && value.Providers.DistinctBy(p => p?.Provider).Count() == value.Providers.Length &&
        value.Providers.All(p => p is not null && p.Provider is "codex" or "claude" && CoordinationValidation.Id(p.Source) &&
            (p.DefaultModel is null || CoordinationValidation.Id(p.DefaultModel)) && p.Models is { Length: > 0 and <= 64 } &&
            p.Models.All(m => m is not null && CoordinationValidation.Id(m.Id) && (m.Name is null || m.Name.Length <= 128 && !m.Name.Any(char.IsControl)) &&
                m.Efforts is { Length: <= 16 } && m.Efforts.All(CoordinationValidation.Id) &&
                (m.DefaultEffort is null || CoordinationValidation.Id(m.DefaultEffort))) &&
            p.Models.DistinctBy(m => m.Id).Count() == p.Models.Length) &&
        value.Sessions is { Length: <= ModelCatalogReader.MaximumSessions } && value.Sessions.All(s => s is not null &&
            s.Provider is "codex" or "claude" && Guid.TryParse(s.SessionId, out _) && UsageCounters.Model(s.Model) &&
            UsageCounters.Effort(s.Effort) == s.Effort && s.LastAtUtc <= now.AddSeconds(10) &&
            s.Models is { Length: <= 8 } && s.Models.All(t => t is not null && UsageCounters.Model(t.Model) &&
                UsageCounters.Effort(t.Effort) == t.Effort && t.Input >= 0 && t.Output >= 0));

    internal async Task<bool> PublishModelsAsync(string machine, MachineModelSnapshot snapshot, CancellationToken token) {
        if (!await ReadAsync(s => s.Policy.Machines.Any(m => m.Id == machine), token)) return false;
        await _modelWrites.WaitAsync(token);
        try {
            if (_models.TryGetValue(machine, out var before) && before.ObservedAtUtc > snapshot.ObservedAtUtc) return true;
            await using var db = await _database.OpenSessionAsync(path, token);
            await db.ExecuteNonQueryAsync("""
                INSERT INTO coordination_model_catalogs(machine,json) VALUES(@machine,@json)
                ON CONFLICT(machine) DO UPDATE SET json=excluded.json
                """, new Dictionary<string, object?> {
                    ["machine"] = machine,
                    // Sessions change every report and are only for status views, so the table keeps catalogs alone.
                    ["json"] = JsonSerializer.Serialize(snapshot with { Sessions = [] }, Json)
                }, cancellationToken: token);
            _models[machine] = snapshot;
            return true;
        } finally { _modelWrites.Release(); }
    }

    private async Task LoadModelCatalogsAsync(CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("SELECT machine,json FROM coordination_model_catalogs",
            row => (Machine: row.GetString(0), Json: row.GetString(1)), cancellationToken: token);
        foreach (var (machine, json) in rows) {
            try {
                if (JsonSerializer.Deserialize<MachineModelSnapshot>(json, Json) is { } snapshot) _models.TryAdd(machine, snapshot);
            } catch (JsonException) { }
        }
    }

    /// <summary>Catalogs recent enough to check an ask against, by machine.</summary>
    internal IReadOnlyDictionary<string, ProviderCatalog[]> ModelCatalogs(DateTimeOffset now) =>
        _models.Where(pair => now - pair.Value.ObservedAtUtc < ModelCatalogLifetime)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Providers, StringComparer.Ordinal);

    internal async Task<ModelCatalogReport> ModelCatalogAsync(DateTimeOffset now, CancellationToken token) {
        var policy = await ReadAsync(s => s.Policy, token);
        var catalogs = ModelCatalogs(now);
        return new(now, policy.Machines.Select(m => new MachineModels(m.Id,
                catalogs.ContainsKey(m.Id) ? _models[m.Id].ObservedAtUtc : null, catalogs.GetValueOrDefault(m.Id) ?? [])).ToArray(),
            policy.Ask.Models, policy.Ask.CodexModel, policy.Ask.CodexEffort, policy.Revision);
    }

    /// <summary>The model and effort a session last ran with, as its machine's session logs show, or null.</summary>
    internal SessionModelView? SessionModel(string machine, string provider, string sessionId, DateTimeOffset now) =>
        _models.TryGetValue(machine, out var snapshot) && snapshot.Sessions.FirstOrDefault(s => s.Provider == provider &&
            string.Equals(s.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)) is { } found &&
            now - found.LastAtUtc < SessionModelLifetime
            ? new(found.Model, found.Effort, found.LastAtUtc) { Usage = found.Models.Length == 0 ? null : found.Models }
            : null;

    /// <summary>Tokens by provider, model and effort over the last day across machines, from the session reports.</summary>
    internal ModelTokens[] RecentModelUsage(string provider, DateTimeOffset now) =>
        // Only fresh reports: their totals cover the day before they were sent.
        _models.Values.Where(s => now - s.ObservedAtUtc < UsageReportLifetime)
            .SelectMany(s => s.Sessions).Where(s => s.Provider == provider && now - s.LastAtUtc < TimeSpan.FromDays(1))
            .SelectMany(s => s.Models).GroupBy(t => (t.Model, t.Effort))
            .Select(g => new ModelTokens(g.Key.Model, g.Key.Effort, g.Sum(t => t.Input), g.Sum(t => t.Output)))
            .OrderByDescending(t => t.Input + t.Output).ToArray();
}
