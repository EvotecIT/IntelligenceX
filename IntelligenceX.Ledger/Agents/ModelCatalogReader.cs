using System.Text.Json;
using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Reads which models this machine's clients offer, from what the clients themselves write or print: Codex's
/// model cache and configured default, Claude's own help text, and the models each client's session logs show it ran.
/// Nothing here signs in, calls a provider or reads credentials.</summary>
internal static class ModelCatalogReader {
    internal const int MaximumSessions = 400;
    private const int MaximumModels = 64;
    private static readonly TimeSpan SessionWindow = TimeSpan.FromDays(3);

    /// <summary>Codex's own list for the signed-in account (the app writes it to <c>models_cache.json</c> when it refreshes
    /// models), with the default model from <c>config.toml</c>. Null when the cache is missing or unreadable.</summary>
    internal static ProviderCatalog? Codex(string home, IEnumerable<string> observed) {
        var cache = new FileInfo(Path.Combine(home, "models_cache.json"));
        if (!cache.Exists || cache.Length > 16 * 1024 * 1024) return null;
        CapabilityCommand.Model[] listed;
        try {
            using var document = JsonDocument.Parse(File.ReadAllBytes(cache.FullName));
            listed = CapabilityCommand.Codex(document.RootElement);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
        if (listed.Length == 0) return null;
        var models = listed.Take(MaximumModels).Select(model => new CatalogModel(model.Id) {
            Name = model.Name, Efforts = model.Efforts, DefaultEffort = model.DefaultEffort,
            Observed = observed.Contains(model.Id, StringComparer.Ordinal)
        }).ToArray();
        return new("codex", "codex-models-cache", new DateTimeOffset(cache.LastWriteTimeUtc, TimeSpan.Zero), DefaultCodexModel(home), models);
    }

    /// <summary>The top-level <c>model</c> key of Codex's <c>config.toml</c>, the model a helper gets when none is named.</summary>
    internal static string? DefaultCodexModel(string home) {
        try {
            var file = new FileInfo(Path.Combine(home, "config.toml"));
            if (!file.Exists || file.Length > 1024 * 1024) return null;
            foreach (var line in File.ReadLines(file.FullName)) {
                var text = line.Trim();
                if (text.StartsWith('[')) return null; // Keys after the first table belong to that table.
                var match = Regex.Match(text, "^model\\s*=\\s*([\"'])([A-Za-z0-9._-]{1,128})\\1");
                if (match.Success) return match.Groups[2].Value;
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Claude's aliases from its own help text, each meaning the latest model of that family, plus the exact
    /// models this machine's Claude sessions ran. The help lists the reasoning levels every model accepts.</summary>
    internal static ProviderCatalog? Claude(string? help, IEnumerable<string> observed) {
        var aliases = CapabilityCommand.Claude(help ?? "");
        var efforts = aliases.FirstOrDefault()?.Efforts ?? [];
        var models = aliases.Select(alias => new CatalogModel(alias.Id) { Efforts = alias.Efforts, Alias = true })
            .Concat(observed.Where(id => id.StartsWith("claude-", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).Select(id => new CatalogModel(id) { Efforts = efforts, Observed = true }))
            .Take(MaximumModels).ToArray();
        // The Claude CLI also takes full model names it doesn't print, so this list is never all it accepts.
        return models.Length == 0 ? null
            : new("claude", aliases.Length > 0 ? "claude-cli-help" : "claude-session-logs", null, null, models) { Partial = true };
    }

    /// <summary>The model and effort each recent session last ran with, and its tokens by model over the last day. Only
    /// sessions with a native id are kept, so no file path leaves the machine.</summary>
    internal static SessionModel[] Sessions(IEnumerable<UsageCounters.Sample> samples, DateTimeOffset now) {
        var since = now - SessionWindow;
        var day = now.AddDays(-1);
        return samples.Where(s => s.At >= since && s.At <= now.AddSeconds(10) && s.Model != "unknown" && Guid.TryParse(s.Session, out _))
            .GroupBy(s => (s.Provider, s.Session))
            .Select(group => {
                var last = group.MaxBy(s => s.At)!;
                return new SessionModel(group.Key.Provider, group.Key.Session, last.Model, last.Effort, last.At) {
                    Models = group.Where(s => s.At >= day).GroupBy(s => (s.Model, s.Effort))
                        .Select(g => new ModelTokens(g.Key.Model, g.Key.Effort, g.Sum(s => s.Tokens.Input), g.Sum(s => s.Tokens.Output)))
                        .OrderByDescending(t => t.Input + t.Output).Take(8).ToArray()
                };
            })
            .OrderByDescending(s => s.LastAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal).Take(MaximumSessions).ToArray();
    }
}
