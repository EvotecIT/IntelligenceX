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

    /// <summary>Resolves an alias to the exact id a machine's client lists and rejects a model or effort none of
    /// <paramref name="machines"/> offers. <paramref name="fromAsk"/> says the model came from the ask rather than the
    /// policy, so a bad policy default is reported as such. A provider with no reported catalog on any of the machines is
    /// left unverified.</summary>
    internal ModelChoice CheckModel(string provider, IEnumerable<string> machines, string? model, string? effort, bool fromAsk) {
        var catalogs = machines.Select(machine => Catalog(machine, provider)).OfType<ProviderCatalog>().ToArray();
        if (catalogs.Length == 0) return new(model, effort, false);
        var resolved = model;
        if (model is not null) {
            resolved = catalogs.Select(catalog => ModelAliases.Resolve(model, catalog.Models)).FirstOrDefault(id => id is not null);
            Require(resolved is not null, fromAsk ? ModelUnsupported : PolicyModelUnsupported);
        }
        if (effort is not null) {
            // The effort has to suit the model on at least one machine that lists it. With no model named, the model the
            // client would pick is its configured default, when the client reports one.
            var entries = catalogs.Select(catalog => catalog.Models.FirstOrDefault(entry => entry.Id == (resolved ?? catalog.DefaultModel)))
                .OfType<CatalogModel>().ToArray();
            Require(entries.Length == 0 || entries.Any(entry => ModelAliases.Effort(effort, entry) == effort), EffortUnsupported);
        }
        return new(resolved, effort, true);
    }

    /// <summary>True when <paramref name="requested"/> names <paramref name="stored"/> in some machine's catalog for the
    /// provider, so a retry that repeats an alias matches the ask that recorded its exact id.</summary>
    private bool ModelNames(string? provider, string requested, string stored) =>
        provider is not null && ModelCatalogs is not null && ModelCatalogs.Values
            .Select(catalogs => catalogs.FirstOrDefault(p => p.Provider == provider)).OfType<ProviderCatalog>()
            .Any(catalog => ModelAliases.Resolve(requested, catalog.Models) == stored);

    /// <summary>False only when a machine's reported catalog for the request's provider lacks the request's model, so a
    /// helper is never started where its model would be refused. Machines with no catalog stay eligible.</summary>
    private bool ModelPlaceable(CoordinationRequest request, string machine) =>
        request.Helper?.Model is not { } model || request.RequiredProvider is not { } provider ||
        Catalog(machine, provider) is not { } catalog || catalog.Models.Any(entry => entry.Id == model);
}
