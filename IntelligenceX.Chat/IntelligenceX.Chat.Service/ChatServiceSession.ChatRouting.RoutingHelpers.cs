using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Tooling;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.AppServer.Models;
using IntelligenceX.OpenAI.Chat;
using IntelligenceX.OpenAI.ToolCalling;
using IntelligenceX.Tools;
using IntelligenceX.Tools.Common;
using IntelligenceX.Json;

namespace IntelligenceX.Chat.Service;

internal sealed partial class ChatServiceSession {
    private const string WeightedRoutingAmbiguityMarker = "ix:routing-ambiguity:v1";
    private const double WeightedRoutingAmbiguousSecondScoreRatioThreshold = 0.92d;
    private const double WeightedRoutingAmbiguousClusterScoreRatioThreshold = 0.82d;
    private const int WeightedRoutingAmbiguousClusterMinCount = 3;
    private const int WeightedRoutingAmbiguousSelectionFloor = 10;
    private const int WeightedRoutingAmbiguousSelectionCap = 12;
    private const int MaxWeightedRoutingFocusTokens = 12;
    private const double WeightedRoutingFocusTokenScore = 2d;

    private readonly record struct WeightedRoutingSelectionDiagnostics(
        bool AmbiguityWidened,
        int BaselineMinSelection,
        int EffectiveMinSelection,
        int AmbiguousClusterSize,
        double SecondScoreRatio);

    private static void TraceNoToolExecutionWatchdogDecision(
        string userRequest,
        bool executionContractApplies,
        bool toolsAvailable,
        int priorToolCalls,
        int priorToolOutputs,
        int assistantDraftToolCalls,
        bool continuationFollowUpTurn,
        bool compactFollowUpTurn,
        bool executionNudgeUsed,
        bool toolReceiptCorrectionUsed,
        bool watchdogAlreadyUsed,
        bool shouldRetry,
        string reason) {
        if (!ShouldTraceNoToolExecutionWatchdogDecision(
                executionContractApplies,
                continuationFollowUpTurn,
                compactFollowUpTurn)) {
            return;
        }

        var normalized = (userRequest ?? string.Empty).Trim();
        var tokenCount = CountLetterDigitTokens(normalized, maxTokens: 16);
        var outcome = shouldRetry ? "retry" : "skip";
        var mode = ResolveNoToolExecutionWatchdogMode(
            executionContractApplies,
            continuationFollowUpTurn,
            compactFollowUpTurn);
        var contractState = executionContractApplies ? "true" : "false";
        var watchdogState = watchdogAlreadyUsed ? "used" : "unused";
        var nudgeState = executionNudgeUsed ? "used" : "unused";
        var receiptState = toolReceiptCorrectionUsed ? "used" : "unused";
        Console.Error.WriteLine(
            $"[tool-watchdog] outcome={outcome} reason={reason} mode={mode} contract={contractState} watchdog={watchdogState} nudge={nudgeState} receipt={receiptState} tools={toolsAvailable} prior_calls={Math.Max(0, priorToolCalls)} prior_outputs={Math.Max(0, priorToolOutputs)} draft_calls={Math.Max(0, assistantDraftToolCalls)} tokens={tokenCount}");
    }

    internal static bool ShouldTraceNoToolExecutionWatchdogDecision(
        bool executionContractApplies,
        bool continuationFollowUpTurn,
        bool compactFollowUpTurn) {
        return executionContractApplies || continuationFollowUpTurn || compactFollowUpTurn;
    }

    internal static string ResolveNoToolExecutionWatchdogMode(
        bool executionContractApplies,
        bool continuationFollowUpTurn,
        bool compactFollowUpTurn) {
        if (executionContractApplies) {
            return "contract";
        }

        if (compactFollowUpTurn) {
            return "compact_follow_up";
        }

        if (continuationFollowUpTurn) {
            return "follow_up";
        }

        return "standard";
    }

    private static void TraceToolExecutionNudgeDecision(
        string userRequest,
        bool usedContinuationSubset,
        bool toolsAvailable,
        int priorToolCalls,
        int assistantDraftToolCalls,
        bool executionNudgeAlreadyUsed,
        bool shouldAttemptNudge,
        string reason) {
        var normalized = (userRequest ?? string.Empty).Trim();
        var isFollowUp = LooksLikeContinuationFollowUp(normalized);
        var isActionPayload = LooksLikeActionSelectionPayload(normalized);
        var forceTrace = string.Equals(
            Environment.GetEnvironmentVariable("IX_CHAT_TRACE_TOOL_NUDGE"),
            "1",
            StringComparison.Ordinal);
        if (!forceTrace && !isFollowUp && !isActionPayload) {
            return;
        }

        var tokenCount = CountLetterDigitTokens(normalized, maxTokens: 16);
        var kind = isActionPayload ? "action_payload" : "follow_up";
        var routing = usedContinuationSubset ? "subset" : "full";
        var outcome = shouldAttemptNudge ? "retry" : "skip";
        var nudgeState = executionNudgeAlreadyUsed ? "used" : "unused";

        Console.Error.WriteLine(
            $"[tool-nudge] outcome={outcome} reason={reason} kind={kind} routing={routing} nudge={nudgeState} tools={toolsAvailable} prior_calls={Math.Max(0, priorToolCalls)} draft_calls={Math.Max(0, assistantDraftToolCalls)} tokens={tokenCount}");
    }

    private static void TraceAutonomyTelemetryCounters(
        string requestId,
        string threadId,
        int nudgeUnknownEnvelopeReplanCount,
        int noTextRecoveryHitCount,
        int noTextToolOutputRecoveryHitCount,
        int proactiveSkipMutatingCount,
        int proactiveSkipReadOnlyCount,
        int proactiveSkipUnknownCount) {
        var normalizedRequestId = string.IsNullOrWhiteSpace(requestId) ? "-" : requestId.Trim();
        var normalizedThreadId = string.IsNullOrWhiteSpace(threadId) ? "-" : threadId.Trim();
        Console.Error.WriteLine(
            $"[autonomy-counters] request={normalizedRequestId} thread={normalizedThreadId} nudge_replan_unknown={Math.Max(0, nudgeUnknownEnvelopeReplanCount)} no_text_recovery_hits={Math.Max(0, noTextRecoveryHitCount)} no_text_tool_output_recovery_hits={Math.Max(0, noTextToolOutputRecoveryHitCount)} proactive_skip_mutating={Math.Max(0, proactiveSkipMutatingCount)} proactive_skip_readonly={Math.Max(0, proactiveSkipReadOnlyCount)} proactive_skip_unknown={Math.Max(0, proactiveSkipUnknownCount)}");
    }

