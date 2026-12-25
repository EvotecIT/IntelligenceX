using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    internal const string ModelUnsupported = "ask-model-unsupported";
    internal const string PolicyModelUnsupported = "ask-policy-model-unsupported";
    internal const string EffortUnsupported = "ask-effort-unsupported";

    /// <summary>The model lists each machine's clients reported recently, by machine. Null or a missing machine means no
    /// catalog to check against: the ask is admitted as it was before catalogs existed.</summary>
    internal IReadOnlyDictionary<string, ProviderCatalog[]>? ModelCatalogs { get; init; }

    /// <summary>The outcome of checking a model and effort against the catalogs of the machines that could run them.</summary>
    internal sealed record ModelChoice(string? Model, string? Effort, bool Verified);

    private ProviderCatalog? Catalog(string machine, string provider) =>
        ModelCatalogs?.GetValueOrDefault(machine)?.FirstOrDefault(p => p.Provider == provider);

    /// <summary>The catalog to check <paramref name="model"/> against on a machine, or null when there is nothing to check:
    /// no catalog, or a partial one that doesn't list the model (the client may still accept it).</summary>
    private ProviderCatalog? Checkable(string machine, string provider, string? model) =>
        Catalog(machine, provider) is { } catalog && !(catalog.Partial && model is not null && ModelAliases.Resolve(model, catalog.Models) is null)
            ? catalog : null;

    /// <summary>Checks a model and effort against the catalogs of the machines that could run them and returns the exact id
    /// the first fitting catalog lists. <paramref name="fromAsk"/> says the model came from the ask rather than the policy, so
    /// a bad policy default is reported as such. The model and effort are one choice: some machine has to list the model and
    /// accept the effort for it. A machine with no reported catalog might still run it, so the choice is rejected only when
    /// every machine reported a catalog and none fits; otherwise it is left unverified.</summary>
    internal ModelChoice CheckModel(string provider, IEnumerable<string> machines, string? model, string? effort, bool fromAsk, bool fallback = false) {
        var listed = machines.Select(machine => Checkable(machine, provider, model)).ToArray();
        var fits = listed.OfType<ProviderCatalog>().Select(catalog => Fit(catalog, model, effort)).ToArray();
        if (fits.Length == 0) return new(model, effort, false);
        if (fits.FirstOrDefault(fit => fit.Model && fit.Effort) is { Model: true } match) return new(model is null ? null : match.Id, effort, true);
        if (listed.Any(catalog => catalog is null)) return new(model, effort, false);
        Require(fits.Any(fit => fit.Model), fallback ? "ask-fallback-model-unsupported" : fromAsk ? ModelUnsupported : PolicyModelUnsupported);
        Require(false, fallback ? "ask-fallback-effort-unsupported" : EffortUnsupported);
        return new(model, effort, false);
    }

    /// <summary>Whether one catalog lists <paramref name="model"/> (by id or alias) and accepts <paramref name="effort"/> for
    /// it. With no model named, the effort is checked against the model the client would pick, its configured default, when
    /// the client reports one.</summary>
    private static (string? Id, bool Model, bool Effort) Fit(ProviderCatalog catalog, string? model, string? effort) {
        var id = model is null ? catalog.DefaultModel : ModelAliases.Resolve(model, catalog.Models);
        if (model is not null && id is null) return (null, false, false);
        var entry = id is null ? null : catalog.Models.FirstOrDefault(listed => listed.Id == id);
        return (id, true, effort is null || entry is null || ModelAliases.Effort(effort, entry) == effort);
    }

    /// <summary>False only when a machine's reported catalog for the request's provider lacks the request's model or the
    /// effort for it, so a helper is never started where its choice would be refused. Machines with no catalog stay
    /// eligible.</summary>
    internal bool ModelPlaceable(CoordinationRequest request, string machine) =>
        request.Helper is not { } helper || (helper.Model ?? helper.Effort) is null || request.RequiredProvider is not { } provider ||
        HelperChoice(provider, helper) is var (model, effort) &&
            (Checkable(machine, provider, model) is not { } catalog || Fit(catalog, model, effort) is { Model: true, Effort: true });

    /// <summary>The model and effort a helper actually runs with: its own, then for Codex the policy's Codex defaults, as
    /// the agent's Codex helper falls back to them.</summary>
    private (string? Model, string? Effort) HelperChoice(string provider, CoordinationHelperOptions helper) => provider == "codex"
        ? (helper.Model ?? state.Policy.Ask.CodexModel, helper.Effort ?? state.Policy.Ask.CodexEffort)
        : (helper.Model, helper.Effort);
}
