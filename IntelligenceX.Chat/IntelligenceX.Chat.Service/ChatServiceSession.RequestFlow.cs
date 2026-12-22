using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Chat.Abstractions.Policy;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Abstractions.Serialization;
using IntelligenceX.Chat.Tooling;
using IntelligenceX.Json;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.AppServer.Models;
using IntelligenceX.OpenAI.Auth;
using IntelligenceX.OpenAI.Chat;
using IntelligenceX.OpenAI.Native;
using IntelligenceX.OpenAI.ToolCalling;
using IntelligenceX.OpenAI.Usage;
using IntelligenceX.Tools;
using IntelligenceX.Tools.Common;

namespace IntelligenceX.Chat.Service;

internal sealed partial class ChatServiceSession {
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> GlobalExecutionLanes = new();
    private static readonly TimeSpan SessionQueueWaitHeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan GlobalLaneWaitHeartbeatInterval = TimeSpan.FromSeconds(3);

    internal static int ResolveSessionExecutionQueueLimit(int configuredLimit) {
        return configuredLimit < 0 ? 0 : configuredLimit;
    }

    internal static bool ShouldPublishAssistantDelta(bool bufferDraftDeltas, int reviewOnlySuppressionDepth) =>
        !bufferDraftDeltas && reviewOnlySuppressionDepth <= 0;

    internal static int ResolveGlobalExecutionLaneConcurrency(int configuredConcurrency) {
        return configuredConcurrency < 0 ? 0 : configuredConcurrency;
    }

    private static SemaphoreSlim? ResolveGlobalExecutionLane(int maxConcurrency) {
        if (maxConcurrency <= 0) {
            return null;
        }

        return GlobalExecutionLanes.GetOrAdd(maxConcurrency, static value => new SemaphoreSlim(value, value));
    }

