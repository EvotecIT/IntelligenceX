using System.Text.Json.Serialization;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>One model a machine's client offers. <see cref="Alias"/> marks a name the client itself resolves to its latest
/// model (Claude's <c>opus</c>), <see cref="Observed"/> one seen in the machine's own session logs. Efforts are the reasoning
/// levels the client lists for it; an empty list means the client didn't say.</summary>
public sealed record CatalogModel(string Id) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; init; }
    public string[] Efforts { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DefaultEffort { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Alias { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Observed { get; init; }
}

/// <summary>The models one provider's client offers on a machine, in the client's own order of preference. Source names
/// where the list came from (for example <c>codex-models-cache</c>); <see cref="SourceAtUtc"/> is when the client wrote it.
/// DefaultModel is the model the client uses when none is named, where its configuration says. A <see cref="Partial"/>
/// list names models the client accepts but not all of them (Claude's aliases and the models its sessions ran), so a
/// model missing from it is not refused, only left unverified.</summary>
public sealed record ProviderCatalog(string Provider, string Source, DateTimeOffset? SourceAtUtc, string? DefaultModel,
    CatalogModel[] Models) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Partial { get; init; }
}

/// <summary>The model and effort a session last ran with, and its tokens by model over the last day, read from the
/// machine's own session logs.</summary>
public sealed record SessionModel(string Provider, string SessionId, string Model, string? Effort, DateTimeOffset LastAtUtc) {
    public ModelTokens[] Models { get; init; } = [];
}

/// <summary>Tokens one session or machine spent on one model and effort. Input includes cache, output includes reasoning.</summary>
public sealed record ModelTokens(string Model, string? Effort, long Input, long Output);

/// <summary>What a machine's agent publishes: its clients' model lists and the models its recent sessions ran.</summary>
public sealed record MachineModelSnapshot(DateTimeOffset ObservedAtUtc, ProviderCatalog[] Providers) {
    public SessionModel[] Sessions { get; init; } = [];
}

/// <summary>One machine's catalog, or none when its agent hasn't reported one recently.</summary>
public sealed record MachineModels(string Machine, DateTimeOffset? ObservedAtUtc, ProviderCatalog[] Providers);

/// <summary>Every machine's models and the policy's default model and effort per kind of work and provider.</summary>
public sealed record ModelCatalogReport(DateTimeOffset GeneratedAtUtc, MachineModels[] Machines,
    Dictionary<string, Dictionary<string, AskModel>> Defaults, string? CodexModel, string? CodexEffort, long PolicyRevision);

/// <summary>The observed model and effort of a session, as status views show it.</summary>
public sealed record SessionModelView(string Model, string? Effort, DateTimeOffset ObservedAtUtc) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ModelTokens[]? Usage { get; init; }
}

/// <summary>What an ask would get, without creating anything: the provider, machine, model and effort after policy
/// routing and alias resolution, where each came from, and the models the chosen provider offers there.</summary>
public sealed record CoordinationAskPreview(string Provider, string Kind, string Capability, string? Machine,
    string? Model, string ModelSource, string? Effort, string EffortSource) {
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueueDiagnostic? Blocker { get; init; }
    /// <summary>The model the ask named, when the Ledger resolved it to another id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RequestedModel { get; init; }
    /// <summary>"verified" when a reported catalog lists the model and effort, "unverified" when no machine that could
    /// run the ask has reported one.</summary>
    public string Check { get; init; } = "unverified";
    public MachineModels[] Choices { get; init; } = [];
}

/// <summary>Resolves the names people use for models ("astra 6.3", "sol", "terra", "opus") to the exact ids a client
/// lists. Matching is case-insensitive and ignores spaces, dots and dashes between words and version numbers: every word
/// the name has must be a word of the model id or display name, and a version, when given, must be the model's version.
/// The client's own order breaks ties, so a bare family name picks the client's preferred model of that family.</summary>
public static class ModelAliases {
    /// <summary>A model name as an ask records it: trimmed, with each run of spaces turned into a dash, so "sol 6.2" is
    /// kept as "sol-6.2". It depends on nothing else, so a retry with the same name always records the same value.</summary>
    public static string? Name(string? requested) =>
        requested is null ? null : string.Join('-', requested.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The exact catalog id for <paramref name="requested"/>, or null when no listed model matches.</summary>
    public static string? Resolve(string? requested, IReadOnlyList<CatalogModel> models) {
        if (string.IsNullOrWhiteSpace(requested) || requested.Length > 128) return null;
        var exact = models.FirstOrDefault(m => string.Equals(m.Id, requested.Trim(), StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact.Id;
        var (words, version, dated) = Parse(requested);
        // A name that pins a snapshot date asks for that exact snapshot, which the exact match above didn't find.
        if (dated || words.Count == 0 && version is null) return null;
        foreach (var model in models) {
            foreach (var name in new[] { model.Id, model.Name }) {
                if (name is null) continue;
                var (modelWords, modelVersion, _) = Parse(name);
                if (words.All(modelWords.Contains) && (version is null || version == modelVersion)) return model.Id;
            }
        }
        return null;
    }

    /// <summary>The efforts a model accepts, case-folded; empty when the client didn't list any.</summary>
    public static string? Effort(string? requested, CatalogModel? model) {
        if (requested is null) return null;
        var effort = requested.Trim().ToLowerInvariant();
        return model is null || model.Efforts.Length == 0 || model.Efforts.Contains(effort, StringComparer.Ordinal) ? effort : null;
    }

    // "gpt-6.2-sol" and "Sol 6.2" both become words {gpt, sol} and version "6.2". Claude's "claude-opus-5-5" gives version
    // "5.5", so "opus 5.5" matches it too. "gpt" alone never distinguishes a model, so it is never required. A snapshot
    // date such as the 20250514 in "claude-sonnet-4-20250514" (eight digits) is not part of the version.
    private static (HashSet<string> Words, string? Version, bool Dated) Parse(string text) {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var digits = new List<string>();
        var dated = false;
        foreach (var token in System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+")) {
            if (token.Length == 0) continue;
            if (token.All(char.IsAsciiDigit)) { if (token.Length < 8) digits.Add(token); else dated = true; }
            else if (token != "gpt") words.Add(token);
        }
        return (words, digits.Count == 0 ? null : string.Join('.', digits), dated);
    }
}