    private static IReadOnlyList<TurnCounterMetricDto> BuildAutonomyCounterMetrics(
        int nudgeUnknownEnvelopeReplanCount,
        int noTextRecoveryHitCount,
        int noTextToolOutputRecoveryHitCount,
        int proactiveSkipMutatingCount,
        int proactiveSkipReadOnlyCount,
        int proactiveSkipUnknownCount,
        ThreadBackgroundWorkSnapshot? backgroundWorkSnapshot = null) {
        var counters = new List<TurnCounterMetricDto>(capacity: 12);
        Add("nudge_replan_unknown_pending_action_envelope", nudgeUnknownEnvelopeReplanCount);
        Add("no_text_recovery_hits", noTextRecoveryHitCount);
        Add("no_text_tool_output_recovery_hits", noTextToolOutputRecoveryHitCount);
        Add("proactive_skip_mutating", proactiveSkipMutatingCount);
        Add("proactive_skip_readonly", proactiveSkipReadOnlyCount);
        Add("proactive_skip_unknown", proactiveSkipUnknownCount);
        if (backgroundWorkSnapshot is { } snapshot) {
            AddBackgroundWorkCounters(snapshot);
        }

        return counters.Count == 0 ? Array.Empty<TurnCounterMetricDto>() : counters;

        void Add(string name, int count) {
            if (count <= 0) {
                return;
            }

            counters.Add(new TurnCounterMetricDto {
                Name = name,
                Count = count
            });
        }

        void AddBackgroundWorkCounters(ThreadBackgroundWorkSnapshot snapshot) {
            var verification = 0;
            var investigation = 0;
            var normalization = 0;
            var enrichment = 0;
            var highPriority = 0;
            for (var i = 0; i < snapshot.Items.Length; i++) {
                var item = snapshot.Items[i];
                if (string.Equals(item.State, BackgroundWorkStateCompleted, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                switch (ToolHandoffFollowUpKinds.Normalize(item.FollowUpKind)) {
                    case ToolHandoffFollowUpKinds.Verification:
                        verification++;
                        break;
                    case ToolHandoffFollowUpKinds.Investigation:
                        investigation++;
                        break;
                    case ToolHandoffFollowUpKinds.Normalization:
                        normalization++;
                        break;
                    case ToolHandoffFollowUpKinds.Enrichment:
                        enrichment++;
                        break;
                }

                if (ToolHandoffFollowUpPriorities.Normalize(item.FollowUpPriority) >= ToolHandoffFollowUpPriorities.High) {
                    highPriority++;
                }
            }

            Add("background_follow_up_verification_active", verification);
            Add("background_follow_up_investigation_active", investigation);
            Add("background_follow_up_normalization_active", normalization);
            Add("background_follow_up_enrichment_active", enrichment);
            Add("background_follow_up_high_priority_active", highPriority);
        }
    }

    private static AutonomyTelemetryDto BuildAutonomyTelemetrySummary(
        int toolRounds,
        int projectionFallbackCount,
        IReadOnlyList<ToolErrorMetricDto>? toolErrors,
        IReadOnlyList<TurnCounterMetricDto>? autonomyCounters,
        bool completed) {
        var recoveryEvents = Math.Max(0, projectionFallbackCount);

        if (toolErrors is { Count: > 0 }) {
            recoveryEvents += toolErrors.Sum(static metric => Math.Max(0, metric.Count));
        }

        if (autonomyCounters is { Count: > 0 }) {
            recoveryEvents += autonomyCounters
                .Where(static counter => !IsBackgroundFollowUpAutonomyCounter(counter.Name))
                .Sum(static counter => Math.Max(0, counter.Count));
        }

        return new AutonomyTelemetryDto {
            AutonomyDepth = Math.Max(0, toolRounds),
            RecoveryEvents = recoveryEvents,
            CompletionRate = completed ? 1.0d : 0.0d
        };
    }

    private static bool IsBackgroundFollowUpAutonomyCounter(string? name) {
        return (name ?? string.Empty).StartsWith("background_follow_up_", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<ToolErrorMetricDto> BuildToolErrorMetrics(
        IReadOnlyList<ToolCallDto> calls,
        IReadOnlyList<ToolOutputDto> outputs) {
        if (calls.Count == 0 || outputs.Count == 0) {
            return Array.Empty<ToolErrorMetricDto>();
        }

        var nameByCallId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < calls.Count; i++) {
            var call = calls[i];
            var callId = (call.CallId ?? string.Empty).Trim();
            var toolName = (call.Name ?? string.Empty).Trim();
            if (callId.Length == 0 || toolName.Length == 0) {
                continue;
            }

            nameByCallId[callId] = toolName;
        }

        if (nameByCallId.Count == 0) {
            return Array.Empty<ToolErrorMetricDto>();
        }

        var counts = new Dictionary<(string ToolName, string ErrorCode), int>();
        for (var i = 0; i < outputs.Count; i++) {
            var output = outputs[i];
            var callId = (output.CallId ?? string.Empty).Trim();
            if (callId.Length == 0 || !nameByCallId.TryGetValue(callId, out var toolName)) {
                continue;
            }

            var errorCode = NormalizeToolErrorCode(output);
            if (errorCode.Length == 0) {
                continue;
            }

            var key = (toolName, errorCode);
            counts.TryGetValue(key, out var count);
            counts[key] = count + 1;
        }

        if (counts.Count == 0) {
            return Array.Empty<ToolErrorMetricDto>();
        }

        return counts
            .Select(pair => new ToolErrorMetricDto {
                ToolName = pair.Key.ToolName,
                ErrorCode = pair.Key.ErrorCode,
                Count = pair.Value
            })
            .OrderByDescending(metric => metric.Count)
            .ThenBy(metric => metric.ToolName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(metric => metric.ErrorCode, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string NormalizeToolErrorCode(ToolOutputDto output) {
        var errorCode = (output.ErrorCode ?? string.Empty).Trim();
        if (errorCode.Length > 0) {
            return errorCode;
        }

        if (output.Ok is false || !string.IsNullOrWhiteSpace(output.Error)) {
            return "tool_error";
        }

        return string.Empty;
    }

    internal static string AppendTurnCompletionNotice(string text, TurnInfo turn) {
        var status = (turn.Status ?? string.Empty).Trim();
        if (status.Length == 0 || string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)) {
            return text;
        }

        var reason = ResolveTurnCompletionReason(turn);
        var details = reason.Length == 0
            ? $"status '{status}'"
            : $"status '{status}' (reason: {reason})";
        var notice = reason is "length" or "max_tokens" or "max_output_tokens"
            ? "Partial response: the model ran out of room before it finished. Ask for less at once, or load the model with a larger context."
            : $"Partial response: the model stopped with {details}.";

        var body = (text ?? string.Empty).TrimEnd();
        if (body.Length == 0) {
            return notice;
        }

        if (body.IndexOf("Partial response:", StringComparison.OrdinalIgnoreCase) >= 0) {
            return body;
        }

        return body + Environment.NewLine + Environment.NewLine + notice;
    }

    private static bool ShouldEmitInterimResultSnapshot(string assistantDraft) {
        var draft = (assistantDraft ?? string.Empty).Trim();
        if (draft.Length < 48 || draft.Length > 6_000) {
            return false;
        }

        if (draft.Contains(ExecutionContractMarker, StringComparison.OrdinalIgnoreCase)
            || draft.Contains(ExecutionWatchdogMarker, StringComparison.OrdinalIgnoreCase)
            || draft.Contains(ResponseReviewMarker, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        return true;
    }

    private static string ResolveTurnCompletionReason(TurnInfo turn) {
        try {
            var response = turn.Raw.GetObject("response");
            if (response is null) {
                return (turn.Raw.GetString("finish_reason") ?? string.Empty).Trim();
            }

            var incompleteDetails = response.GetObject("incomplete_details");
            var reason = (incompleteDetails?.GetString("reason") ?? string.Empty).Trim();
            if (reason.Length > 0) {
                return reason;
            }

            return (response.GetString("status_details") ?? string.Empty).Trim();
        } catch {
            return string.Empty;
        }
    }

    private static IReadOnlyList<ToolDefinition> SanitizeToolDefinitions(IReadOnlyList<ToolDefinition> definitions) {
        if (definitions.Count == 0) {
            return Array.Empty<ToolDefinition>();
        }

        var sanitized = new List<ToolDefinition>(definitions.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < definitions.Count; i++) {
            var definition = definitions[i];
            if (definition is null) {
                continue;
            }

            var normalizedName = (definition.Name ?? string.Empty).Trim();
            if (normalizedName.Length == 0 || !seen.Add(normalizedName)) {
                continue;
            }

            sanitized.Add(definition);
        }

        return sanitized.Count == 0 ? Array.Empty<ToolDefinition>() : sanitized;
    }

    private static IReadOnlyList<ToolDefinition> ApplyToolExposureOverrides(
        IReadOnlyList<ToolDefinition> definitions,
        string[]? enabledTools,
        string[]? disabledTools,
        string[]? enabledPackIds,
        string[]? disabledPackIds,
        ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definitions.Count == 0) {
            return Array.Empty<ToolDefinition>();
        }

        var enabledSpecified = enabledTools is not null;
        var enabledPacksSpecified = enabledPackIds is not null;
        var enabled = NormalizeToolNameSet(enabledTools);
        var disabled = NormalizeToolNameSet(disabledTools);
        var enabledPacks = NormalizePackIdSet(enabledPackIds);
        var disabledPacks = NormalizePackIdSet(disabledPackIds);
        if (!enabledSpecified
            && !enabledPacksSpecified
            && (disabled is null || disabled.Count == 0)
            && (disabledPacks is null || disabledPacks.Count == 0)) {
            return definitions;
        }
        if (enabledSpecified && (enabled is null || enabled.Count == 0)) {
            return Array.Empty<ToolDefinition>();
        }
        if (enabledPacksSpecified && (enabledPacks is null || enabledPacks.Count == 0)) {
            return Array.Empty<ToolDefinition>();
        }

        var filtered = new List<ToolDefinition>(definitions.Count);
        for (var i = 0; i < definitions.Count; i++) {
            var definition = definitions[i];
            if (definition is null) {
                continue;
            }

            var normalizedName = (definition.Name ?? string.Empty).Trim();
            if (normalizedName.Length == 0) {
                continue;
            }

            if (enabledSpecified && !enabled!.Contains(normalizedName)) {
                continue;
            }

            // An alias is another way to call the same tool.
            if (disabled is { Count: > 0 } && (disabled.Contains(normalizedName) || disabled.Contains(definition.CanonicalName))) {
                continue;
            }

            if (enabledPacksSpecified || disabledPacks is { Count: > 0 }) {
                var packId = ResolveToolPackId(definition, toolOrchestrationCatalog);
                if (enabledPacksSpecified && (packId.Length == 0 || !enabledPacks!.Contains(packId))) {
                    continue;
                }

                if (disabledPacks is { Count: > 0 } && packId.Length > 0 && disabledPacks.Contains(packId)) {
                    continue;
                }
            }

            filtered.Add(definition);
        }

        return filtered.Count == 0 ? Array.Empty<ToolDefinition>() : filtered;
    }

    private static HashSet<string>? NormalizeToolNameSet(string[]? toolNames) {
        if (toolNames is null) {
            return null;
        }

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < toolNames.Length; i++) {
            var name = (toolNames[i] ?? string.Empty).Trim();
            if (name.Length > 0) {
                normalized.Add(name);
            }
        }

        return normalized;
    }

    private static HashSet<string>? NormalizePackIdSet(string[]? packIds) {
        if (packIds is null) {
            return null;
        }

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < packIds.Length; i++) {
            var packId = ToolPackBootstrap.NormalizePackId(packIds[i]);
            if (packId.Length > 0) {
                normalized.Add(packId);
            }
        }

        return normalized;
    }

    private static string ResolveToolPackId(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetPackId(definition.Name, out var catalogPackId)
            && catalogPackId.Length > 0) {
            return catalogPackId;
        }

        return ToolPackBootstrap.NormalizePackId(definition.Routing?.PackId);
    }

    private async Task<(IReadOnlyList<ToolDefinition> Definitions, List<ToolRoutingInsight> Insights)> SelectWeightedToolSubsetAsync(
        IntelligenceXClient client,
        string threadId,
        IReadOnlyList<ToolDefinition> definitions,
        string requestText,
        int? maxCandidateTools,
        string? model,
        CancellationToken cancellationToken) {
        if (definitions.Count <= 12) {
            return (definitions, new List<ToolRoutingInsight>());
        }

        var userRequest = ExtractPrimaryUserRequest(requestText);
        var limit = ResolveMaxCandidateToolsLimit(maxCandidateTools, definitions.Count);
        if (limit >= definitions.Count) {
            return (definitions, new List<ToolRoutingInsight>());
        }

        if (ShouldSkipWeightedRouting(userRequest)) {
            return (definitions, new List<ToolRoutingInsight>());
        }

        if (ExceedsLocalContext(definitions, model)) {
            var picked = await PickToolsForLocalContextAsync(client, threadId, definitions, requestText, limit, model, cancellationToken)
                .ConfigureAwait(false);
            return (picked, BuildModelRoutingInsights(picked, plannedCount: picked.Count));
        }

        var plannerRequestText = BuildPlannerContextAugmentedRequest(threadId, requestText, definitions);
        var plannerCandidates = BuildModelPlannerCandidates(definitions, plannerRequestText, limit, _toolOrchestrationCatalog);
        var planned = await TrySelectToolsViaModelPlannerAsync(client, threadId, plannerRequestText, plannerCandidates, limit, cancellationToken, model)
            .ConfigureAwait(false);
        if (planned.Count > 0) {
            var selected = EnsureMinimumToolSelection(userRequest, definitions, planned, limit);
            if (selected.Count > 0 && selected.Count < definitions.Count) {
                var plannerInsights = BuildModelRoutingInsights(selected, plannedCount: planned.Count);
                return (selected, plannerInsights);
            }
        }

        var fallback = SelectWeightedToolSubset(definitions, userRequest, maxCandidateTools, out var fallbackInsights);
        return (fallback, fallbackInsights);
    }

    private IReadOnlyList<ToolDefinition> BuildModelPlannerCandidates(
        IReadOnlyList<ToolDefinition> definitions,
        string requestText,
        int limit,
        ToolOrchestrationCatalog toolOrchestrationCatalog) {
        if (definitions.Count <= 64) {
            return definitions;
        }

        var minCandidateLimit = Math.Max(24, limit);
        var candidateLimit = Math.Clamp(Math.Max(limit * 3, minCandidateLimit), minCandidateLimit, Math.Min(definitions.Count, 96));
        var focusTokens = ResolveWeightedRoutingFocusTokens(requestText, Array.Empty<string>());
        _ = TryReadPlannerContextFromRequestText(requestText, out var plannerContext);
        var (derivedHandoffTargetPackIds, derivedHandoffTargetToolNames) =
            DerivePlannerHandoffTargetsFromContext(plannerContext, toolOrchestrationCatalog);
        var preferredToolNames = new HashSet<string>(plannerContext.PreferredToolNames, StringComparer.OrdinalIgnoreCase);
        var handoffTargetToolNames = new HashSet<string>(
            plannerContext.HandoffTargetToolNames.Concat(derivedHandoffTargetToolNames),
            StringComparer.OrdinalIgnoreCase);
        var preferredPackIds = new HashSet<string>(plannerContext.PreferredPackIds, StringComparer.OrdinalIgnoreCase);
        MergeDeferredPlannerPreferenceHints(requestText, preferredPackIds, preferredToolNames);
        var preferredDeferredWorkCapabilityIds = new HashSet<string>(
            plannerContext.PreferredDeferredWorkCapabilityIds
                .Select(static capabilityId => NormalizeDeferredWorkCapabilityId(capabilityId))
                .Where(static capabilityId => capabilityId.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (var packId in ResolvePackIdsForDeferredWorkCapabilityPreferences(preferredDeferredWorkCapabilityIds)) {
            preferredPackIds.Add(packId);
        }
        var handoffTargetPackIds = new HashSet<string>(
            plannerContext.HandoffTargetPackIds.Concat(derivedHandoffTargetPackIds),
            StringComparer.OrdinalIgnoreCase);
        var prefersRemoteCapableTools = HasRemoteHostRoutingHint(requestText, plannerContext);
        var mutatingActionSelected = TryReadActionSelectionIntent(requestText, out _, out var actionSelectionMutability)
                                     && actionSelectionMutability == ActionMutability.Mutating;
        var prefersCrossPackContinuation =
            handoffTargetPackIds.Count > 0
            || handoffTargetToolNames.Count > 0
            || plannerContext.StructuredNextActionSourceToolNames.Length > 0
            || plannerContext.ContinuationSourceTool.Length > 0;
        var prefersEnvironmentBootstrap = ShouldPreferEnvironmentBootstrap(
            plannerContext,
            preferredPackIds,
            preferredToolNames,
            handoffTargetPackIds,
            handoffTargetToolNames);
        var prefersSetupAwareTools = ShouldPreferSetupAwareTools(
            plannerContext,
            preferredPackIds,
            preferredToolNames,
            handoffTargetPackIds,
            handoffTargetToolNames);
        var helperDemandByToolName = BuildContractHelperDemandByToolName(
            definitions,
            toolOrchestrationCatalog,
            preferredToolNames,
            handoffTargetToolNames,
            preferredPackIds,
            handoffTargetPackIds);
        var exactTargetToolNames = BuildExactContractTargetToolNameSet(preferredToolNames, handoffTargetToolNames);
        var suppressibleExactTargetPackIds = ResolveExactTargetPackIdsWithoutRequiredHelpers(
            definitions,
            toolOrchestrationCatalog,
            exactTargetToolNames);
        if (focusTokens.Length == 0) {
            if (preferredToolNames.Count == 0
                && handoffTargetToolNames.Count == 0
                && preferredPackIds.Count == 0
                && handoffTargetPackIds.Count == 0) {
                return SelectDeterministicToolSubset(definitions, candidateLimit, toolOrchestrationCatalog);
            }

            return SelectContractAwareDeterministicSubset(
                definitions,
                candidateLimit,
                toolOrchestrationCatalog,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds,
                helperDemandByToolName,
                suppressibleExactTargetPackIds);
        }

        var scored = new List<(ToolDefinition Definition, int Priority, int ContractPriority, int FocusHits, string SearchText)>(definitions.Count);
        for (var i = 0; i < definitions.Count; i++) {
            var definition = definitions[i];
            var searchText = BuildToolRoutingSearchText(definition);
            var focusHits = 0;
            var priority = 0;
            var toolName = (definition.Name ?? string.Empty).Trim();
            var packId = ResolveToolPackId(definition, toolOrchestrationCatalog);
            var contractTargeted = ToolMatchesPlannerContractTargets(
                toolName,
                packId,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds);
            if (preferredToolNames.Contains(toolName)) {
                priority += 1000;
            }
            if (handoffTargetToolNames.Contains(toolName)) {
                priority += 800;
            }
            if (preferredPackIds.Contains(packId)) {
                priority += 400;
            }
            if (PackMatchesDeferredWorkCapabilityPreference(packId, preferredDeferredWorkCapabilityIds)) {
                priority += PlannerDeferredWorkCapabilityPriorityBoost;
            }
            if (handoffTargetPackIds.Contains(packId)) {
                priority += 200;
            }
            if (prefersRemoteCapableTools && ToolSupportsRemoteHostTargeting(definition, toolOrchestrationCatalog)) {
                priority += PlannerRemoteCapablePriorityBoost;
            }
            if (prefersCrossPackContinuation && ToolSupportsCrossPackHandoff(definition, toolOrchestrationCatalog)) {
                priority += PlannerCrossPackContinuationPriorityBoost;
            }
            if (prefersEnvironmentBootstrap
                && ToolSupportsEnvironmentDiscovery(definition, toolOrchestrationCatalog)
                && ToolMatchesPlannerContractTargets(toolName, packId, preferredToolNames, handoffTargetToolNames, preferredPackIds, handoffTargetPackIds)) {
                priority += PlannerEnvironmentDiscoverPriorityBoost;
            }
            if (prefersSetupAwareTools
                && ToolIsSetupAware(definition, toolOrchestrationCatalog)
                && contractTargeted) {
                priority += PlannerSetupAwarePriorityBoost;
            }
            if (contractTargeted && ToolIsPackPreferredEntryTool(definition, toolOrchestrationCatalog)) {
                priority += PlannerPackPreferredEntryPriorityBoost;
            }
            if (prefersRemoteCapableTools
                && contractTargeted
                && ToolIsPackPreferredProbeTool(definition, toolOrchestrationCatalog)) {
                priority += PlannerPackPreferredProbePriorityBoost;
            }
            var packRecipeCount = GetPackRecommendedRecipeCount(definition, toolOrchestrationCatalog);
            if (contractTargeted && packRecipeCount > 0) {
                priority += Math.Min(PlannerPackRecipePriorityMaxBoost, packRecipeCount * PlannerPackRecipePriorityStep);
            }
            if (mutatingActionSelected
                && ToolIsWriteCapable(definition, toolOrchestrationCatalog)) {
                priority += PlannerStructuredMutatingActionPriorityBoost;
            }
            if (helperDemandByToolName.TryGetValue(toolName, out var helperDemand) && helperDemand > 0) {
                priority += Math.Min(PlannerContractHelperPriorityMaxBoost, helperDemand * PlannerContractHelperPriorityStep);
            }
            if (!mutatingActionSelected
                && !contractTargeted
                && ToolIsWriteCapable(definition, toolOrchestrationCatalog)) {
                priority -= PlannerWriteFollowUpPriorityPenalty;
            }
            if (!contractTargeted
                && ToolRequiresAuthentication(definition, toolOrchestrationCatalog)
                && ResolveProbeToolName(definition, toolOrchestrationCatalog).Length > 0) {
                priority -= PlannerAuthFollowUpPriorityPenalty;
            }
            var contractPriority = GetPlannerContractTargetDeterministicPriority(
                definition,
                toolOrchestrationCatalog,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds);
            if (ShouldSuppressRedundantSiblingHelperTool(
                    definition,
                    toolOrchestrationCatalog,
                    exactTargetToolNames,
                    helperDemandByToolName,
                    suppressibleExactTargetPackIds)) {
                continue;
            }
            for (var t = 0; t < focusTokens.Length; t++) {
                var token = focusTokens[t];
                if (token.Length == 0) {
                    continue;
                }

                if (searchText.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) {
                    focusHits++;
                }
            }

            scored.Add((definition, priority, contractPriority, focusHits, searchText));
        }

        scored.Sort(static (left, right) => {
            var priorityCompare = right.Priority.CompareTo(left.Priority);
            if (priorityCompare != 0) {
                return priorityCompare;
            }

            var contractCompare = right.ContractPriority.CompareTo(left.ContractPriority);
            if (contractCompare != 0) {
                return contractCompare;
            }

            var hitCompare = right.FocusHits.CompareTo(left.FocusHits);
            if (hitCompare != 0) {
                return hitCompare;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(left.Definition.Name, right.Definition.Name);
        });

        var selected = new List<ToolDefinition>(candidateLimit);
        var selectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < scored.Count && selected.Count < candidateLimit; i++) {
            if (scored[i].Priority <= 0 && scored[i].FocusHits <= 0) {
                break;
            }

            var definition = scored[i].Definition;
            var name = (definition.Name ?? string.Empty).Trim();
            if (name.Length == 0 || !selectedNames.Add(name)) {
                continue;
            }

            selected.Add(definition);
        }

        if (selected.Count >= candidateLimit) {
            return selected;
        }

        var deterministicBackfill = SelectDeterministicToolSubset(definitions, candidateLimit, toolOrchestrationCatalog);
        for (var i = 0; i < deterministicBackfill.Count && selected.Count < candidateLimit; i++) {
            var definition = deterministicBackfill[i];
            var name = (definition.Name ?? string.Empty).Trim();
            if (name.Length == 0
                || !selectedNames.Add(name)
                || ShouldSuppressRedundantSiblingHelperTool(
                    definition,
                    toolOrchestrationCatalog,
                    exactTargetToolNames,
                    helperDemandByToolName,
                    suppressibleExactTargetPackIds)) {
                continue;
            }

            selected.Add(definition);
        }

        return selected.Count == 0 ? Array.Empty<ToolDefinition>() : selected;
    }

    private IReadOnlyList<ToolDefinition> SelectWeightedToolSubset(IReadOnlyList<ToolDefinition> definitions, string requestText, int? maxCandidateTools,
        out List<ToolRoutingInsight> insights) {
        insights = new List<ToolRoutingInsight>();
        if (definitions.Count <= 12) {
            return definitions;
        }

        var userRequest = ExtractPrimaryUserRequest(requestText);
        var limit = ResolveMaxCandidateToolsLimit(maxCandidateTools, definitions.Count);
        if (limit >= definitions.Count) {
            return definitions;
        }

        if (ShouldSkipWeightedRouting(userRequest)) {
            return definitions;
        }

        var explicitRequestedToolNames = BuildExplicitRequestedToolNameSet(userRequest);
        var routingTokens = TokenizeRoutingTokens(userRequest, maxTokens: 16);
        var focusTokens = ResolveWeightedRoutingFocusTokens(requestText, routingTokens);
        _ = TryReadPlannerContextFromRequestText(requestText, out var plannerContext);
        var (derivedHandoffTargetPackIds, derivedHandoffTargetToolNames) =
            DerivePlannerHandoffTargetsFromContext(plannerContext, _toolOrchestrationCatalog);
        var preferredToolNames = new HashSet<string>(plannerContext.PreferredToolNames, StringComparer.OrdinalIgnoreCase);
        var handoffTargetToolNames = new HashSet<string>(
            plannerContext.HandoffTargetToolNames.Concat(derivedHandoffTargetToolNames),
            StringComparer.OrdinalIgnoreCase);
        var preferredPackIds = new HashSet<string>(plannerContext.PreferredPackIds, StringComparer.OrdinalIgnoreCase);
        MergeDeferredPlannerPreferenceHints(requestText, preferredPackIds, preferredToolNames);
        var preferredDeferredWorkCapabilityIds = new HashSet<string>(
            plannerContext.PreferredDeferredWorkCapabilityIds
                .Select(static capabilityId => NormalizeDeferredWorkCapabilityId(capabilityId))
                .Where(static capabilityId => capabilityId.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        foreach (var packId in ResolvePackIdsForDeferredWorkCapabilityPreferences(preferredDeferredWorkCapabilityIds)) {
            preferredPackIds.Add(packId);
        }
        var handoffTargetPackIds = new HashSet<string>(
            plannerContext.HandoffTargetPackIds.Concat(derivedHandoffTargetPackIds),
            StringComparer.OrdinalIgnoreCase);
        var prefersRemoteCapableTools = HasRemoteHostRoutingHint(requestText, plannerContext);
        var mutatingActionSelected = TryReadActionSelectionIntent(requestText, out _, out var actionSelectionMutability)
                                     && actionSelectionMutability == ActionMutability.Mutating;
        var prefersCrossPackContinuation =
            handoffTargetPackIds.Count > 0
            || handoffTargetToolNames.Count > 0
            || plannerContext.StructuredNextActionSourceToolNames.Length > 0
            || plannerContext.ContinuationSourceTool.Length > 0;
        var prefersEnvironmentBootstrap = ShouldPreferEnvironmentBootstrap(
            plannerContext,
            preferredPackIds,
            preferredToolNames,
            handoffTargetPackIds,
            handoffTargetToolNames);
        var prefersSetupAwareTools = ShouldPreferSetupAwareTools(
            plannerContext,
            preferredPackIds,
            preferredToolNames,
            handoffTargetPackIds,
            handoffTargetToolNames);
        var helperDemandByToolName = BuildContractHelperDemandByToolName(
            definitions,
            _toolOrchestrationCatalog,
            preferredToolNames,
            handoffTargetToolNames,
            preferredPackIds,
            handoffTargetPackIds);
        var exactTargetToolNames = BuildExactContractTargetToolNameSet(preferredToolNames, handoffTargetToolNames);
        var suppressibleExactTargetPackIds = ResolveExactTargetPackIdsWithoutRequiredHelpers(
            definitions,
            _toolOrchestrationCatalog,
            exactTargetToolNames);
        var routingTokenSupport = routingTokens.Length == 0 ? Array.Empty<int>() : new int[routingTokens.Length];
        var focusTokenSupport = focusTokens.Length == 0 ? Array.Empty<int>() : new int[focusTokens.Length];
        string[]? toolSearchTexts = null;
        if (routingTokens.Length > 0 || focusTokens.Length > 0) {
            toolSearchTexts = new string[definitions.Count];
            for (var i = 0; i < definitions.Count; i++) {
                toolSearchTexts[i] = BuildToolRoutingSearchText(definitions[i]);
            }

            for (var t = 0; t < routingTokens.Length; t++) {
                var token = routingTokens[t];
                if (token.Length == 0) {
                    continue;
                }

                var support = 0;
                for (var i = 0; i < toolSearchTexts.Length; i++) {
                    if (toolSearchTexts[i].IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) {
                        support++;
                    }
                }

                routingTokenSupport[t] = support;
            }

            for (var t = 0; t < focusTokens.Length; t++) {
                var token = focusTokens[t];
                if (token.Length == 0) {
                    continue;
                }

                var support = 0;
                for (var i = 0; i < toolSearchTexts.Length; i++) {
                    if (toolSearchTexts[i].IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) {
                        support++;
                    }
                }

                focusTokenSupport[t] = support;
            }
        }

        // Tokens that show up in most tools are noise (ex: "get", "list"). Filter them out per-turn.
        var maxTokenSupport = Math.Max(1, (int)Math.Ceiling(definitions.Count * 0.55d));

        var scored = new List<ToolScore>(definitions.Count);
        var hasSignal = false;
        for (var i = 0; i < definitions.Count; i++) {
            var definition = definitions[i];
            var score = 0d;
            var tokenHits = 0;
            var focusTokenHits = 0;
            var explicitToolMatch = IsExplicitRequestedToolMatch(definition.Name, explicitRequestedToolNames);
            var directNameMatch = userRequest.IndexOf(definition.Name, StringComparison.OrdinalIgnoreCase) >= 0;
            var packId = ResolveToolPackId(definition, _toolOrchestrationCatalog);
            var contractTargeted = ToolMatchesPlannerContractTargets(
                definition.Name,
                packId,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds);
            if (explicitToolMatch) {
                score += 9d;
            }
            if (directNameMatch) {
                score += 6d;
            }
            if (preferredToolNames.Contains(definition.Name)) {
                score += 10d;
            }
            if (handoffTargetToolNames.Contains(definition.Name)) {
                score += 8d;
            }
            if (preferredPackIds.Contains(packId)) {
                score += 4d;
            }
            if (PackMatchesDeferredWorkCapabilityPreference(packId, preferredDeferredWorkCapabilityIds)) {
                score += WeightedRoutingDeferredWorkCapabilityScoreBoost;
            }
            if (handoffTargetPackIds.Contains(packId)) {
                score += 3d;
            }
            var remoteCapableBoost = prefersRemoteCapableTools && ToolSupportsRemoteHostTargeting(definition, _toolOrchestrationCatalog)
                ? WeightedRoutingRemoteCapableScoreBoost
                : 0d;
            score += remoteCapableBoost;
            var crossPackContinuationBoost = prefersCrossPackContinuation && ToolSupportsCrossPackHandoff(definition, _toolOrchestrationCatalog)
                ? WeightedRoutingCrossPackContinuationScoreBoost
                : 0d;
            score += crossPackContinuationBoost;
            var environmentDiscoverBoost =
                prefersEnvironmentBootstrap
                && ToolSupportsEnvironmentDiscovery(definition, _toolOrchestrationCatalog)
                && ToolMatchesPlannerContractTargets(definition.Name, packId, preferredToolNames, handoffTargetToolNames, preferredPackIds, handoffTargetPackIds)
                    ? WeightedRoutingEnvironmentDiscoverScoreBoost
                    : 0d;
            score += environmentDiscoverBoost;
            var setupAwareBoost =
                prefersSetupAwareTools
                && ToolIsSetupAware(definition, _toolOrchestrationCatalog)
                && contractTargeted
                    ? WeightedRoutingSetupAwareScoreBoost
                    : 0d;
            score += setupAwareBoost;
            var packPreferredEntryBoost =
                contractTargeted && ToolIsPackPreferredEntryTool(definition, _toolOrchestrationCatalog)
                    ? WeightedRoutingPackPreferredEntryScoreBoost
                    : 0d;
            score += packPreferredEntryBoost;
            var packPreferredProbeBoost =
                prefersRemoteCapableTools
                && contractTargeted
                && ToolIsPackPreferredProbeTool(definition, _toolOrchestrationCatalog)
                    ? WeightedRoutingPackPreferredProbeScoreBoost
                    : 0d;
            score += packPreferredProbeBoost;
            var packRecipeCount = GetPackRecommendedRecipeCount(definition, _toolOrchestrationCatalog);
            var packRecipeBoost =
                contractTargeted && packRecipeCount > 0
                    ? Math.Min(WeightedRoutingPackRecipeScoreMaxBoost, packRecipeCount * WeightedRoutingPackRecipeScoreStep)
                    : 0d;
            score += packRecipeBoost;
            var normalizedToolName = NormalizeToolNameForAnswerPlan(definition.Name);
            var contractHelperBoost = helperDemandByToolName.TryGetValue(normalizedToolName, out var helperDemand) && helperDemand > 0
                ? Math.Min(WeightedRoutingContractHelperScoreMaxBoost, helperDemand * WeightedRoutingContractHelperScoreStep)
                : 0d;
            score += contractHelperBoost;
            if (mutatingActionSelected
                && ToolIsWriteCapable(definition, _toolOrchestrationCatalog)) {
                score += WeightedRoutingStructuredMutatingActionScoreBoost;
            }
            var writeFollowUpPenalty =
                !mutatingActionSelected
                && !explicitToolMatch
                && !directNameMatch
                && !contractTargeted
                && ToolIsWriteCapable(definition, _toolOrchestrationCatalog)
                    ? WeightedRoutingWriteFollowUpScorePenalty
                    : 0d;
            score -= writeFollowUpPenalty;
            var authFollowUpPenalty =
                !explicitToolMatch
                && !directNameMatch
                && !contractTargeted
                && ToolRequiresAuthentication(definition, _toolOrchestrationCatalog)
                && ResolveProbeToolName(definition, _toolOrchestrationCatalog).Length > 0
                    ? WeightedRoutingAuthFollowUpScorePenalty
                    : 0d;
            score -= authFollowUpPenalty;
            if (ShouldSuppressRedundantSiblingHelperTool(
                    definition,
                    _toolOrchestrationCatalog,
                    exactTargetToolNames,
                    helperDemandByToolName,
                    suppressibleExactTargetPackIds)) {
                continue;
            }

            if (routingTokens.Length > 0) {
                var searchText = toolSearchTexts?[i] ?? BuildToolRoutingSearchText(definition);
                for (var t = 0; t < routingTokens.Length; t++) {
                    if (routingTokenSupport[t] > maxTokenSupport) {
                        continue;
                    }

                    var token = routingTokens[t];
                    if (token.Length == 0) {
                        continue;
                    }

                    if (searchText.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) {
                        tokenHits++;
                    }
                }

                if (tokenHits > 0) {
                    score += tokenHits * 1.25d;
                }
            }

            if (focusTokens.Length > 0) {
                var searchText = toolSearchTexts?[i] ?? BuildToolRoutingSearchText(definition);
                for (var t = 0; t < focusTokens.Length; t++) {
                    if (focusTokenSupport[t] > maxTokenSupport) {
                        continue;
                    }

                    var token = focusTokens[t];
                    if (token.Length == 0) {
                        continue;
                    }

                    if (searchText.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) {
                        focusTokenHits++;
                    }
                }

                if (focusTokenHits > 0) {
                    score += focusTokenHits * WeightedRoutingFocusTokenScore;
                }
            }

            var adjustment = ReadToolRoutingAdjustment(definition.Name);
            score += adjustment;
            if (score > 0.01d) {
                hasSignal = true;
            }

            scored.Add(new ToolScore(
                Definition: definition,
                Score: score,
                DirectNameMatch: directNameMatch,
                ExplicitToolMatch: explicitToolMatch,
                TokenHits: tokenHits,
                FocusTokenHits: focusTokenHits,
                Adjustment: adjustment,
                RemoteCapableBoost: remoteCapableBoost,
                CrossPackContinuationBoost: crossPackContinuationBoost,
                EnvironmentDiscoverBoost: environmentDiscoverBoost,
                SetupAwareBoost: setupAwareBoost,
                PackPreferredBoost: packPreferredEntryBoost + packPreferredProbeBoost + packRecipeBoost,
                ContractHelperBoost: contractHelperBoost,
                WriteFollowUpPenalty: writeFollowUpPenalty,
                AuthFollowUpPenalty: authFollowUpPenalty));
        }

        if (!hasSignal) {
            return SelectContractAwareDeterministicSubset(
                definitions,
                limit,
                _toolOrchestrationCatalog,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds,
                helperDemandByToolName,
                suppressibleExactTargetPackIds);
        }

        scored.Sort(static (a, b) => {
            var scoreCompare = b.Score.CompareTo(a.Score);
            if (scoreCompare != 0) {
                return scoreCompare;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(a.Definition.Name, b.Definition.Name);
        });

        if (scored[0].Score < 1d) {
            return SelectContractAwareDeterministicSubset(
                definitions,
                limit,
                _toolOrchestrationCatalog,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds,
                helperDemandByToolName,
                suppressibleExactTargetPackIds);
        }

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedDefs = new List<ToolDefinition>(Math.Min(limit, definitions.Count));
        for (var i = 0; i < scored.Count && selectedDefs.Count < limit; i++) {
            var definition = scored[i].Definition;
            if (!selected.Add(definition.Name)) {
                continue;
            }
            selectedDefs.Add(definition);
        }

        if (selectedDefs.Count == 0) {
            return SelectDeterministicToolSubset(definitions, limit, _toolOrchestrationCatalog);
        }

        var selectionDiagnostics = ResolveWeightedRoutingSelectionDiagnostics(scored, limit, definitions.Count);
        var minSelection = selectionDiagnostics.EffectiveMinSelection;
        if (selectedDefs.Count < minSelection) {
            for (var i = selectedDefs.Count; i < scored.Count && selectedDefs.Count < minSelection; i++) {
                var definition = scored[i].Definition;
                if (!selected.Add(definition.Name)) {
                    continue;
                }
                selectedDefs.Add(definition);
            }
        }

        selectedDefs = EnsureContractTargetedToolSelection(
            selectedDefs,
            scored,
            limit,
            _toolOrchestrationCatalog,
            preferredToolNames,
            handoffTargetToolNames,
            preferredPackIds,
            handoffTargetPackIds).ToList();
        selectedDefs = TrimRedundantSiblingHelperTools(
            selectedDefs,
            definitions,
            limit,
            _toolOrchestrationCatalog,
            exactTargetToolNames,
            helperDemandByToolName,
            suppressibleExactTargetPackIds).ToList();

        if (selectedDefs.Count >= definitions.Count) {
            return definitions;
        }

        insights = BuildRoutingInsights(scored, selectedDefs, selectionDiagnostics);
        return selectedDefs;
    }

    private void MergeDeferredPlannerPreferenceHints(
        string requestText,
        ISet<string> preferredPackIds,
        ISet<string> preferredToolNames) {
        ArgumentNullException.ThrowIfNull(preferredPackIds);
        ArgumentNullException.ThrowIfNull(preferredToolNames);

        var deferredHints = ResolveDeferredToolPreferenceHints(
            requestText,
            options: null,
            maxPreferredPackIds: MaxPlannerContextPackIds,
            maxPreferredToolNames: MaxPlannerContextToolNames);
        for (var i = 0; i < deferredHints.PreferredPackIds.Length; i++) {
            var packId = NormalizePackId(deferredHints.PreferredPackIds[i]);
            if (packId.Length > 0) {
                preferredPackIds.Add(packId);
            }
        }

        for (var i = 0; i < deferredHints.PreferredToolNames.Length; i++) {
            var toolName = NormalizeToolNameForAnswerPlan(deferredHints.PreferredToolNames[i]);
            if (toolName.Length > 0) {
                preferredToolNames.Add(toolName);
            }
        }
    }

    private IReadOnlyList<ToolDefinition> OrderToolDefinitionsForPromptExposure(
        IReadOnlyList<ToolDefinition> definitions,
        string requestText) {
        if (definitions is not { Count: > 1 }) {
            return definitions ?? Array.Empty<ToolDefinition>();
        }

        _ = TryReadPlannerContextFromRequestText(requestText, out var plannerContext);
        var (derivedHandoffTargetPackIds, derivedHandoffTargetToolNames) =
            DerivePlannerHandoffTargetsFromContext(plannerContext, _toolOrchestrationCatalog);
        var deferredHints = ResolveDeferredToolPreferenceHints(
            requestText,
            options: null,
            maxPreferredPackIds: MaxPlannerContextPackIds,
            maxPreferredToolNames: MaxPlannerContextToolNames);
        var preferredToolNames = NormalizeDistinctStrings(
            plannerContext.PreferredToolNames.Concat(deferredHints.PreferredToolNames),
            MaxPlannerContextToolNames);
        var handoffTargetToolNames = NormalizeDistinctStrings(
            plannerContext.HandoffTargetToolNames.Concat(derivedHandoffTargetToolNames),
            MaxPlannerContextHandoffTargets);
        var preferredPackIds = NormalizeDistinctStrings(
            plannerContext.PreferredPackIds.Concat(deferredHints.PreferredPackIds),
            MaxPlannerContextPackIds);
        var handoffTargetPackIds = NormalizeDistinctStrings(
            plannerContext.HandoffTargetPackIds.Concat(derivedHandoffTargetPackIds),
            MaxPlannerContextHandoffTargets);
        if (preferredToolNames.Length == 0
            && handoffTargetToolNames.Length == 0
            && preferredPackIds.Length == 0
            && handoffTargetPackIds.Length == 0) {
            return definitions;
        }

        var exactTargetOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void addExactTargets(IReadOnlyList<string> toolNames) {
            for (var i = 0; i < toolNames.Count; i++) {
                var normalizedToolName = NormalizeToolNameForAnswerPlan(toolNames[i]);
                if (normalizedToolName.Length > 0 && !exactTargetOrder.ContainsKey(normalizedToolName)) {
                    exactTargetOrder[normalizedToolName] = exactTargetOrder.Count;
                }
            }
        }

        addExactTargets(handoffTargetToolNames);
        addExactTargets(preferredToolNames);

        var effectiveCatalog = _toolOrchestrationCatalog ?? ToolOrchestrationCatalog.Build(definitions);
        var helperDemandByToolName = BuildContractHelperDemandByToolName(
            definitions,
            effectiveCatalog,
            preferredToolNames,
            handoffTargetToolNames,
            preferredPackIds,
            handoffTargetPackIds);
        var ordered = definitions
            .Select((definition, index) => {
                var normalizedToolName = NormalizeToolNameForAnswerPlan(definition?.Name);
                var packId = ResolveToolPackId(definition!, effectiveCatalog);
                var matchesTargets = ToolMatchesPlannerContractTargets(
                    normalizedToolName,
                    packId,
                    preferredToolNames,
                    handoffTargetToolNames,
                    preferredPackIds,
                    handoffTargetPackIds);
                var exactTargetIndex = exactTargetOrder.TryGetValue(normalizedToolName, out var resolvedIndex)
                    ? resolvedIndex
                    : int.MaxValue;
                return (
                    Definition: definition,
                    Index: index,
                    ExactTargetIndex: exactTargetIndex,
                    MatchesTargets: matchesTargets,
                    HelperDemand: GetContractHelperDemand(normalizedToolName, helperDemandByToolName),
                    DeterministicPriority: GetDeterministicSubsetPriority(definition, effectiveCatalog));
            })
            .OrderBy(static entry => entry.ExactTargetIndex)
            .ThenByDescending(static entry => entry.MatchesTargets)
            .ThenByDescending(static entry => entry.HelperDemand)
            .ThenBy(static entry => entry.DeterministicPriority)
            .ThenBy(static entry => entry.Index)
            .Where(static entry => entry.Definition is not null)
            .Select(static entry => entry.Definition!)
            .ToArray();
        return ordered;
    }

    private IReadOnlyList<ToolDefinition> ExpandToFullToolAvailabilityForPromptExposure(
        string requestText,
        IReadOnlyList<ToolDefinition> fullDefinitions,
        ChatOptions options,
        string? neededToolName = null) {
        ArgumentNullException.ThrowIfNull(fullDefinitions);
        ArgumentNullException.ThrowIfNull(options);

        var needed = fullDefinitions.Where(definition => string.Equals(definition.Name, neededToolName, StringComparison.OrdinalIgnoreCase));
        var orderedDefinitions = OrderToolDefinitionsForPromptExposure(
            KeepToolsWithinLocalContext(fullDefinitions, needed.Concat(options.Tools ?? []), requestText, options.Model),
            requestText);
        options.Tools = orderedDefinitions.Count == 0 ? null : orderedDefinitions;
        options.ToolChoice = orderedDefinitions.Count == 0 ? null : ToolChoice.Auto;
        return orderedDefinitions;
    }

    private ChatOptions CopyChatOptionsWithPromptAwareToolOrdering(
        ChatOptions options,
        string? promptText,
        bool newThreadOverride = false) {
        ArgumentNullException.ThrowIfNull(options);

        var copied = CopyChatOptions(options, newThreadOverride);
        if (string.IsNullOrWhiteSpace(promptText) || copied.Tools is not { Count: > 1 }) {
            return copied;
        }

        copied.Tools = OrderToolDefinitionsForPromptExposure(copied.Tools, promptText!);
        copied.ToolChoice = copied.Tools.Count == 0 ? null : copied.ToolChoice ?? ToolChoice.Auto;
        return copied;
    }

    private string? BuildPromptExposureRoutingMetaPayload(
        IReadOnlyList<ToolDefinition>? definitions,
        string? promptText,
        string strategy) {
        if (definitions is not { Count: > 0 } || string.IsNullOrWhiteSpace(promptText)) {
            return null;
        }

        var promptExposure = BuildRoutingPromptExposureSnapshot(definitions, promptText!);
        return BuildRoutingMetaPayload(
            strategy: string.IsNullOrWhiteSpace(strategy) ? "prompt_exposure" : strategy,
            weightedToolRouting: false,
            executionContractApplies: false,
            usedContinuationSubset: false,
            selectedToolCount: definitions.Count,
            totalToolCount: definitions.Count,
            insightCount: 0,
            plannerInsightsDetected: false,
            requestedMaxCandidateTools: null,
            effectiveMaxCandidateTools: null,
            effectiveContextLength: null,
            contextAwareBudgetApplied: false,
            domainIntentSource: null,
            domainIntentFamily: null,
            weightedAmbiguityWidened: false,
            weightedAmbiguityBaselineSelection: null,
            weightedAmbiguityEffectiveSelection: null,
            weightedAmbiguityClusterSize: null,
            weightedAmbiguitySecondScoreRatio: null,
            promptExposureReordered: promptExposure.Reordered,
            promptExposureToolNames: promptExposure.TopToolNames);
    }

    private async Task<ChatOptions> CopyChatOptionsWithPromptAwareToolOrderingAndEmitStatusAsync(
        StreamWriter writer,
        string requestId,
        string threadId,
        ChatOptions options,
        string? promptText,
        string strategy,
        bool newThreadOverride = false) {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(requestId);
        ArgumentNullException.ThrowIfNull(threadId);

        var payload = BuildPromptExposureRoutingMetaPayload(options.Tools, promptText, strategy);
        var copied = CopyChatOptionsWithPromptAwareToolOrdering(options, promptText, newThreadOverride);
        if (!string.IsNullOrWhiteSpace(payload)) {
            await TryWriteStatusAsync(
                    writer,
                    requestId,
                    threadId,
                    status: ChatStatusCodes.RoutingMeta,
                    message: payload)
                .ConfigureAwait(false);
        }

        return copied;
    }

    private PromptExposureSnapshot BuildRoutingPromptExposureSnapshot(
        IReadOnlyList<ToolDefinition> definitions,
        string requestText) {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(requestText);

        if (definitions.Count == 0) {
            return new PromptExposureSnapshot(
                Reordered: false,
                TopToolNames: Array.Empty<string>());
        }

        var orderedDefinitions = OrderToolDefinitionsForPromptExposure(definitions, requestText);
        var reordered = !HaveEquivalentToolExposureOrder(definitions, orderedDefinitions);
        var topToolNames = orderedDefinitions
            .Select(static definition => (definition?.Name ?? string.Empty).Trim())
            .Where(static name => name.Length > 0)
            .Take(MaxRoutingMetaPromptExposureToolNames)
            .ToArray();
        return new PromptExposureSnapshot(
            Reordered: reordered,
            TopToolNames: topToolNames);
    }

    private static bool HaveEquivalentToolExposureOrder(
        IReadOnlyList<ToolDefinition> left,
        IReadOnlyList<ToolDefinition> right) {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (ReferenceEquals(left, right)) {
            return true;
        }

        if (left.Count != right.Count) {
            return false;
        }

        for (var i = 0; i < left.Count; i++) {
            var leftName = (left[i]?.Name ?? string.Empty).Trim();
            var rightName = (right[i]?.Name ?? string.Empty).Trim();
            if (!string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
        }

        return true;
    }

    private static string[] ResolveWeightedRoutingFocusTokens(string requestText, IReadOnlyList<string> routingTokens) {
        var focusTokens = new List<string>();
        if (TryReadContinuationFocusUnresolvedAskFromWorkingMemoryPrompt(requestText, out var unresolvedAsk)) {
            focusTokens.AddRange(TokenizeRoutingTokens(unresolvedAsk, maxTokens: MaxWeightedRoutingFocusTokens));
        }

        if (TryReadPlannerContextFromRequestText(requestText, out var plannerContext)) {
            if (plannerContext.MissingLiveEvidence.Length > 0) {
                focusTokens.AddRange(TokenizeRoutingTokens(plannerContext.MissingLiveEvidence, maxTokens: MaxWeightedRoutingFocusTokens));
            }

            AddPlannerContextFocusTokens(focusTokens, plannerContext.PreferredPackIds);
            AddPlannerContextFocusTokens(focusTokens, plannerContext.PreferredToolNames);
            AddPlannerContextFocusTokens(focusTokens, plannerContext.PreferredDeferredWorkCapabilityIds);
            AddPlannerContextFocusTokens(focusTokens, plannerContext.StructuredNextActionSourceToolNames);
            AddPlannerContextFocusTokens(focusTokens, plannerContext.HandoffTargetPackIds);
            AddPlannerContextFocusTokens(focusTokens, plannerContext.HandoffTargetToolNames);
            if (plannerContext.StructuredNextActionReason.Length > 0) {
                focusTokens.AddRange(TokenizeRoutingTokens(plannerContext.StructuredNextActionReason, maxTokens: 8));
            }
        }

        var normalizedFocusTokens = NormalizeDistinctStrings(focusTokens, MaxWeightedRoutingFocusTokens);
        if (normalizedFocusTokens.Length == 0) {
            return Array.Empty<string>();
        }

        if (routingTokens.Count == 0) {
            return normalizedFocusTokens;
        }

        var existing = new HashSet<string>(routingTokens, StringComparer.OrdinalIgnoreCase);
        return normalizedFocusTokens
            .Where(existing.Add)
            .ToArray();
    }

    private static void AddPlannerContextFocusTokens(ICollection<string> target, IReadOnlyList<string> values) {
        if (target is null || values is null || values.Count == 0) {
            return;
        }

        for (var i = 0; i < values.Count; i++) {
            var value = (values[i] ?? string.Empty).Trim();
            if (value.Length == 0) {
                continue;
            }

            target.Add(value);
            var tokens = TokenizeRoutingTokens(value, maxTokens: 6);
            for (var t = 0; t < tokens.Length; t++) {
                target.Add(tokens[t]);
            }
        }
    }

    private static bool HasRemoteHostRoutingHint(string requestText, PlannerContextMetadata plannerContext) {
        return !string.IsNullOrWhiteSpace(TryExtractHostHintFromUserRequest(ExtractPrimaryUserRequest(requestText)))
               || !string.IsNullOrWhiteSpace(TryExtractHostHintFromUserRequest(plannerContext.MissingLiveEvidence))
               || !string.IsNullOrWhiteSpace(TryExtractHostHintFromUserRequest(plannerContext.StructuredNextActionReason))
               || !string.IsNullOrWhiteSpace(TryExtractHostHintFromUserRequest(requestText));
    }

    private static (string[] TargetPackIds, string[] TargetToolNames) DerivePlannerHandoffTargetsFromContext(
        PlannerContextMetadata plannerContext,
        ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (toolOrchestrationCatalog is null || toolOrchestrationCatalog.Count == 0) {
            return (Array.Empty<string>(), Array.Empty<string>());
        }

        var sourceToolNames = NormalizeDistinctStrings(
            plannerContext.StructuredNextActionSourceToolNames
                .Concat(new[] { plannerContext.ContinuationSourceTool }),
            MaxPlannerContextHandoffTargets);
        if (sourceToolNames.Length == 0) {
            return (Array.Empty<string>(), Array.Empty<string>());
        }

        var targetPackIds = new List<string>();
        var targetToolNames = new List<string>();
        for (var i = 0; i < sourceToolNames.Length; i++) {
            var sourceToolName = (sourceToolNames[i] ?? string.Empty).Trim();
            if (sourceToolName.Length == 0 || !toolOrchestrationCatalog.TryGetEntry(sourceToolName, out var entry)) {
                continue;
            }

            for (var e = 0; e < entry.HandoffEdges.Count; e++) {
                var edge = entry.HandoffEdges[e];
                var targetPackId = NormalizePackId(edge.TargetPackId);
                if (targetPackId.Length > 0) {
                    targetPackIds.Add(targetPackId);
                }

                var targetToolName = NormalizeToolNameForAnswerPlan(edge.TargetToolName);
                if (targetToolName.Length > 0) {
                    targetToolNames.Add(targetToolName);
                }
            }
        }

        return (
            NormalizeDistinctStrings(targetPackIds, MaxPlannerContextHandoffTargets),
            NormalizeDistinctStrings(targetToolNames, MaxPlannerContextHandoffTargets));
    }

    private static bool ToolSupportsRemoteHostTargeting(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return false;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            return entry.SupportsRemoteHostTargeting
                   || entry.RemoteHostArguments.Count > 0
                   || ToolExecutionScopes.IsRemoteCapable(entry.ExecutionScope);
        }

        var schemaTraits = ToolSchemaTraitProjection.Project(definition);
        return schemaTraits.SupportsRemoteHostTargeting
               || ToolExecutionScopes.IsRemoteCapable(schemaTraits.ExecutionScope);
    }

    private static bool ToolSupportsEnvironmentDiscovery(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return false;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            return entry.IsEnvironmentDiscoverTool
                   || string.Equals(entry.Role, ToolRoutingTaxonomy.RoleEnvironmentDiscover, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(definition.Routing?.Role, ToolRoutingTaxonomy.RoleEnvironmentDiscover, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ToolIsWriteCapable(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return false;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            return entry.IsWriteCapable;
        }

        return definition.WriteGovernance?.IsWriteCapable == true;
    }

    private static bool ToolRequiresAuthentication(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return false;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            return entry.RequiresAuthentication;
        }

        return definition.Authentication?.RequiresAuthentication == true;
    }

    private static string ResolveProbeToolName(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return string.Empty;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            var explicitProbeToolName = NormalizeToolNameForAnswerPlan(entry.ProbeToolName);
            if (explicitProbeToolName.Length > 0) {
                return explicitProbeToolName;
            }

            return ResolvePackPreferredProbeToolName(entry, toolOrchestrationCatalog);
        }

        return NormalizeToolNameForAnswerPlan(definition.Authentication?.ProbeToolName);
    }

    private static string ResolveSetupToolName(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return string.Empty;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            return NormalizeToolNameForAnswerPlan(entry.SetupToolName);
        }

        return NormalizeToolNameForAnswerPlan(definition.Setup?.SetupToolName);
    }

    private static bool ToolIsPackPreferredEntryTool(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        return definition is not null
               && toolOrchestrationCatalog is not null
               && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)
               && entry.IsPackPreferredEntryTool;
    }

    private static bool ToolIsPackPreferredProbeTool(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        return definition is not null
               && toolOrchestrationCatalog is not null
               && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)
               && entry.IsPackPreferredProbeTool;
    }

    private static int GetPackRecommendedRecipeCount(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        return definition is not null
               && toolOrchestrationCatalog is not null
               && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)
            ? entry.PackRecommendedRecipeIds.Count
            : 0;
    }

    private static string[] ResolveContractHelperToolNames(
        ToolDefinition definition,
        ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return Array.Empty<string>();
        }

        var helperToolNames = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddResolvedContractHelperToolName(helperToolNames, seen, ResolveSetupToolName(definition, toolOrchestrationCatalog));
        AddResolvedContractHelperToolName(helperToolNames, seen, ResolveProbeToolName(definition, toolOrchestrationCatalog));

        if (toolOrchestrationCatalog is null
            || !toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)
            || entry.PackRecommendedRecipeIds.Count == 0
            || entry.PackId.Length == 0) {
            return helperToolNames.Count == 0 ? Array.Empty<string>() : helperToolNames.ToArray();
        }

        var availableEntries = toolOrchestrationCatalog.GetByPackId(entry.PackId);
        for (var i = 0; i < availableEntries.Count; i++) {
            var candidate = availableEntries[i];
            var candidateToolName = NormalizeToolNameForAnswerPlan(candidate.ToolName);
            if (candidateToolName.Length == 0
                || string.Equals(candidateToolName, NormalizeToolNameForAnswerPlan(definition.Name), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(candidate.PackId, entry.PackId, StringComparison.OrdinalIgnoreCase)
                || !PackRecipeEntriesOverlap(entry, candidate)
                || !IsEligiblePackRecipeHelper(candidate)
                || !PackRecipeHelperMatchesContractShape(entry, candidate)) {
                continue;
            }

            AddResolvedContractHelperToolName(helperToolNames, seen, candidateToolName);
        }

        return helperToolNames.Count == 0 ? Array.Empty<string>() : helperToolNames.ToArray();
    }

    private static string ResolvePackPreferredProbeToolName(
        ToolOrchestrationCatalogEntry entry,
        ToolOrchestrationCatalog toolOrchestrationCatalog) {
        if (toolOrchestrationCatalog is null
            || entry.PackId.Length == 0) {
            return string.Empty;
        }

        var preferredProbeEntries = toolOrchestrationCatalog
            .GetByPackId(entry.PackId)
            .Where(static candidate => candidate.IsPackPreferredProbeTool)
            .Where(candidate => !string.Equals(candidate.ToolName, entry.ToolName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static candidate => candidate.SupportsConnectivityProbe)
            .ThenBy(static candidate => GetPackRecipeHelperRoleSortOrder(candidate.Role))
            .ThenBy(static candidate => candidate.ToolName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (preferredProbeEntries.Length == 0) {
            return string.Empty;
        }

        return NormalizeToolNameForAnswerPlan(preferredProbeEntries[0].ToolName);
    }

    private static bool IsEligiblePackRecipeHelper(ToolOrchestrationCatalogEntry candidateEntry) {
        if (candidateEntry.IsWriteCapable
            || candidateEntry.IsPackInfoTool
            || candidateEntry.IsEnvironmentDiscoverTool) {
            return false;
        }

        if (candidateEntry.IsPackPreferredProbeTool) {
            return true;
        }

        if (string.Equals(candidateEntry.Role, ToolRoutingTaxonomy.RoleDiagnostic, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidateEntry.Role, ToolRoutingTaxonomy.RoleResolver, StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        return false;
    }

    private static bool PackRecipeHelperMatchesContractShape(
        ToolOrchestrationCatalogEntry sourceEntry,
        ToolOrchestrationCatalogEntry candidateEntry) {
        if (candidateEntry.SchemaArgumentNames.Count == 0 && candidateEntry.RequiredSchemaArgumentNames.Count == 0) {
            return true;
        }

        if (sourceEntry.SchemaArgumentNames.Count == 0) {
            return false;
        }

        return ContainsAllTokens(sourceEntry.SchemaArgumentNames, candidateEntry.SchemaArgumentNames)
               && ContainsAllTokens(sourceEntry.SchemaArgumentNames, candidateEntry.RequiredSchemaArgumentNames);
    }

    private static bool ContainsAllTokens(IReadOnlyList<string> source, IReadOnlyList<string> required) {
        if (required.Count == 0) {
            return true;
        }

        if (source.Count == 0) {
            return false;
        }

        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < source.Count; i++) {
            var token = NormalizeToolNameForAnswerPlan(source[i]);
            if (token.Length > 0) {
                available.Add(token);
            }
        }

        for (var i = 0; i < required.Count; i++) {
            var token = NormalizeToolNameForAnswerPlan(required[i]);
            if (token.Length == 0) {
                continue;
            }

            if (!available.Contains(token)) {
                return false;
            }
        }

        return true;
    }

    private static bool PackRecipeEntriesOverlap(
        ToolOrchestrationCatalogEntry left,
        ToolOrchestrationCatalogEntry right) {
        if (left.PackRecommendedRecipeIds.Count == 0 || right.PackRecommendedRecipeIds.Count == 0) {
            return false;
        }

        for (var i = 0; i < left.PackRecommendedRecipeIds.Count; i++) {
            var recipeId = NormalizeToolNameForAnswerPlan(left.PackRecommendedRecipeIds[i]);
            if (recipeId.Length == 0) {
                continue;
            }

            for (var j = 0; j < right.PackRecommendedRecipeIds.Count; j++) {
                if (string.Equals(recipeId, NormalizeToolNameForAnswerPlan(right.PackRecommendedRecipeIds[j]), StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }
        }

        return false;
    }

    private static int GetPackRecipeHelperRoleSortOrder(string? role) {
        var normalizedRole = (role ?? string.Empty).Trim();
        if (string.Equals(normalizedRole, ToolRoutingTaxonomy.RoleDiagnostic, StringComparison.OrdinalIgnoreCase)) {
            return 0;
        }

        if (string.Equals(normalizedRole, ToolRoutingTaxonomy.RoleResolver, StringComparison.OrdinalIgnoreCase)) {
            return 1;
        }

        if (string.Equals(normalizedRole, ToolRoutingTaxonomy.RoleOperational, StringComparison.OrdinalIgnoreCase)) {
            return 2;
        }

        return 3;
    }

    private static void AddResolvedContractHelperToolName(
        ICollection<string> helperToolNames,
        ISet<string> seen,
        string? toolName) {
        var normalizedToolName = NormalizeToolNameForAnswerPlan(toolName);
        if (normalizedToolName.Length == 0 || !seen.Add(normalizedToolName)) {
            return;
        }

        helperToolNames.Add(normalizedToolName);
    }

    private static bool ToolIsSetupAware(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return false;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            return entry.IsSetupAware
                   || entry.SetupToolName.Length > 0
                   || entry.SetupRequirementCount > 0
                   || entry.SetupHintKeys.Count > 0;
        }

        return definition.Setup?.IsSetupAware == true
               || !string.IsNullOrWhiteSpace(definition.Setup?.SetupToolName)
               || definition.Setup?.Requirements.Count > 0
               || definition.Setup?.SetupHintKeys.Count > 0;
    }

    private static bool ToolSupportsCrossPackHandoff(ToolDefinition definition, ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null) {
            return false;
        }

        if (toolOrchestrationCatalog is not null
            && toolOrchestrationCatalog.TryGetEntry(definition.Name, out var entry)) {
            if (!entry.IsHandoffAware || entry.HandoffEdges.Count == 0) {
                return false;
            }

            for (var i = 0; i < entry.HandoffEdges.Count; i++) {
                var targetPackId = NormalizePackId(entry.HandoffEdges[i].TargetPackId);
                if (targetPackId.Length > 0 && !string.Equals(targetPackId, entry.PackId, StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }

            return false;
        }

        var sourcePackId = NormalizePackId(definition.Routing?.PackId);
        var routes = definition.Handoff?.OutboundRoutes;
        if (definition.Handoff?.IsHandoffAware != true || routes is not { Count: > 0 }) {
            return false;
        }

        for (var i = 0; i < routes.Count; i++) {
            var targetPackId = NormalizePackId(routes[i]?.TargetPackId);
            if (targetPackId.Length > 0 && !string.Equals(targetPackId, sourcePackId, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, int> BuildContractHelperDemandByToolName(
        IReadOnlyList<ToolDefinition> definitions,
        ToolOrchestrationCatalog? toolOrchestrationCatalog,
        IReadOnlyCollection<string> preferredToolNames,
        IReadOnlyCollection<string> handoffTargetToolNames,
        IReadOnlyCollection<string> preferredPackIds,
        IReadOnlyCollection<string> handoffTargetPackIds) {
        var availableToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < definitions.Count; i++) {
            var toolName = NormalizeToolNameForAnswerPlan(definitions[i]?.Name);
            if (toolName.Length > 0) {
                availableToolNames.Add(toolName);
            }
        }

        if (availableToolNames.Count == 0) {
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        var helperDemandByToolName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < definitions.Count; i++) {
            var definition = definitions[i];
            if (definition is null) {
                continue;
            }

            var toolName = NormalizeToolNameForAnswerPlan(definition.Name);
            if (toolName.Length == 0) {
                continue;
            }

            var packId = ResolveToolPackId(definition, toolOrchestrationCatalog);
            var targeted = ToolMatchesPlannerContractTargets(
                toolName,
                packId,
                preferredToolNames,
                handoffTargetToolNames,
                preferredPackIds,
                handoffTargetPackIds);
            var demandWeight = targeted ? 3 : 1;

            var helperToolNames = ResolveContractHelperToolNames(definition, toolOrchestrationCatalog);
            for (var helperIndex = 0; helperIndex < helperToolNames.Length; helperIndex++) {
                var helperToolName = helperToolNames[helperIndex];
                if (helperToolName.Length == 0
                    || string.Equals(helperToolName, toolName, StringComparison.OrdinalIgnoreCase)
                    || !availableToolNames.Contains(helperToolName)) {
                    continue;
                }

                var helperWeight = string.Equals(helperToolName, ResolveProbeToolName(definition, toolOrchestrationCatalog), StringComparison.OrdinalIgnoreCase)
                    && ToolRequiresAuthentication(definition, toolOrchestrationCatalog)
                    ? demandWeight + 1
                    : demandWeight;
                AddContractHelperDemand(helperDemandByToolName, helperToolName, helperWeight);
            }
        }

        return helperDemandByToolName;
    }

    private static Dictionary<string, int> BuildContractHelperDemandByToolName(
        IReadOnlyList<ToolDefinition> definitions,
        ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        return BuildContractHelperDemandByToolName(
            definitions,
            toolOrchestrationCatalog,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>());
    }

    private List<ToolDefinition> ReorderDefinitionsForContractHelpers(IReadOnlyList<ToolDefinition> definitions) {
        if (definitions is null || definitions.Count < 2) {
            return definitions?.ToList() ?? new List<ToolDefinition>();
        }

        var helperDemandByToolName = BuildContractHelperDemandByToolName(definitions, _toolOrchestrationCatalog);
        if (helperDemandByToolName.Count == 0) {
            return definitions.ToList();
        }

        var availableToolNames = new HashSet<string>(
            definitions.Select(static definition => NormalizeToolNameForAnswerPlan(definition?.Name))
                .Where(static name => name.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var indexed = definitions
            .Select((definition, index) => new {
                Definition = definition,
                Index = index,
                Name = NormalizeToolNameForAnswerPlan(definition?.Name)
            })
            .ToList();

        indexed.Sort((left, right) => {
            var demandCompare = GetContractHelperDemand(right.Name, helperDemandByToolName)
                .CompareTo(GetContractHelperDemand(left.Name, helperDemandByToolName));
            if (demandCompare != 0) {
                return demandCompare;
            }

            var dependencyCompare = HasAvailableContractHelper(right.Definition, availableToolNames, _toolOrchestrationCatalog)
                .CompareTo(HasAvailableContractHelper(left.Definition, availableToolNames, _toolOrchestrationCatalog));
            if (dependencyCompare != 0) {
                return dependencyCompare;
            }

            return left.Index.CompareTo(right.Index);
        });

        return indexed.Select(static item => item.Definition).ToList();
    }

    private static int GetContractHelperDemand(string? toolName, IReadOnlyDictionary<string, int>? helperDemandByToolName) {
        var normalizedToolName = NormalizeToolNameForAnswerPlan(toolName);
        if (normalizedToolName.Length == 0 || helperDemandByToolName is null) {
            return 0;
        }

        return helperDemandByToolName.TryGetValue(normalizedToolName, out var demand)
            ? Math.Max(0, demand)
            : 0;
    }

    private static bool HasAvailableContractHelper(
        ToolDefinition? definition,
        IReadOnlySet<string>? availableToolNames,
        ToolOrchestrationCatalog? toolOrchestrationCatalog) {
        if (definition is null || availableToolNames is null || availableToolNames.Count == 0) {
            return false;
        }

        var toolName = NormalizeToolNameForAnswerPlan(definition.Name);
        var helperToolNames = ResolveContractHelperToolNames(definition, toolOrchestrationCatalog);
        for (var i = 0; i < helperToolNames.Length; i++) {
            var helperToolName = helperToolNames[i];
            if (helperToolName.Length > 0
                && !string.Equals(helperToolName, toolName, StringComparison.OrdinalIgnoreCase)
                && availableToolNames.Contains(helperToolName)) {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> BuildExactContractTargetToolNameSet(
        IReadOnlyCollection<string> preferredToolNames,
        IReadOnlyCollection<string> handoffTargetToolNames) {
        var exactTargetToolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (preferredToolNames is not null) {
            foreach (var toolName in preferredToolNames) {
                var normalizedToolName = NormalizeToolNameForAnswerPlan(toolName);
                if (normalizedToolName.Length > 0) {
                    exactTargetToolNames.Add(normalizedToolName);
                }
            }
        }

        if (handoffTargetToolNames is not null) {
            foreach (var toolName in handoffTargetToolNames) {
                var normalizedToolName = NormalizeToolNameForAnswerPlan(toolName);
                if (normalizedToolName.Length > 0) {
                    exactTargetToolNames.Add(normalizedToolName);
                }
            }
        }

        return exactTargetToolNames;
    }

    private static HashSet<string> ResolveExactTargetPackIdsWithoutRequiredHelpers(
        IReadOnlyList<ToolDefinition> definitions,
        ToolOrchestrationCatalog? toolOrchestrationCatalog,
        IReadOnlySet<string> exactTargetToolNames) {
        var suppressiblePackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (definitions is null
            || definitions.Count == 0
            || exactTargetToolNames is null
            || exactTargetToolNames.Count == 0) {
            return suppressiblePackIds;
        }

        for (var i = 0; i < definitions.Count; i++) {
            var definition = definitions[i];
            var toolName = NormalizeToolNameForAnswerPlan(definition?.Name);
            if (toolName.Length == 0 || !exactTargetToolNames.Contains(toolName)) {
                continue;
            }

            if (ResolveContractHelperToolNames(definition!, toolOrchestrationCatalog).Length > 0) {
                continue;
            }

            var packId = ResolveToolPackId(definition!, toolOrchestrationCatalog);
            if (packId.Length > 0) {
                suppressiblePackIds.Add(packId);
            }
        }

        return suppressiblePackIds;
    }

    private static bool ShouldSuppressRedundantSiblingHelperTool(
        ToolDefinition definition,
        ToolOrchestrationCatalog? toolOrchestrationCatalog,
        IReadOnlySet<string> exactTargetToolNames,
        IReadOnlyDictionary<string, int>? helperDemandByToolName,
        IReadOnlySet<string>? suppressibleExactTargetPackIds) {
        if (definition is null
            || exactTargetToolNames is null
            || exactTargetToolNames.Count == 0
            || suppressibleExactTargetPackIds is null
            || suppressibleExactTargetPackIds.Count == 0) {
            return false;
        }

        var toolName = NormalizeToolNameForAnswerPlan(definition.Name);
        if (toolName.Length == 0 || exactTargetToolNames.Contains(toolName)) {
            return false;
        }

        var packId = ResolveToolPackId(definition, toolOrchestrationCatalog);
        if (packId.Length == 0 || !suppressibleExactTargetPackIds.Contains(packId)) {
            return false;
        }

        return GetContractHelperDemand(toolName, helperDemandByToolName) > 0
               || ToolIsPackPreferredProbeTool(definition, toolOrchestrationCatalog)
               || ToolIsSetupAware(definition, toolOrchestrationCatalog)
               || ToolSupportsEnvironmentDiscovery(definition, toolOrchestrationCatalog);
    }

    private static IReadOnlyList<ToolDefinition> TrimRedundantSiblingHelperTools(
        IReadOnlyList<ToolDefinition> selected,
        IReadOnlyList<ToolDefinition> allDefinitions,
        int limit,
        ToolOrchestrationCatalog? toolOrchestrationCatalog,
        IReadOnlySet<string> exactTargetToolNames,
        IReadOnlyDictionary<string, int>? helperDemandByToolName,
        IReadOnlySet<string>? suppressibleExactTargetPackIds) {
        if (selected is null
            || selected.Count == 0
            || limit <= 0
            || exactTargetToolNames is null
            || exactTargetToolNames.Count == 0
            || suppressibleExactTargetPackIds is null
            || suppressibleExactTargetPackIds.Count == 0) {
            return selected ?? Array.Empty<ToolDefinition>();
        }

        var filtered = new List<ToolDefinition>(Math.Min(limit, selected.Count));
        var selectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < selected.Count; i++) {
            var definition = selected[i];
            var toolName = NormalizeToolNameForAnswerPlan(definition?.Name);
            if (toolName.Length == 0 || !selectedNames.Add(toolName)) {
                continue;
            }

            if (ShouldSuppressRedundantSiblingHelperTool(
                    definition!,
                    toolOrchestrationCatalog,
                    exactTargetToolNames,
                    helperDemandByToolName,
                    suppressibleExactTargetPackIds)) {
                continue;
            }

            filtered.Add(definition!);
        }

        if (filtered.Count >= limit) {
            return filtered;
        }

        var effectiveCatalog = toolOrchestrationCatalog ?? ToolOrchestrationCatalog.Build(allDefinitions);
        var deterministicBackfill = SelectDeterministicToolSubset(allDefinitions, limit, effectiveCatalog);
        for (var i = 0; i < deterministicBackfill.Count && filtered.Count < limit; i++) {
            var definition = deterministicBackfill[i];
            var toolName = NormalizeToolNameForAnswerPlan(definition?.Name);
            if (toolName.Length == 0
                || !selectedNames.Add(toolName)
                || ShouldSuppressRedundantSiblingHelperTool(
                    definition!,
                    toolOrchestrationCatalog,
                    exactTargetToolNames,
                    helperDemandByToolName,
                    suppressibleExactTargetPackIds)) {
                continue;
            }

            filtered.Add(definition!);
        }

        return filtered;
    }

    private static void AddContractHelperDemand(IDictionary<string, int> helperDemandByToolName, string toolName, int weight) {
        if (helperDemandByToolName is null) {
            return;
        }

        var normalizedToolName = NormalizeToolNameForAnswerPlan(toolName);
        if (normalizedToolName.Length == 0 || weight <= 0) {
            return;
        }

        helperDemandByToolName[normalizedToolName] =
            helperDemandByToolName.TryGetValue(normalizedToolName, out var existing)
                ? existing + weight
                : weight;
    }

    private static bool ShouldPreferEnvironmentBootstrap(
        PlannerContextMetadata plannerContext,
        IReadOnlyCollection<string> preferredPackIds,
        IReadOnlyCollection<string> preferredToolNames,
        IReadOnlyCollection<string> handoffTargetPackIds,
        IReadOnlyCollection<string> handoffTargetToolNames) {
        if ((preferredPackIds?.Count ?? 0) == 0 && (handoffTargetPackIds?.Count ?? 0) == 0) {
            return false;
        }

        if ((preferredToolNames?.Count ?? 0) > 0 || (handoffTargetToolNames?.Count ?? 0) > 0) {
            return false;
        }

        return plannerContext.RequiresLiveExecution
               || plannerContext.MissingLiveEvidence.Length > 0
               || plannerContext.StructuredNextActionSourceToolNames.Length > 0
               || plannerContext.ContinuationSourceTool.Length > 0;
    }

    private static bool ShouldPreferSetupAwareTools(
        PlannerContextMetadata plannerContext,
        IReadOnlyCollection<string> preferredPackIds,
        IReadOnlyCollection<string> preferredToolNames,
        IReadOnlyCollection<string> handoffTargetPackIds,
        IReadOnlyCollection<string> handoffTargetToolNames) {
        if ((preferredPackIds?.Count ?? 0) == 0
            && (preferredToolNames?.Count ?? 0) == 0
            && (handoffTargetPackIds?.Count ?? 0) == 0
            && (handoffTargetToolNames?.Count ?? 0) == 0) {
            return false;
        }

        return plannerContext.RequiresLiveExecution
               || plannerContext.MissingLiveEvidence.Length > 0
               || plannerContext.StructuredNextActionReason.Length > 0
               || plannerContext.ContinuationReason.Length > 0;
    }

    private static bool ToolMatchesPlannerContractTargets(
        string? toolName,
        string? packId,
        IReadOnlyCollection<string> preferredToolNames,
        IReadOnlyCollection<string> handoffTargetToolNames,
        IReadOnlyCollection<string> preferredPackIds,
        IReadOnlyCollection<string> handoffTargetPackIds) {
        var normalizedToolName = (toolName ?? string.Empty).Trim();
        if (normalizedToolName.Length > 0
            && ((preferredToolNames?.Contains(normalizedToolName, StringComparer.OrdinalIgnoreCase) ?? false)
                || (handoffTargetToolNames?.Contains(normalizedToolName, StringComparer.OrdinalIgnoreCase) ?? false))) {
            return true;
        }

        var normalizedPackId = NormalizePackId(packId);
        if (normalizedPackId.Length == 0) {
            return false;
        }

        return (preferredPackIds?.Contains(normalizedPackId, StringComparer.OrdinalIgnoreCase) ?? false)
               || (handoffTargetPackIds?.Contains(normalizedPackId, StringComparer.OrdinalIgnoreCase) ?? false);
    }

    private static WeightedRoutingSelectionDiagnostics ResolveWeightedRoutingSelectionDiagnostics(
        IReadOnlyList<ToolScore> scored,
        int limit,
        int definitionCount) {
        var baseline = Math.Min(definitionCount, Math.Max(8, Math.Min(limit, 12)));
        if (scored.Count < 2 || definitionCount <= baseline) {
            return new WeightedRoutingSelectionDiagnostics(
                AmbiguityWidened: false,
                BaselineMinSelection: baseline,
                EffectiveMinSelection: baseline,
                AmbiguousClusterSize: 0,
                SecondScoreRatio: 0d);
        }

        var topScore = scored[0].Score;
        if (topScore <= 0d) {
            return new WeightedRoutingSelectionDiagnostics(
                AmbiguityWidened: false,
                BaselineMinSelection: baseline,
                EffectiveMinSelection: baseline,
                AmbiguousClusterSize: 0,
                SecondScoreRatio: 0d);
        }

        var secondScoreRatio = scored[1].Score / topScore;
        if (secondScoreRatio < WeightedRoutingAmbiguousSecondScoreRatioThreshold) {
            return new WeightedRoutingSelectionDiagnostics(
                AmbiguityWidened: false,
                BaselineMinSelection: baseline,
                EffectiveMinSelection: baseline,
                AmbiguousClusterSize: 0,
                SecondScoreRatio: Math.Round(secondScoreRatio, 3));
        }

        var ambiguousClusterSize = 0;
        for (var i = 0; i < scored.Count; i++) {
            var score = scored[i].Score;
            if (score <= 0.01d) {
                break;
            }

            var scoreRatio = score / topScore;
            if (scoreRatio < WeightedRoutingAmbiguousClusterScoreRatioThreshold) {
                break;
            }

            ambiguousClusterSize++;
            if (ambiguousClusterSize >= WeightedRoutingAmbiguousSelectionCap) {
                break;
            }
        }

        if (ambiguousClusterSize < WeightedRoutingAmbiguousClusterMinCount) {
            return new WeightedRoutingSelectionDiagnostics(
                AmbiguityWidened: false,
                BaselineMinSelection: baseline,
                EffectiveMinSelection: baseline,
                AmbiguousClusterSize: ambiguousClusterSize,
                SecondScoreRatio: Math.Round(secondScoreRatio, 3));
        }

        var widened = Math.Max(
            baseline,
            Math.Min(
                WeightedRoutingAmbiguousSelectionCap,
                Math.Max(WeightedRoutingAmbiguousSelectionFloor, ambiguousClusterSize)));
        var effective = Math.Min(definitionCount, widened);
        return new WeightedRoutingSelectionDiagnostics(
            AmbiguityWidened: effective > baseline,
            BaselineMinSelection: baseline,
            EffectiveMinSelection: effective,
            AmbiguousClusterSize: ambiguousClusterSize,
            SecondScoreRatio: Math.Round(secondScoreRatio, 3));
    }

}
