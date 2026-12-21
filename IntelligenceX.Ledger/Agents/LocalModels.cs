using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Agents;

/// <summary>Turns the model name a helper was given into the exact id this machine's client lists, so an ask that named
/// "sol 6.2" runs as <c>gpt-6.2-sol</c>. The Ledger checks the name when it admits the work and keeps it as given; the
/// machine that runs it knows its own client best.</summary>
internal static class LocalModels {
    /// <summary>The catalog this machine's agent last reported.</summary>
    internal static volatile MachineModelSnapshot? Latest;

    /// <summary>The exact id for <paramref name="model"/>, or the name unchanged when no catalog here resolves it.</summary>
    internal static string? Resolve(string provider, string? model) {
        if (model is null) return null;
        var catalog = Latest?.Providers.FirstOrDefault(p => p.Provider == provider);
        // Before the first report, Codex's own model list is read directly.
        if (catalog is null && provider == "codex" && PassiveUsage.CodexHome() is { } home) catalog = ModelCatalogReader.Codex(home, []);
        return catalog is null ? model : ModelAliases.Resolve(model, catalog.Models) ?? model;
    }
}