    private async Task HandleListToolsAsync(StreamWriter writer, string requestId, CancellationToken cancellationToken) {
        var defs = _registry.GetDefinitions();
        var startupToolingBootstrapTask = Volatile.Read(ref _startupToolingBootstrapTask);
        var startupToolingBootstrapInProgress = startupToolingBootstrapTask is { IsCompleted: false };
        ToolDefinitionDto[] tools;
        ToolPackInfoDto[] packs;
        PluginInfoDto[] plugins;
        SessionRoutingCatalogDiagnosticsDto? routingCatalog;
        SessionCapabilitySnapshotDto? capabilitySnapshot;
        if (defs.Count > 0) {
            tools = BuildToolDefinitionDtosFromRegistryDefinitions(defs);
            Volatile.Write(ref _cachedToolDefinitions, tools);
            packs = BuildPackPolicyList(_packAvailability, _toolOrchestrationCatalog);
            plugins = BuildPluginPolicyList(_pluginAvailability, packs, _pluginCatalog);
            routingCatalog = MapRoutingCatalogDiagnostics(_routingCatalogDiagnostics);
            capabilitySnapshot = BuildRuntimeCapabilitySnapshot();
        } else if (TryGetCachedToolCatalogForListTools(
                       out tools,
                       out packs,
                       out plugins,
                       out routingCatalog,
                       out capabilitySnapshot)) {
        } else if (TryGetDeferredDescriptorPreviewToolCatalog(
                       out tools,
                       out packs,
                       out plugins,
                       out routingCatalog,
                       out capabilitySnapshot)) {
        } else {
            tools = Array.Empty<ToolDefinitionDto>();
            packs = BuildPackPolicyList(_packAvailability, _toolOrchestrationCatalog);
            plugins = BuildPluginPolicyList(_pluginAvailability, packs, _pluginCatalog);
            routingCatalog = MapRoutingCatalogDiagnostics(_routingCatalogDiagnostics);
            capabilitySnapshot = BuildRuntimeCapabilitySnapshot();
        }

        await WriteAsync(writer, new ToolListMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = requestId,
            Tools = tools,
            Packs = packs,
            Plugins = plugins,
            RoutingCatalog = routingCatalog,
            CapabilitySnapshot = capabilitySnapshot
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBackgroundSchedulerStatusAsync(
        StreamWriter writer,
        GetBackgroundSchedulerStatusRequest request,
        CancellationToken cancellationToken) {
        if (!TryBuildBackgroundSchedulerSummaryOptions(request, out var options, out var error)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = error ?? "Invalid background scheduler status request.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteAsync(writer, new BackgroundSchedulerStatusMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            Scheduler = BuildBackgroundSchedulerSummary(options)
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBackgroundSchedulerStateAsync(
        StreamWriter writer,
        SetBackgroundSchedulerStateRequest request,
        CancellationToken cancellationToken) {
        if (!TryValidateBackgroundSchedulerStateRequest(request, out var normalizedPauseSeconds, out var error)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = error ?? "Invalid background scheduler control request.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!SetBackgroundSchedulerManualPause(request.Paused, normalizedPauseSeconds, request.Reason)) {
            await WriteAsync(writer, BuildBackgroundSchedulerPersistenceError(request.RequestId), cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteAsync(writer, new BackgroundSchedulerStatusMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            Scheduler = BuildBackgroundSchedulerSummary()
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBackgroundSchedulerMaintenanceWindowsAsync(
        StreamWriter writer,
        SetBackgroundSchedulerMaintenanceWindowsRequest request,
        CancellationToken cancellationToken) {
        if (!TryValidateBackgroundSchedulerMaintenanceWindowsRequest(request, out var normalizedOperation, out var normalizedWindows, out var error)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = error ?? "Invalid background scheduler maintenance-window request.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_backgroundSchedulerControlState.UpdateMaintenanceWindows(normalizedOperation, normalizedWindows)) {
            await WriteAsync(writer, BuildBackgroundSchedulerPersistenceError(request.RequestId), cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteAsync(writer, new BackgroundSchedulerStatusMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            Scheduler = BuildBackgroundSchedulerSummary()
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBackgroundSchedulerBlockedPacksAsync(
        StreamWriter writer,
        SetBackgroundSchedulerBlockedPacksRequest request,
        CancellationToken cancellationToken) {
        if (!TryValidateBackgroundSchedulerBlockedPacksRequest(request, out var normalizedOperation, out var normalizedPackIds, out var durationSeconds, out var untilNextMaintenanceWindow, out var untilNextMaintenanceWindowStart, out var error)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = error ?? "Invalid background scheduler blocked-pack request.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (untilNextMaintenanceWindow) {
            if (!_backgroundSchedulerControlState.TryResolveBlockedPackDurationUntilNextMaintenanceWindow(
                    DateTime.UtcNow.Ticks,
                    normalizedPackIds[0],
                    out var resolvedDurationSeconds,
                    out var maintenanceWindowSpec)) {
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"No relevant maintenance window was found for pack '{normalizedPackIds[0]}'.",
                    Code = "invalid_argument"
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            durationSeconds = resolvedDurationSeconds;
        } else if (untilNextMaintenanceWindowStart) {
            if (!_backgroundSchedulerControlState.TryResolveBlockedPackDurationUntilNextMaintenanceWindowStart(
                    DateTime.UtcNow.Ticks,
                    normalizedPackIds[0],
                    out var resolvedDurationSeconds,
                    out var maintenanceWindowSpec)) {
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"No relevant maintenance window was found for pack '{normalizedPackIds[0]}'.",
                    Code = "invalid_argument"
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            durationSeconds = resolvedDurationSeconds;
        }

        if (!_backgroundSchedulerControlState.UpdateBlockedPacks(normalizedOperation, normalizedPackIds, durationSeconds)) {
            await WriteAsync(writer, BuildBackgroundSchedulerPersistenceError(request.RequestId), cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteAsync(writer, new BackgroundSchedulerStatusMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            Scheduler = BuildBackgroundSchedulerSummary()
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleBackgroundSchedulerBlockedThreadsAsync(
        StreamWriter writer,
        SetBackgroundSchedulerBlockedThreadsRequest request,
        CancellationToken cancellationToken) {
        if (!TryValidateBackgroundSchedulerBlockedThreadsRequest(request, out var normalizedOperation, out var normalizedThreadIds, out var durationSeconds, out var untilNextMaintenanceWindow, out var untilNextMaintenanceWindowStart, out var error)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = error ?? "Invalid background scheduler blocked-thread request.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (untilNextMaintenanceWindow) {
            if (!_backgroundSchedulerControlState.TryResolveBlockedThreadDurationUntilNextMaintenanceWindow(
                    DateTime.UtcNow.Ticks,
                    normalizedThreadIds[0],
                    out var resolvedDurationSeconds,
                    out var maintenanceWindowSpec)) {
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"No relevant maintenance window was found for thread '{normalizedThreadIds[0]}'.",
                    Code = "invalid_argument"
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            durationSeconds = resolvedDurationSeconds;
        } else if (untilNextMaintenanceWindowStart) {
            if (!_backgroundSchedulerControlState.TryResolveBlockedThreadDurationUntilNextMaintenanceWindowStart(
                    DateTime.UtcNow.Ticks,
                    normalizedThreadIds[0],
                    out var resolvedDurationSeconds,
                    out var maintenanceWindowSpec)) {
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"No relevant maintenance window was found for thread '{normalizedThreadIds[0]}'.",
                    Code = "invalid_argument"
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            durationSeconds = resolvedDurationSeconds;
        }

        if (!_backgroundSchedulerControlState.UpdateBlockedThreads(normalizedOperation, normalizedThreadIds, durationSeconds)) {
            await WriteAsync(writer, BuildBackgroundSchedulerPersistenceError(request.RequestId), cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteAsync(writer, new BackgroundSchedulerStatusMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            Scheduler = BuildBackgroundSchedulerSummary()
        }, cancellationToken).ConfigureAwait(false);
    }

    private static ErrorMessage BuildBackgroundSchedulerPersistenceError(string requestId) {
        return new ErrorMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = requestId,
            Error = "The background scheduler state was not changed because it could not be persisted. Retry after restoring access to the state directory.",
            Code = "persistence_failed"
        };
    }

    internal static bool ShouldUseCachedToolCatalogFallbackForListTools(bool startupToolingBootstrapInProgress) {
        return startupToolingBootstrapInProgress;
    }

    private static bool TryBuildBackgroundSchedulerSummaryOptions(
        GetBackgroundSchedulerStatusRequest request,
        out BackgroundSchedulerSummaryOptions options,
        out string? error) {
        error = null;
        var scopeThreadId = (request.ThreadId ?? string.Empty).Trim();
        if (!TryValidateBackgroundSchedulerStatusLimit(request.MaxReadyThreadIds, "maxReadyThreadIds", out var maxReadyThreadIds, out error)
            || !TryValidateBackgroundSchedulerStatusLimit(request.MaxRunningThreadIds, "maxRunningThreadIds", out var maxRunningThreadIds, out error)
            || !TryValidateBackgroundSchedulerStatusLimit(request.MaxRecentActivity, "maxRecentActivity", out var maxRecentActivity, out error)
            || !TryValidateBackgroundSchedulerStatusLimit(request.MaxThreadSummaries, "maxThreadSummaries", out var maxThreadSummaries, out error)) {
            options = default;
            return false;
        }

        options = new BackgroundSchedulerSummaryOptions(
            ScopeThreadId: scopeThreadId,
            IncludeRecentActivity: request.IncludeRecentActivity,
            IncludeThreadSummaries: request.IncludeThreadSummaries,
            MaxReadyThreadIds: maxReadyThreadIds ?? MaxBackgroundSchedulerThreadIds,
            MaxRunningThreadIds: maxRunningThreadIds ?? MaxBackgroundSchedulerThreadIds,
            MaxRecentActivity: maxRecentActivity ?? MaxBackgroundSchedulerRecentActivity,
            MaxThreadSummaries: maxThreadSummaries ?? MaxBackgroundSchedulerThreadSummaries);
        return true;
    }

    private static bool TryValidateBackgroundSchedulerStatusLimit(
        int? value,
        string optionName,
        out int? normalizedValue,
        out string? error) {
        normalizedValue = value;
        error = null;
        if (value is null) {
            return true;
        }

        if (value < 0 || value > ChatRequestOptionLimits.MaxBackgroundSchedulerStatusItems) {
            error = $"{optionName} must be between 0 and {ChatRequestOptionLimits.MaxBackgroundSchedulerStatusItems}.";
            normalizedValue = null;
            return false;
        }

        return true;
    }

    private static bool TryValidateBackgroundSchedulerStateRequest(
        SetBackgroundSchedulerStateRequest request,
        out int? normalizedPauseSeconds,
        out string? error) {
        normalizedPauseSeconds = request.PauseSeconds;
        error = null;

        if (!request.Paused && request.PauseSeconds is not null) {
            error = "pauseSeconds can only be set when paused=true.";
            normalizedPauseSeconds = null;
            return false;
        }

        if (request.PauseSeconds is not int pauseSeconds) {
            return true;
        }

        if (pauseSeconds < ChatRequestOptionLimits.MinPositiveTimeoutSeconds
            || pauseSeconds > ChatRequestOptionLimits.MaxTimeoutSeconds) {
            error = $"pauseSeconds must be between {ChatRequestOptionLimits.MinPositiveTimeoutSeconds} and {ChatRequestOptionLimits.MaxTimeoutSeconds}.";
            normalizedPauseSeconds = null;
            return false;
        }

        return true;
    }

    private static bool TryValidateBackgroundSchedulerMaintenanceWindowsRequest(
        SetBackgroundSchedulerMaintenanceWindowsRequest request,
        out string normalizedOperation,
        out string[] normalizedWindows,
        out string? error) {
        normalizedOperation = (request.Operation ?? string.Empty).Trim().ToLowerInvariant();
        normalizedWindows = Array.Empty<string>();
        error = null;

        var requiresWindows = normalizedOperation is "add" or "remove" or "replace";
        var forbidsWindows = normalizedOperation is "clear" or "reset";
        if (!requiresWindows && !forbidsWindows) {
            error = "operation must be one of: add, remove, replace, clear, reset.";
            return false;
        }

        if (forbidsWindows) {
            if (request.Windows is { Length: > 0 }) {
                error = "windows must be empty for clear/reset operations.";
                return false;
            }

            return true;
        }

        if (request.Windows is not { Length: > 0 }) {
            error = "windows must be provided for add/remove/replace operations.";
            return false;
        }

        var normalized = new List<string>(request.Windows.Length);
        for (var i = 0; i < request.Windows.Length; i++) {
            if (!ServiceOptions.TryApplyBackgroundSchedulerMaintenanceWindow(
                    new ServiceOptions { },
                    request.Windows[i],
                    "--background-scheduler-maintenance-window",
                    out error)) {
                if (error is not null && error.StartsWith("--background-scheduler-maintenance-window ", StringComparison.Ordinal)) {
                    error = error["--background-scheduler-maintenance-window ".Length..];
                }
                return false;
            }

            if (!ChatServiceBackgroundSchedulerControlState.TryNormalizeMaintenanceWindowSpec(request.Windows[i], out var normalizedSpec, out error)) {
                return false;
            }

            if (normalized.Contains(normalizedSpec, StringComparer.OrdinalIgnoreCase)) {
                continue;
            }

            normalized.Add(normalizedSpec);
        }

        normalizedWindows = normalized.ToArray();
        if (normalizedWindows.Length == 0) {
            error = "windows must include at least one valid maintenance window.";
            return false;
        }

        return true;
    }

    private bool TryValidateBackgroundSchedulerBlockedPacksRequest(
        SetBackgroundSchedulerBlockedPacksRequest request,
        out string normalizedOperation,
        out string[] normalizedPackIds,
        out int? durationSeconds,
        out bool untilNextMaintenanceWindow,
        out bool untilNextMaintenanceWindowStart,
        out string? error) {
        normalizedOperation = (request.Operation ?? string.Empty).Trim().ToLowerInvariant();
        normalizedPackIds = Array.Empty<string>();
        durationSeconds = request.DurationSeconds;
        untilNextMaintenanceWindow = request.UntilNextMaintenanceWindow;
        untilNextMaintenanceWindowStart = request.UntilNextMaintenanceWindowStart;
        error = null;

        var requiresPackIds = normalizedOperation is "add" or "remove" or "replace";
        var forbidsPackIds = normalizedOperation is "clear" or "reset";
        if (!requiresPackIds && !forbidsPackIds) {
            error = "operation must be one of: add, remove, replace, clear, reset.";
            return false;
        }

        if ((durationSeconds is not null || untilNextMaintenanceWindow || untilNextMaintenanceWindowStart) && !string.Equals(normalizedOperation, "add", StringComparison.Ordinal)) {
            error = "durationSeconds, untilNextMaintenanceWindow, and untilNextMaintenanceWindowStart are only supported for add operations.";
            durationSeconds = null;
            untilNextMaintenanceWindow = false;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (durationSeconds is < ChatRequestOptionLimits.MinPositiveTimeoutSeconds or > ChatRequestOptionLimits.MaxTimeoutSeconds) {
            error = $"durationSeconds must be between {ChatRequestOptionLimits.MinPositiveTimeoutSeconds} and {ChatRequestOptionLimits.MaxTimeoutSeconds}.";
            durationSeconds = null;
            return false;
        }

        if (durationSeconds is not null && untilNextMaintenanceWindow) {
            error = "durationSeconds and untilNextMaintenanceWindow cannot be used together.";
            durationSeconds = null;
            untilNextMaintenanceWindow = false;
            return false;
        }

        if (durationSeconds is not null && untilNextMaintenanceWindowStart) {
            error = "durationSeconds and untilNextMaintenanceWindowStart cannot be used together.";
            durationSeconds = null;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (untilNextMaintenanceWindow && untilNextMaintenanceWindowStart) {
            error = "untilNextMaintenanceWindow and untilNextMaintenanceWindowStart cannot be used together.";
            untilNextMaintenanceWindow = false;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (forbidsPackIds) {
            if (request.PackIds is { Length: > 0 }) {
                error = "packIds must be omitted for clear/reset operations.";
                return false;
            }

            return true;
        }

        if (request.PackIds is not { Length: > 0 }) {
            error = "packIds must include at least one pack id.";
            return false;
        }

        normalizedPackIds = request.PackIds
            .Select(ResolveRuntimePackId)
            .Where(static value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedPackIds.Length == 0) {
            error = "packIds must include at least one valid pack id.";
            return false;
        }

        if ((untilNextMaintenanceWindow || untilNextMaintenanceWindowStart) && normalizedPackIds.Length != 1) {
            error = untilNextMaintenanceWindowStart
                ? "untilNextMaintenanceWindowStart requires exactly one pack id."
                : "untilNextMaintenanceWindow requires exactly one pack id.";
            normalizedPackIds = Array.Empty<string>();
            untilNextMaintenanceWindow = false;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (normalizedPackIds.Length > ChatRequestOptionLimits.MaxToolSelectors) {
            error = $"packIds cannot exceed {ChatRequestOptionLimits.MaxToolSelectors} items.";
            normalizedPackIds = Array.Empty<string>();
            return false;
        }

        for (var i = 0; i < normalizedPackIds.Length; i++) {
            if (normalizedPackIds[i].Length > ChatRequestOptionLimits.MaxToolSelectorLength) {
                error = $"packIds[{i}] cannot exceed {ChatRequestOptionLimits.MaxToolSelectorLength} characters.";
                normalizedPackIds = Array.Empty<string>();
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateBackgroundSchedulerBlockedThreadsRequest(
        SetBackgroundSchedulerBlockedThreadsRequest request,
        out string normalizedOperation,
        out string[] normalizedThreadIds,
        out int? durationSeconds,
        out bool untilNextMaintenanceWindow,
        out bool untilNextMaintenanceWindowStart,
        out string? error) {
        normalizedOperation = (request.Operation ?? string.Empty).Trim().ToLowerInvariant();
        normalizedThreadIds = Array.Empty<string>();
        durationSeconds = request.DurationSeconds;
        untilNextMaintenanceWindow = request.UntilNextMaintenanceWindow;
        untilNextMaintenanceWindowStart = request.UntilNextMaintenanceWindowStart;
        error = null;

        var requiresThreadIds = normalizedOperation is "add" or "remove" or "replace";
        var forbidsThreadIds = normalizedOperation is "clear" or "reset";
        if (!requiresThreadIds && !forbidsThreadIds) {
            error = "operation must be one of: add, remove, replace, clear, reset.";
            return false;
        }

        if ((durationSeconds is not null || untilNextMaintenanceWindow || untilNextMaintenanceWindowStart) && !string.Equals(normalizedOperation, "add", StringComparison.Ordinal)) {
            error = "durationSeconds, untilNextMaintenanceWindow, and untilNextMaintenanceWindowStart are only supported for add operations.";
            durationSeconds = null;
            untilNextMaintenanceWindow = false;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (durationSeconds is < ChatRequestOptionLimits.MinPositiveTimeoutSeconds or > ChatRequestOptionLimits.MaxTimeoutSeconds) {
            error = $"durationSeconds must be between {ChatRequestOptionLimits.MinPositiveTimeoutSeconds} and {ChatRequestOptionLimits.MaxTimeoutSeconds}.";
            durationSeconds = null;
            return false;
        }

        if (durationSeconds is not null && untilNextMaintenanceWindow) {
            error = "durationSeconds and untilNextMaintenanceWindow cannot be used together.";
            durationSeconds = null;
            untilNextMaintenanceWindow = false;
            return false;
        }

        if (durationSeconds is not null && untilNextMaintenanceWindowStart) {
            error = "durationSeconds and untilNextMaintenanceWindowStart cannot be used together.";
            durationSeconds = null;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (untilNextMaintenanceWindow && untilNextMaintenanceWindowStart) {
            error = "untilNextMaintenanceWindow and untilNextMaintenanceWindowStart cannot be used together.";
            untilNextMaintenanceWindow = false;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (forbidsThreadIds) {
            if (request.ThreadIds is { Length: > 0 }) {
                error = "threadIds must be omitted for clear/reset operations.";
                return false;
            }

            return true;
        }

        if (request.ThreadIds is not { Length: > 0 }) {
            error = "threadIds must include at least one thread id.";
            return false;
        }

        normalizedThreadIds = request.ThreadIds
            .Select(static value => (value ?? string.Empty).Trim())
            .Where(static value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (normalizedThreadIds.Length == 0) {
            error = "threadIds must include at least one non-empty thread id.";
            return false;
        }

        if ((untilNextMaintenanceWindow || untilNextMaintenanceWindowStart) && normalizedThreadIds.Length != 1) {
            error = untilNextMaintenanceWindowStart
                ? "untilNextMaintenanceWindowStart requires exactly one thread id."
                : "untilNextMaintenanceWindow requires exactly one thread id.";
            normalizedThreadIds = Array.Empty<string>();
            untilNextMaintenanceWindow = false;
            untilNextMaintenanceWindowStart = false;
            return false;
        }

        if (normalizedThreadIds.Length > ChatRequestOptionLimits.MaxToolSelectors) {
            error = $"threadIds cannot exceed {ChatRequestOptionLimits.MaxToolSelectors} items.";
            normalizedThreadIds = Array.Empty<string>();
            return false;
        }

        for (var i = 0; i < normalizedThreadIds.Length; i++) {
            if (normalizedThreadIds[i].Length > ChatRequestOptionLimits.MaxToolSelectorLength) {
                error = $"threadIds[{i}] cannot exceed {ChatRequestOptionLimits.MaxToolSelectorLength} characters.";
                normalizedThreadIds = Array.Empty<string>();
                return false;
            }
        }

        return true;
    }

    private bool TryGetCachedToolCatalogForListTools(out ToolDefinitionDto[] tools) {
        return TryGetCachedToolCatalogForListTools(
            out tools,
            out _,
            out _,
            out _,
            out _);
    }

    private bool TryGetCachedToolCatalogForListTools(
        out ToolDefinitionDto[] tools,
        out ToolPackInfoDto[] packs,
        out PluginInfoDto[] plugins,
        out SessionRoutingCatalogDiagnosticsDto? routingCatalog,
        out SessionCapabilitySnapshotDto? capabilitySnapshot) {
        var inMemory = Volatile.Read(ref _cachedToolDefinitions);
        if (inMemory.Length > 0) {
            tools = inMemory;
            packs = _servingPersistedToolingBootstrapPreview && _persistedPreviewPackSummaries.Length > 0
                ? _persistedPreviewPackSummaries
                : BuildPackPolicyList(_packAvailability, _toolOrchestrationCatalog);
            plugins = BuildPluginPolicyList(_pluginAvailability, packs, _pluginCatalog);
            routingCatalog = MapRoutingCatalogDiagnostics(_routingCatalogDiagnostics);
            capabilitySnapshot = BuildRuntimeCapabilitySnapshot();
            return true;
        }

        var runtimePolicyOptions = BuildRuntimePolicyOptions(_options);
        var resolvedRuntimePolicyOptions = ToolRuntimePolicyBootstrap.ResolveOptions(runtimePolicyOptions);
        var previewCacheKey = BuildToolingBootstrapPreviewCacheKey(_options, runtimePolicyOptions, resolvedRuntimePolicyOptions);
        var previewDiscoveryFingerprint = BuildToolingBootstrapPreviewFingerprint(_options, runtimePolicyOptions);
        if (_toolingBootstrapCache is not null
            && _toolingBootstrapCache.TryGetPersistedPreviewSnapshot(previewCacheKey, previewDiscoveryFingerprint, out var persistedPreview)
            && persistedPreview.ToolDefinitions.Length > 0) {
            tools = persistedPreview.ToolDefinitions;
            packs = persistedPreview.PackSummaries ?? Array.Empty<ToolPackInfoDto>();
            plugins = BuildPluginPolicyList(
                persistedPreview.PluginAvailability ?? Array.Empty<ToolPluginAvailabilityInfo>(),
                packs,
                persistedPreview.PluginCatalog ?? Array.Empty<ToolPluginCatalogInfo>());
            routingCatalog = MapRoutingCatalogDiagnostics(persistedPreview.RoutingCatalogDiagnostics);
            capabilitySnapshot = persistedPreview.CapabilitySnapshot;
            Volatile.Write(ref _cachedToolDefinitions, tools);
            return true;
        }

        var cacheKey = BuildToolingBootstrapCacheKey(_options, runtimePolicyOptions, resolvedRuntimePolicyOptions);
        if (_toolingBootstrapCache is not null
            && _toolingBootstrapCache.TryGetPersistedSnapshot(cacheKey, out var persisted)
            && persisted.ToolDefinitions.Length > 0) {
            tools = persisted.ToolDefinitions;
            packs = persisted.PackSummaries ?? Array.Empty<ToolPackInfoDto>();
            plugins = BuildPluginPolicyList(
                persisted.PluginAvailability ?? Array.Empty<ToolPluginAvailabilityInfo>(),
                packs,
                persisted.PluginCatalog ?? Array.Empty<ToolPluginCatalogInfo>());
            routingCatalog = MapRoutingCatalogDiagnostics(persisted.RoutingCatalogDiagnostics);
            capabilitySnapshot = persisted.CapabilitySnapshot;
            Volatile.Write(ref _cachedToolDefinitions, tools);
            return true;
        }

        if (TryGetDeferredDescriptorPreviewToolCatalog(
                out tools,
                out packs,
                out plugins,
                out routingCatalog,
                out capabilitySnapshot)) {
            return true;
        }

        tools = Array.Empty<ToolDefinitionDto>();
        packs = Array.Empty<ToolPackInfoDto>();
        plugins = Array.Empty<PluginInfoDto>();
        routingCatalog = null;
        capabilitySnapshot = null;
        return false;
    }

    private bool TryGetDeferredDescriptorPreviewToolCatalog(
        out ToolDefinitionDto[] tools,
        out ToolPackInfoDto[] packs,
        out PluginInfoDto[] plugins,
        out SessionRoutingCatalogDiagnosticsDto? routingCatalog,
        out SessionCapabilitySnapshotDto? capabilitySnapshot) {
        tools = Array.Empty<ToolDefinitionDto>();
        packs = Array.Empty<ToolPackInfoDto>();
        plugins = Array.Empty<PluginInfoDto>();
        routingCatalog = null;
        capabilitySnapshot = null;

        if (!TryGetDeferredDescriptorPreviewCapabilitySnapshot(out var descriptorPreviewSnapshot)) {
            return false;
        }

        capabilitySnapshot = descriptorPreviewSnapshot;
        var toolingSnapshot = descriptorPreviewSnapshot.ToolingSnapshot;
        packs = toolingSnapshot?.Packs ?? Array.Empty<ToolPackInfoDto>();
        plugins = toolingSnapshot?.Plugins ?? Array.Empty<PluginInfoDto>();
        tools = _deferredDescriptorPreviewToolDefinitions;
        return tools.Length > 0 || packs.Length > 0 || plugins.Length > 0;
    }

    private ToolDefinitionDto[] BuildToolDefinitionDtosFromRegistryDefinitions(IReadOnlyList<ToolDefinition> definitions) {
        if (definitions is null || definitions.Count == 0) {
            return Array.Empty<ToolDefinitionDto>();
        }

        var orchestrationCatalog = _toolOrchestrationCatalog.Count > 0
            ? _toolOrchestrationCatalog
            : ToolOrchestrationCatalog.Build(definitions);
        return ToolCatalogExportBuilder.BuildToolDefinitionDtos(definitions, orchestrationCatalog, _packAvailability);
    }

    private async Task HandleInvokeToolAsync(StreamWriter writer, InvokeToolRequest request, CancellationToken cancellationToken) {
        var toolName = (request.ToolName ?? string.Empty).Trim();
        if (toolName.Length == 0) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = "toolName is required.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        JsonObject? arguments = null;
        if (!string.IsNullOrWhiteSpace(request.ArgumentsJson)) {
            try {
                var parsed = JsonLite.Parse(request.ArgumentsJson!);
                arguments = parsed?.AsObject();
                if (parsed is not null && arguments is null) {
                    await WriteAsync(writer, new ErrorMessage {
                        Kind = ChatServiceMessageKind.Response,
                        RequestId = request.RequestId,
                        Error = "argumentsJson must be a JSON object.",
                        Code = "invalid_argument"
                    }, cancellationToken).ConfigureAwait(false);
                    return;
                }
            } catch (Exception ex) {
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"Invalid argumentsJson: {ex.Message}",
                    Code = "invalid_json"
                }, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var timeoutSeconds = request.ToolTimeoutSeconds ?? _options.ToolTimeoutSeconds;
        if (timeoutSeconds < 0) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = "toolTimeoutSeconds must be a non-negative integer.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var call = new ToolCall(
            callId: request.RequestId + ":invoke",
            name: toolName,
            input: request.ArgumentsJson,
            arguments: arguments,
            raw: new JsonObject());
        var output = await ExecuteToolAsync(
                threadId: string.Empty,
                userRequest: string.Empty,
                call: call,
                toolTimeoutSeconds: timeoutSeconds,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await WriteAsync(writer, new InvokeToolResultMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            ToolName = toolName,
            Output = output
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleChatRequestAsync(IntelligenceXClient client, StreamWriter writer, ChatRequest request, CancellationToken cancellationToken) {
        var requestId = (request.RequestId ?? string.Empty).Trim();
        if (requestId.Length == 0) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = null,
                Error = "requestId is required.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(request.Text)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = requestId,
                Error = "Text cannot be empty.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!TryValidateChatRequestOptions(request.Options, out var optionsValidationError)) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = requestId,
                Error = optionsValidationError ?? "Invalid chat options.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var run = new ChatRun(
            chatRequestId: requestId,
            cts: CancellationTokenSource.CreateLinkedTokenSource(cancellationToken),
            client: client,
            writer: writer,
            request: request);
        var queueLimit = ResolveSessionExecutionQueueLimit(_options.SessionExecutionQueueLimit);
        var queuePosition = 0;
        var queueRejected = false;
        var duplicateRequestId = false;
        lock (_chatRunLock) {
            var queuedCount = GetQueuedChatRunCountNoLock();
            if (queueLimit > 0 && queuedCount >= queueLimit) {
                queueRejected = true;
            } else if (!_chatRunsByRequestId.TryAdd(run.ChatRequestId, run)) {
                duplicateRequestId = true;
            } else {
                var turnsAhead = (_activeChat is { IsCompleted: false } ? 1 : 0) + queuedCount;
                queuePosition = turnsAhead + 1;
                run.QueuePositionAtEnqueue = queuePosition;
                _queuedChats.Enqueue(run);
                if (_chatRunPumpTask is null || _chatRunPumpTask.IsCompleted) {
                    _chatRunPumpTask = Task.Run(() => RunQueuedChatPumpAsync(cancellationToken), CancellationToken.None);
                }
            }
        }

        if (duplicateRequestId) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = requestId,
                Error = $"A chat request with requestId '{requestId}' is already queued or running.",
                Code = "chat_request_id_conflict"
            }, cancellationToken).ConfigureAwait(false);
            run.MarkCompleted();
            return;
        }

        if (queueRejected) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = requestId,
                Error = $"Chat execution queue is full (limit={queueLimit}).",
                Code = "chat_queue_full"
            }, cancellationToken).ConfigureAwait(false);
            run.Cancel();
            run.MarkCompleted();
            return;
        }

        try {
            var acceptedThreadHint = ResolveRecoveredThreadAlias(request.ThreadId) ?? string.Empty;
            await TryWriteStatusAsync(
                    writer,
                    requestId,
                    acceptedThreadHint,
                    status: ChatStatusCodes.Accepted,
                    message: "Request accepted.")
                .ConfigureAwait(false);

            if (queuePosition > 1) {
                var queueThreadHint = acceptedThreadHint;
                if (string.IsNullOrWhiteSpace(queueThreadHint) && !request.NewThread) {
                    queueThreadHint = ResolveRecoveredThreadAlias(GetActiveThreadIdSnapshot()) ?? string.Empty;
                }

                await TryWriteStatusAsync(
                        writer,
                        requestId,
                        queueThreadHint,
                        status: ChatStatusCodes.TurnQueued,
                        message: BuildSessionLaneQueuedStatusMessage(queuePosition))
                    .ConfigureAwait(false);
                StartSessionQueueWaitHeartbeat(run, cancellationToken);
            } else {
                await TryWriteStatusAsync(
                        writer,
                        requestId,
                        string.Empty,
                        status: ChatStatusCodes.Thinking,
                        message: "Entering execution lane...")
                    .ConfigureAwait(false);
            }
        } finally {
            // The queue pump may be scheduled immediately. Do not allow execution statuses to
            // overtake the admission statuses on faster worker threads.
            run.MarkAdmissionReady();
        }
    }

    private async Task RunQueuedChatPumpAsync(CancellationToken cancellationToken) {
        while (!cancellationToken.IsCancellationRequested) {
            ChatRun? run;
            lock (_chatRunLock) {
                if (_queuedChats.Count == 0) {
                    _chatRunPumpTask = null;
                    return;
                }

                run = _queuedChats.Dequeue();
                _activeChat = run;
                run.MarkStarted();
            }

            run.Task = ExecuteAdmittedChatRunAsync(run, cancellationToken);
            try {
                await run.Task.ConfigureAwait(false);
            } catch {
                // Request-scoped execution writes its own error responses; keep lane pump alive.
            } finally {
                run.MarkCompleted();
                lock (_chatRunLock) {
                    if (ReferenceEquals(_activeChat, run)) {
                        _activeChat = null;
                    }
                    _chatRunsByRequestId.Remove(run.ChatRequestId);
                }
            }
        }

        lock (_chatRunLock) {
            _chatRunPumpTask = null;
        }
    }

    private async Task ExecuteAdmittedChatRunAsync(ChatRun run, CancellationToken sessionCancellationToken) {
        await run.WaitForAdmissionAsync(sessionCancellationToken).ConfigureAwait(false);
        await ExecuteQueuedChatRunAsync(run, sessionCancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteQueuedChatRunAsync(ChatRun run, CancellationToken sessionCancellationToken) {
        var request = run.Request with {
            RequestId = run.ChatRequestId
        };
        var writer = run.Writer;
        var client = run.Client;

        var requestThreadId = ResolveRecoveredThreadAlias(request.ThreadId);
        // A conversation of its own has nothing to do with the thread that happens to be active.
        var routedActiveThreadId = request.NewThread ? string.Empty : ResolveRecoveredThreadAlias(GetActiveThreadIdSnapshot());
        var preflightThreadId = !string.IsNullOrWhiteSpace(requestThreadId)
            ? requestThreadId
            : !string.IsNullOrWhiteSpace(routedActiveThreadId)
                ? routedActiveThreadId
                : string.Empty;
        long? ensureThreadMs = null;

        var globalLane = ResolveGlobalExecutionLane(ResolveGlobalExecutionLaneConcurrency(_options.GlobalExecutionLaneConcurrency));
        var enteredGlobalLane = false;

        try {
            if (globalLane is not null) {
                await WaitForGlobalExecutionLaneAsync(globalLane, run, preflightThreadId).ConfigureAwait(false);
                enteredGlobalLane = true;
            }

            await TryWriteStatusAsync(
                    writer,
                    request.RequestId,
                    preflightThreadId,
                    status: ChatStatusCodes.Thinking,
                    message: "Preparing conversation context...")
                .ConfigureAwait(false);

            try {
                var ensureThreadStopwatch = Stopwatch.StartNew();
                var (activeThreadId, startedThread) = await EnsureThreadAsync(client, requestThreadId, routedActiveThreadId, request.Options?.Model, run.Cts.Token)
                    .ConfigureAwait(false);
                ensureThreadMs = Math.Max(0L, ensureThreadStopwatch.ElapsedMilliseconds);
                run.ThreadId = activeThreadId;
                run.LacksHistory = startedThread || !HoldsHistory(client, activeThreadId);
                SetActiveThreadId(activeThreadId);

                var normalizedActiveThreadId = (activeThreadId ?? string.Empty).Trim();
                if (normalizedActiveThreadId.Length > 0) {
                    if (!string.IsNullOrWhiteSpace(requestThreadId)
                        && !string.Equals(requestThreadId, normalizedActiveThreadId, StringComparison.Ordinal)) {
                        RememberRecoveredThreadAlias(requestThreadId, normalizedActiveThreadId);
                    }

                    if (!string.IsNullOrWhiteSpace(routedActiveThreadId)
                        && !string.Equals(routedActiveThreadId, normalizedActiveThreadId, StringComparison.Ordinal)) {
                        RememberRecoveredThreadAlias(routedActiveThreadId, normalizedActiveThreadId);
                    }
                }

                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        normalizedActiveThreadId,
                        status: ChatStatusCodes.ContextReady,
                        message: "Conversation context ready.")
                    .ConfigureAwait(false);
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        normalizedActiveThreadId,
                        status: ChatStatusCodes.Thinking,
                        message: "Starting routing and planning...")
                    .ConfigureAwait(false);
            } catch (OperationCanceledException) when (run.Cts.IsCancellationRequested && !sessionCancellationToken.IsCancellationRequested) {
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        preflightThreadId,
                        status: ChatStatusCodes.Error,
                        message: "Chat canceled by client.")
                    .ConfigureAwait(false);
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = "Chat canceled by client.",
                    Code = "chat_canceled"
                }, CancellationToken.None).ConfigureAwait(false);
                return;
            } catch (OperationCanceledException) when (sessionCancellationToken.IsCancellationRequested) {
                // Session shutting down.
                return;
            } catch (OpenAIAuthenticationRequiredException) {
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        preflightThreadId,
                        status: ChatStatusCodes.Error,
                        message: "Authentication required.")
                    .ConfigureAwait(false);
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = "Not signed in, or the sign-in has expired. Sign in and ask again.",
                    Code = "not_authenticated"
                }, CancellationToken.None).ConfigureAwait(false);
                return;
            } catch (Exception ex) {
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        preflightThreadId,
                        status: ChatStatusCodes.Error,
                        message: "Chat failed: " + ex.Message)
                    .ConfigureAwait(false);
                await WriteAsync(writer, new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"Chat failed: {ex.Message}",
                    Code = "chat_failed"
                }, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            IDisposable? deltaSubscription = null;
            var startedAtUtc = DateTime.UtcNow;
            long firstDeltaUtcTicks = 0;
            TokenUsageDto? usageDto = null;
            var toolCallsCount = 0;
            var toolRounds = 0;
            var projectionFallbackCount = 0;
            long? weightedSubsetSelectionMs = null;
            long? resolveModelMs = null;
            IReadOnlyList<ToolErrorMetricDto>? toolErrors = null;
            IReadOnlyList<TurnCounterMetricDto>? autonomyCounters = null;
            var outcome = "ok";
            string? outcomeCode = null;
            var threadIdForDelta = run.ThreadId ?? string.Empty;
            var requestedModel = NormalizeModelTelemetryValue(request.Options?.Model);
            var runtimeDefaultModel = NormalizeModelTelemetryValue(_options.Model);
            var telemetryModel = ResolveEffectiveTurnModelForTelemetry(
                resolvedModel: null,
                requestedModel,
                runtimeDefaultModel);
            var bufferDraftDeltasForSmartReview = ShouldBufferDraftDeltasForSmartReview(request);
            var deltaWrites = new ChatDeltaWriteQueue(
                delta => TryWriteDeltaAsync(writer, request.RequestId, threadIdForDelta, delta));
            ChatMetricsMessage? turnMetrics = null;
            ChatServiceMessage? turnResponse = null;
            async Task CompleteDeltaWritesAsync() {
                deltaSubscription?.Dispose();
                deltaSubscription = null;
                await deltaWrites.CompleteAsync().ConfigureAwait(false);
            }

            BeginTurnTimelineCapture(request.RequestId);
            try {
                if (bufferDraftDeltasForSmartReview) {
                    await TryWriteStatusAsync(
                            writer,
                            request.RequestId,
                            threadIdForDelta,
                            status: ChatStatusCodes.PhaseReview,
                            message: "Drafting response and applying quality review before display...")
                        .ConfigureAwait(false);
                }

                deltaSubscription = client.SubscribeDelta(delta => {
                    // Best-effort TTFT tracking: latch the first delta timestamp once.
                    if (firstDeltaUtcTicks == 0) {
                        _ = Interlocked.CompareExchange(ref firstDeltaUtcTicks, DateTime.UtcNow.Ticks, 0);
                    }
                    if (!ShouldPublishAssistantDelta(
                            bufferDraftDeltasForSmartReview,
                            Volatile.Read(ref _assistantDeltaSuppressionDepth))) {
                        return;
                    }
                    _ = deltaWrites.TryEnqueue(delta);
                });

                var result = await RunChatOnCurrentThreadAsync(client, writer, request, threadIdForDelta, run, run.Cts.Token)
                    .ConfigureAwait(false);
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                usageDto = MapUsage(result.Usage);
                RememberHistoryIsHeld(client, threadIdForDelta);
                toolCallsCount = result.ToolCallsCount;
                toolRounds = result.ToolRounds;
                projectionFallbackCount = result.ProjectionFallbackCount;
                weightedSubsetSelectionMs = result.WeightedSubsetSelectionMs;
                resolveModelMs = result.ResolveModelMs;
                toolErrors = result.ToolErrors;
                autonomyCounters = result.AutonomyCounters;
                telemetryModel = ResolveEffectiveTurnModelForTelemetry(
                    result.ResolvedModel,
                    requestedModel,
                    runtimeDefaultModel);
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        threadIdForDelta,
                        status: ChatStatusCodes.Done,
                        message: "Turn completed.")
                    .ConfigureAwait(false);
                turnResponse = result.Result;

                await TryRecordRecentModelAsync(telemetryModel, CancellationToken.None).ConfigureAwait(false);
            } catch (OpenAIAuthenticationRequiredException) {
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                outcome = "error";
                outcomeCode = "not_authenticated";
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        threadIdForDelta,
                        status: ChatStatusCodes.Error,
                        message: "Authentication required.")
                    .ConfigureAwait(false);
                turnResponse = new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = "Not signed in, or the sign-in has expired. Sign in and ask again.",
                    Code = "not_authenticated"
                };
            } catch (OperationCanceledException) when (run.Cts.IsCancellationRequested && !sessionCancellationToken.IsCancellationRequested) {
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                outcome = "canceled";
                outcomeCode = "chat_canceled";
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        threadIdForDelta,
                        status: ChatStatusCodes.Error,
                        message: "Chat canceled by client.")
                    .ConfigureAwait(false);
                turnResponse = new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = "Chat canceled by client.",
                    Code = "chat_canceled"
                };
            } catch (OperationCanceledException ex) when (IsTurnTimeoutCancellation(request, run, sessionCancellationToken, ex.CancellationToken)) {
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                outcome = "timeout";
                outcomeCode = "chat_timeout";
                var turnTimeoutSeconds = ResolveEffectiveTurnTimeoutSeconds(request);
                var timeoutMessage = turnTimeoutSeconds > 0
                    ? $"Chat timed out after {turnTimeoutSeconds}s."
                    : "Chat timed out.";
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        threadIdForDelta,
                        status: ChatStatusCodes.Timeout,
                        message: timeoutMessage)
                    .ConfigureAwait(false);
                turnResponse = new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = timeoutMessage,
                    Code = "chat_timeout"
                };
            } catch (OperationCanceledException) when (sessionCancellationToken.IsCancellationRequested) {
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                // Session shutting down.
                outcome = "canceled";
                outcomeCode = "session_canceled";
            } catch (Exception ex) {
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                outcome = "error";
                outcomeCode = "chat_failed";
                await TryWriteStatusAsync(
                        writer,
                        request.RequestId,
                        threadIdForDelta,
                        status: ChatStatusCodes.Error,
                        message: "Chat failed: " + ex.Message)
                    .ConfigureAwait(false);
                turnResponse = new ErrorMessage {
                    Kind = ChatServiceMessageKind.Response,
                    RequestId = request.RequestId,
                    Error = $"Chat failed: {ex.Message}",
                    Code = "chat_failed"
                };
            } finally {
                await CompleteDeltaWritesAsync().ConfigureAwait(false);
                var completedAtUtc = DateTime.UtcNow;
                var durationMs = (long)Math.Max(0, (completedAtUtc - startedAtUtc).TotalMilliseconds);
                DateTime? firstDeltaAtUtc = null;
                long? ttftMs = null;
                if (firstDeltaUtcTicks != 0) {
                    firstDeltaAtUtc = new DateTime(firstDeltaUtcTicks, DateTimeKind.Utc);
                    ttftMs = (long)Math.Max(0, TimeSpan.FromTicks(firstDeltaUtcTicks - startedAtUtc.Ticks).TotalMilliseconds);
                }

                try {
                    var metricsTransport = ResolveMetricsTransport();
                    var metricsEndpointHost = ResolveMetricsEndpointHost();
                    var timelineEvents = SnapshotTurnTimelineEvents(request.RequestId);
                    var phaseTimings = BuildTurnPhaseTimings(timelineEvents);
                    var autonomyTelemetry = BuildAutonomyTelemetrySummary(
                        toolRounds: toolRounds,
                        projectionFallbackCount: projectionFallbackCount,
                        toolErrors: toolErrors,
                        autonomyCounters: autonomyCounters,
                        completed: string.Equals(outcome, "ok", StringComparison.OrdinalIgnoreCase));
                    turnMetrics = new ChatMetricsMessage {
                        Kind = ChatServiceMessageKind.Event,
                        RequestId = request.RequestId,
                        ThreadId = threadIdForDelta,
                        StartedAtUtc = startedAtUtc,
                        FirstDeltaAtUtc = firstDeltaAtUtc,
                        CompletedAtUtc = completedAtUtc,
                        DurationMs = durationMs,
                        TtftMs = ttftMs,
                        EnsureThreadMs = ensureThreadMs,
                        WeightedSubsetSelectionMs = weightedSubsetSelectionMs,
                        ResolveModelMs = resolveModelMs,
                        Usage = usageDto,
                        ToolCallsCount = toolCallsCount,
                        ToolRounds = toolRounds,
                        ProjectionFallbackCount = projectionFallbackCount,
                        ToolErrors = toolErrors is { Count: > 0 } ? toolErrors : null,
                        AutonomyCounters = autonomyCounters is { Count: > 0 } ? autonomyCounters : null,
                        PhaseTimings = phaseTimings,
                        AutonomyTelemetry = autonomyTelemetry,
                        Model = telemetryModel,
                        RequestedModel = requestedModel,
                        Transport = metricsTransport,
                        EndpointHost = metricsEndpointHost,
                        Outcome = outcome,
                        ErrorCode = outcomeCode
                    };
                } catch {
                    // Metrics are best-effort; keep the terminal response deliverable.
                    turnMetrics = null;
                }

                EndTurnTimelineCapture(request.RequestId);
            }

            // The response is the terminal frame for a request. Keeping metrics and every
            // other event before it lets clients drain a complete ordered turn without a
            // timing grace period or a second UI-specific event listener.
            foreach (var frame in OrderTurnCompletionFrames(turnMetrics, turnResponse)) {
                if (frame is ChatMetricsMessage) {
                    try {
                        await WriteAsync(writer, frame, CancellationToken.None).ConfigureAwait(false);
                    } catch {
                        // Metrics remain best-effort; a metrics write must not suppress the response.
                    }
                    continue;
                }

                await WriteAsync(writer, frame, CancellationToken.None).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (run.Cts.IsCancellationRequested && !sessionCancellationToken.IsCancellationRequested) {
            await TryWriteStatusAsync(
                    writer,
                    request.RequestId,
                    preflightThreadId,
                    status: ChatStatusCodes.Error,
                    message: "Chat canceled by client.")
                .ConfigureAwait(false);
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = "Chat canceled by client.",
                Code = "chat_canceled"
            }, CancellationToken.None).ConfigureAwait(false);
        } catch (OperationCanceledException ex) when (IsTurnTimeoutCancellation(request, run, sessionCancellationToken, ex.CancellationToken)) {
            var turnTimeoutSeconds = ResolveEffectiveTurnTimeoutSeconds(request);
            var timeoutMessage = turnTimeoutSeconds > 0
                ? $"Chat timed out after {turnTimeoutSeconds}s."
                : "Chat timed out.";
            await TryWriteStatusAsync(
                    writer,
                    request.RequestId,
                    preflightThreadId,
                    status: ChatStatusCodes.Timeout,
                    message: timeoutMessage)
                .ConfigureAwait(false);
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = timeoutMessage,
                Code = "chat_timeout"
            }, CancellationToken.None).ConfigureAwait(false);
        } catch (OperationCanceledException) when (sessionCancellationToken.IsCancellationRequested) {
            // Session shutting down.
        } finally {
            if (enteredGlobalLane) {
                try {
                    globalLane?.Release();
                } catch {
                    // Ignore release errors if lane ownership changed due cancellation races.
                }
            }
        }
    }

    internal static ChatServiceMessage[] OrderTurnCompletionFrames(
        ChatMetricsMessage? metrics,
        ChatServiceMessage? response) {
        if (metrics is null) {
            return response is null ? Array.Empty<ChatServiceMessage>() : new[] { response };
        }

        return response is null
            ? new ChatServiceMessage[] { metrics }
            : new ChatServiceMessage[] { metrics, response };
    }

    private int GetQueuedChatRunCountNoLock() {
        return _queuedChats.Count;
    }

    private void StartSessionQueueWaitHeartbeat(ChatRun run, CancellationToken sessionCancellationToken) {
        _ = Task.Run(() => RunSessionQueueWaitHeartbeatAsync(run, sessionCancellationToken), CancellationToken.None);
    }

    private async Task RunSessionQueueWaitHeartbeatAsync(ChatRun run, CancellationToken sessionCancellationToken) {
        var waitStartedUtc = DateTime.UtcNow;
        while (!sessionCancellationToken.IsCancellationRequested) {
            try {
                await Task.Delay(SessionQueueWaitHeartbeatInterval, run.Cts.Token).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                break;
            }

            if (run.Started || run.IsCompleted) {
                break;
            }

            if (!TryGetSessionLaneQueuePosition(run, out var queuePosition)) {
                break;
            }

            var elapsedSeconds = Math.Max(1, (int)Math.Round((DateTime.UtcNow - waitStartedUtc).TotalSeconds));
            await TryWriteStatusAsync(
                    run.Writer,
                    run.ChatRequestId,
                    ResolveQueueStatusThreadHint(run),
                    status: ChatStatusCodes.TurnQueued,
                    message: BuildSessionLaneQueuedHeartbeatStatusMessage(queuePosition, elapsedSeconds))
                .ConfigureAwait(false);
        }
    }

    private bool TryGetSessionLaneQueuePosition(ChatRun run, out int queuePosition) {
        queuePosition = 0;
        lock (_chatRunLock) {
            if (run.IsCompleted || run.Started) {
                return false;
            }

            var turnsAhead = (_activeChat is { IsCompleted: false } ? 1 : 0);
            foreach (var queuedRun in _queuedChats) {
                if (ReferenceEquals(queuedRun, run)) {
                    queuePosition = turnsAhead + 1;
                    return true;
                }

                turnsAhead++;
            }
        }

        return false;
    }

    private string ResolveQueueStatusThreadHint(ChatRun run) {
        var threadHint = ResolveRecoveredThreadAlias(run.Request.ThreadId);
        if (!string.IsNullOrWhiteSpace(threadHint) || run.Request.NewThread) {
            return threadHint;
        }

        return ResolveRecoveredThreadAlias(GetActiveThreadIdSnapshot()) ?? string.Empty;
    }

    private async Task WaitForGlobalExecutionLaneAsync(SemaphoreSlim globalLane, ChatRun run, string threadId) {
        if (globalLane.Wait(0)) {
            return;
        }

        await TryWriteStatusAsync(
                run.Writer,
                run.ChatRequestId,
                threadId,
                status: ChatStatusCodes.ExecutionLaneWaiting,
                message: BuildGlobalLaneWaitingStatusMessage())
            .ConfigureAwait(false);

        var waitStartedUtc = DateTime.UtcNow;
        while (true) {
            if (await globalLane.WaitAsync(GlobalLaneWaitHeartbeatInterval, run.Cts.Token).ConfigureAwait(false)) {
                var waitedSeconds = Math.Max(1, (int)Math.Round((DateTime.UtcNow - waitStartedUtc).TotalSeconds));
                await TryWriteStatusAsync(
                        run.Writer,
                        run.ChatRequestId,
                        threadId,
                        status: ChatStatusCodes.ExecutionLaneAcquired,
                        message: BuildGlobalLaneAcquiredStatusMessage(waitedSeconds))
                    .ConfigureAwait(false);
                return;
            }

            var elapsedSeconds = Math.Max(1, (int)Math.Round((DateTime.UtcNow - waitStartedUtc).TotalSeconds));
            await TryWriteStatusAsync(
                    run.Writer,
                    run.ChatRequestId,
                    threadId,
                    status: ChatStatusCodes.ExecutionLaneWaiting,
                    message: BuildGlobalLaneWaitingHeartbeatStatusMessage(elapsedSeconds))
                .ConfigureAwait(false);
        }
    }

    internal static string BuildSessionLaneQueuedStatusMessage(int queuePosition) {
        return "Queued turn request (" + Math.Max(1, queuePosition) + " in session lane).";
    }

    internal static string BuildSessionLaneQueuedHeartbeatStatusMessage(int queuePosition, int elapsedSeconds) {
        return "Still queued in session lane ("
               + Math.Max(1, queuePosition)
               + " in session lane, waiting "
               + Math.Max(1, elapsedSeconds)
               + "s).";
    }

    internal static string BuildGlobalLaneWaitingStatusMessage() {
        return "Waiting for global execution lane...";
    }

    internal static string BuildGlobalLaneWaitingHeartbeatStatusMessage(int elapsedSeconds) {
        return "Still waiting for global execution lane ("
               + Math.Max(1, elapsedSeconds)
               + "s elapsed).";
    }

    internal static string BuildGlobalLaneAcquiredStatusMessage(int waitedSeconds) {
        var boundedSeconds = Math.Max(1, waitedSeconds);
        if (boundedSeconds <= 1) {
            return "Global execution lane acquired.";
        }

        return "Global execution lane acquired after " + boundedSeconds + "s wait.";
    }

    private int ResolveEffectiveTurnTimeoutSeconds(ChatRequest request) {
        return request.Options?.TurnTimeoutSeconds ?? _options.TurnTimeoutSeconds;
    }

    private bool IsTurnTimeoutCancellation(
        ChatRequest request,
        ChatRun run,
        CancellationToken sessionCancellationToken,
        CancellationToken exceptionCancellationToken) {
        return ShouldClassifyTurnTimeoutCancellation(
            effectiveTurnTimeoutSeconds: ResolveEffectiveTurnTimeoutSeconds(request),
            runTurnTimeoutCancellationMarked: run.TurnTimeoutCancellationMarked,
            runCancellationRequested: run.Cts.IsCancellationRequested,
            sessionCancellationRequested: sessionCancellationToken.IsCancellationRequested,
            exceptionCancellationToken);
    }

    internal static bool ShouldClassifyTurnTimeoutCancellation(
        int effectiveTurnTimeoutSeconds,
        bool runTurnTimeoutCancellationMarked,
        bool runCancellationRequested,
        bool sessionCancellationRequested,
        CancellationToken exceptionCancellationToken) {
        if (runCancellationRequested || sessionCancellationRequested) {
            return false;
        }

        if (effectiveTurnTimeoutSeconds <= 0) {
            return false;
        }

        if (!runTurnTimeoutCancellationMarked) {
            return false;
        }

        return exceptionCancellationToken.CanBeCanceled
               && exceptionCancellationToken.IsCancellationRequested;
    }

    internal string? ActiveThreadIdForTesting => GetActiveThreadIdSnapshot();

    private string? GetActiveThreadIdSnapshot() {
        lock (_chatRunLock) {
            return _activeThreadId;
        }
    }

    private void SetActiveThreadId(string? activeThreadId) {
        var normalized = (activeThreadId ?? string.Empty).Trim();
        lock (_chatRunLock) {
            _activeThreadId = normalized.Length == 0 ? null : normalized;
        }
    }

    private void ClearActiveThreadId() {
        lock (_chatRunLock) {
            _activeThreadId = null;
        }
    }

    private static bool TryValidateChatRequestOptions(ChatRequestOptions? options, out string? error) {
        error = null;
        if (options is null) {
            return true;
        }

        if (options.MaxToolRounds < ChatRequestOptionLimits.MinToolRounds || options.MaxToolRounds > ChatRequestOptionLimits.MaxToolRounds) {
            error = $"maxToolRounds must be between {ChatRequestOptionLimits.MinToolRounds} and {ChatRequestOptionLimits.MaxToolRounds}.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(options.ParallelToolMode)) {
            var normalizedParallelMode = NormalizeParallelToolMode(options.ParallelToolMode);
            var explicitAuto = string.Equals(options.ParallelToolMode.Trim(), ParallelToolModeAuto, StringComparison.OrdinalIgnoreCase);
            if (normalizedParallelMode == ParallelToolModeAuto && !explicitAuto) {
                error = "parallelToolMode must be one of: auto, force_serial, allow_parallel.";
                return false;
            }
        }

        if (options.MaxCandidateTools.HasValue) {
            var maxCandidateTools = options.MaxCandidateTools.Value;
            if (maxCandidateTools < ChatRequestOptionLimits.MinCandidateTools || maxCandidateTools > ChatRequestOptionLimits.MaxCandidateTools) {
                error = $"maxCandidateTools must be between {ChatRequestOptionLimits.MinCandidateTools} and {ChatRequestOptionLimits.MaxCandidateTools}.";
                return false;
            }
        }

        if (!TryValidateSelectorOptionValues(options.EnabledTools, "enabledTools", out error)) {
            return false;
        }

        if (!TryValidateSelectorOptionValues(options.DisabledTools, "disabledTools", out error)) {
            return false;
        }

        if (!TryValidateSelectorOptionValues(options.EnabledPackIds, "enabledPackIds", out error)) {
            return false;
        }

        if (!TryValidateSelectorOptionValues(options.DisabledPackIds, "disabledPackIds", out error)) {
            return false;
        }

        if (options.TurnTimeoutSeconds.HasValue) {
            var turnTimeout = options.TurnTimeoutSeconds.Value;
            if (turnTimeout < ChatRequestOptionLimits.MinTimeoutSeconds || turnTimeout > ChatRequestOptionLimits.MaxTimeoutSeconds) {
                error = $"turnTimeoutSeconds must be between {ChatRequestOptionLimits.MinTimeoutSeconds} and {ChatRequestOptionLimits.MaxTimeoutSeconds}.";
                return false;
            }
        }

        if (options.ToolTimeoutSeconds.HasValue) {
            var toolTimeout = options.ToolTimeoutSeconds.Value;
            if (toolTimeout < ChatRequestOptionLimits.MinTimeoutSeconds || toolTimeout > ChatRequestOptionLimits.MaxTimeoutSeconds) {
                error = $"toolTimeoutSeconds must be between {ChatRequestOptionLimits.MinTimeoutSeconds} and {ChatRequestOptionLimits.MaxTimeoutSeconds}.";
                return false;
            }
        }

        if (options.Temperature.HasValue) {
            var temperature = options.Temperature.Value;
            if (double.IsNaN(temperature) || double.IsInfinity(temperature) || temperature < 0d || temperature > 2d) {
                error = "temperature must be between 0 and 2.";
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateSelectorOptionValues(string[]? values, string optionName, out string? error) {
        error = null;
        if (values is null) {
            return true;
        }

        if (values.Length > ChatRequestOptionLimits.MaxToolSelectors) {
            error = $"{optionName} must include at most {ChatRequestOptionLimits.MaxToolSelectors} entries.";
            return false;
        }

        for (var i = 0; i < values.Length; i++) {
            var rawValue = values[i] ?? string.Empty;
            if (rawValue.Length > ChatRequestOptionLimits.MaxToolSelectorLength) {
                error = $"{optionName} entries must be at most {ChatRequestOptionLimits.MaxToolSelectorLength} characters.";
                return false;
            }

            if (rawValue.Trim().Length == 0) {
                continue;
            }
        }

        return true;
    }

    private static TokenUsageDto? MapUsage(TurnUsage? usage) {
        if (usage is null) {
            return null;
        }
        return new TokenUsageDto {
            PromptTokens = usage.InputTokens,
            CompletionTokens = usage.OutputTokens,
            TotalTokens = usage.TotalTokens,
            CachedPromptTokens = usage.CachedInputTokens,
            ReasoningTokens = usage.ReasoningTokens
        };
    }

    internal static string? ResolveEffectiveTurnModelForTelemetry(string? resolvedModel, string? requestedModel, string? runtimeDefaultModel) {
        var resolved = NormalizeModelTelemetryValue(resolvedModel);
        if (resolved is not null) {
            return resolved;
        }

        var requested = NormalizeModelTelemetryValue(requestedModel);
        if (requested is not null) {
            return requested;
        }

        return NormalizeModelTelemetryValue(runtimeDefaultModel);
    }

    private static string? NormalizeModelTelemetryValue(string? model) {
        var normalized = (model ?? string.Empty).Trim();
        return normalized.Length == 0 ? null : normalized;
    }

    private string ResolveMetricsTransport() {
        return _options.OpenAITransport switch {
            OpenAITransportKind.Native => "native",
            OpenAITransportKind.AppServer => "appserver",
            OpenAITransportKind.CompatibleHttp => "compatible-http",
            OpenAITransportKind.CopilotNative => "copilot-native",
            _ => "unknown"
        };
    }

    private string? ResolveMetricsEndpointHost() {
        var raw = (_options.OpenAIBaseUrl ?? string.Empty).Trim();
        if (raw.Length == 0 || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)) {
            return null;
        }

        var host = (uri.Host ?? string.Empty).Trim();
        return host.Length == 0 ? null : host;
    }

    private async Task HandleCancelChatAsync(StreamWriter writer, CancelChatRequest request, CancellationToken cancellationToken) {
        var chatRequestId = (request.ChatRequestId ?? string.Empty).Trim();
        if (chatRequestId.Length == 0) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = "chatRequestId is required.",
                Code = "invalid_argument"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        ChatRun? active;
        var removedQueuedRun = false;
        lock (_chatRunLock) {
            _chatRunsByRequestId.TryGetValue(chatRequestId, out active);
            if (active is not null && !active.Started && !active.IsCompleted) {
                RemoveQueuedRunFromQueueNoLock(active);
                _chatRunsByRequestId.Remove(chatRequestId);
                removedQueuedRun = true;
            }
        }

        if (active is null || active.IsCompleted) {
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = request.RequestId,
                Error = $"Chat request '{chatRequestId}' not found.",
                Code = "chat_not_found"
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        active.Cancel();
        if (removedQueuedRun) {
            active.MarkCompleted();
            await WriteAsync(writer, new ErrorMessage {
                Kind = ChatServiceMessageKind.Response,
                RequestId = chatRequestId,
                Error = "Chat canceled before execution by client.",
                Code = "chat_canceled"
            }, cancellationToken).ConfigureAwait(false);
        }
        await WriteAsync(writer, new AckMessage {
            Kind = ChatServiceMessageKind.Response,
            RequestId = request.RequestId,
            Ok = true,
            Message = "Cancel requested."
        }, cancellationToken).ConfigureAwait(false);
    }

    private void RemoveQueuedRunFromQueueNoLock(ChatRun target) {
        if (_queuedChats.Count == 0) {
            return;
        }

        var retained = new Queue<ChatRun>(_queuedChats.Count);
        while (_queuedChats.Count > 0) {
            var current = _queuedChats.Dequeue();
            if (!ReferenceEquals(current, target)) {
                retained.Enqueue(current);
            }
        }

        while (retained.Count > 0) {
            _queuedChats.Enqueue(retained.Dequeue());
        }
    }

    private async Task CancelActiveChatIfAnyAsync() {
        ChatRun[] runs;
        Task? pumpTask;
        lock (_chatRunLock) {
            runs = _chatRunsByRequestId.Values.ToArray();
            _chatRunsByRequestId.Clear();
            _queuedChats.Clear();
            _activeChat = null;
            pumpTask = _chatRunPumpTask;
        }

        for (var i = 0; i < runs.Length; i++) {
            runs[i].Cancel();
        }

        for (var i = 0; i < runs.Length; i++) {
            if (runs[i].Task is null) {
                continue;
            }

            try {
                await runs[i].Task!.ConfigureAwait(false);
            } catch {
                // Ignore.
            }
        }

        if (pumpTask is not null) {
            try {
                await pumpTask.ConfigureAwait(false);
            } catch {
                // Ignore.
            }
        }

        lock (_chatRunLock) {
            _chatRunPumpTask = null;
        }

        ClearActiveThreadId();
    }

}
