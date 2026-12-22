using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Json;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.Chat;
using IntelligenceX.Tools;

namespace IntelligenceX.Chat.Service;

/// <summary>
/// Keeps tool descriptions within what a model on this PC can read at once. A full set of packs describes hundreds of tools, which is
/// many times the context such a model is usually loaded with.
/// </summary>
internal sealed partial class ChatServiceSession {
    // Local servers load a model with a default context far below the model's maximum, so an unknown loaded length is taken as small.
    private const long UnloadedLocalContextTokens = 8_192;
    private const long CompactInstructionsContextTokens = 16_384;
    private const int SchemaCharsPerToken = 3;
    private const double ToolSchemaContextShare = 0.25d;
    private const double PlannerContextShare = 0.6d;
    private const int PlannerRequestMaxChars = 2_000;

    /// <summary>Whether every token counts. Extra passes over an answer that is already there would then push it out of the context.</summary>
    private bool HasSmallLocalContext(string? model) => ResolveLocalContextTokens(model) is <= CompactInstructionsContextTokens;

    /// <summary>The context a local model really has, or null when the transport isn't a local server.</summary>
    private long? ResolveLocalContextTokens(string? model) {
        if (_options.OpenAITransport != OpenAITransportKind.CompatibleHttp || !IsLoopbackEndpoint(_options.OpenAIBaseUrl)) {
            return null;
        }

        ModelListResultEntry(model, out var loaded, out var maximum);
        return loaded ?? Math.Min(maximum ?? UnloadedLocalContextTokens, UnloadedLocalContextTokens);
    }

    private void ModelListResultEntry(string? model, out long? loaded, out long? maximum) {
        (loaded, maximum) = (null, null);
        lock (_modelListCacheLock) {
            var name = (model ?? string.Empty).Trim();
            if (name.Length > 0 && _modelListCache?.Result.Models is { Count: > 0 } models && FindModelInfo(models, name) is { } info) {
                loaded = info.LoadedContextLength is > 0 ? info.LoadedContextLength : null;
                maximum = info.MaxContextLength is > 0 ? info.MaxContextLength : null;
            }
        }
    }

    private static int MeasureToolSchema(ToolDefinition definition) =>
        definition.Name.Length + (definition.GetDescriptionWithTags()?.Length ?? 0)
        + (definition.Parameters is { } parameters ? JsonLite.Serialize(JsonValue.From(parameters)).Length : 0);

    private bool ExceedsLocalContext(IReadOnlyList<ToolDefinition> definitions, string? model) =>
        ResolveLocalContextTokens(model) is { } context && definitions.Sum(MeasureToolSchema) > SchemaBudget(context);

    private static double SchemaBudget(long contextTokens) => contextTokens * SchemaCharsPerToken * ToolSchemaContextShare;

    /// <summary>
    /// Returns the tools as they are when they fit. Otherwise the ones in <paramref name="first"/> stay, and the most relevant others
    /// follow until the share for tools is used up, unless <paramref name="addMore"/> says the first ones are enough.
    /// </summary>
    private IReadOnlyList<ToolDefinition> KeepToolsWithinLocalContext(
        IReadOnlyList<ToolDefinition> definitions,
        IEnumerable<ToolDefinition?> first,
        string requestText,
        string? model,
        bool addMore = true) {
        if (!ExceedsLocalContext(definitions, model)) {
            return definitions;
        }

        var left = SchemaBudget(ResolveLocalContextTokens(model)!.Value);
        var kept = new List<ToolDefinition>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var available = definitions.Select(static definition => definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in first.Concat(SelectWeightedToolSubset(definitions, requestText, maxCandidateTools: null, out _).Prepend(null))) {
            if (definition is null) {
                // From here on only the shared words speak for a tool.
                if (kept.Count > 0 && !addMore) break;
                continue;
            }

            if (!available.Contains(definition.Name) || names.Contains(definition.Name)) {
                continue;
            }

            var size = MeasureToolSchema(definition);
            // One tool always goes along: with none the model could not do anything at all.
            if (size > left && kept.Count > 0) {
                continue;
            }

            names.Add(definition.Name);
            kept.Add(definition);
            left -= size;
        }

        return kept;
    }

    /// <summary>Lets the model pick from the names of all tools, which fits where descriptions of them don't.</summary>
    private async Task<IReadOnlyList<ToolDefinition>> PickToolsForLocalContextAsync(
        IntelligenceXClient client,
        string threadId,
        IReadOnlyList<ToolDefinition> definitions,
        string requestText,
        int limit,
        string? model,
        CancellationToken cancellationToken) {
        var planned = await TrySelectToolsViaModelPlannerAsync(client, threadId, requestText, definitions, limit, cancellationToken, model, namesOnly: true)
            .ConfigureAwait(false);
        return KeepToolsWithinLocalContext(definitions, planned, requestText, model, addMore: false);
    }

    internal string BuildToolNamesPlannerPrompt(string requestText, IReadOnlyList<ToolDefinition> definitions, int limit, string? model) {
        var request = ExtractPrimaryUserRequest(requestText).Trim();
        if (request.Length == 0) {
            request = requestText.Trim();
        }

        // The request comes last: small models lose one that stands before a long list.
        var prompt = new StringBuilder("Available tools, by pack:\n");
        foreach (var pack in definitions.GroupBy(static definition => NormalizePackId(definition.Routing?.PackId), StringComparer.OrdinalIgnoreCase)) {
            prompt.Append(pack.Key.Length == 0 ? "other" : pack.Key).Append(": ").AppendJoin(", ", pack.Select(static definition => definition.Name)).Append('\n');
        }

        prompt.Append("\nSelect the tools that could help answer this user request. Return at most ").Append(Math.Max(1, limit))
            .Append(" tool names, the best first.\nUser request:\n")
            .Append(request.Length > PlannerRequestMaxChars ? request[..PlannerRequestMaxChars] : request);

        return ResolveLocalContextTokens(model) is { } context && prompt.Length > context * SchemaCharsPerToken * PlannerContextShare
            ? string.Empty
            : prompt.ToString();
    }
}
