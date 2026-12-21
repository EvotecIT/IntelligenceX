using System;
using System.Collections.Generic;

namespace IntelligenceX.OpenAI;

/// <summary>
/// Shared helpers for OpenAI/Codex model identifiers used across IntelligenceX.
/// </summary>
public static class OpenAIModelCatalog {
    /// <summary>
    /// Default OpenAI model for new IntelligenceX sessions and reviewer runs. It follows the default model Codex reports.
    /// </summary>
    public const string DefaultModel = "gpt-6.2-sol";

    /// <summary>
    /// Default model for low-latency text, image, and audio Realtime sessions.
    /// </summary>
    public const string DefaultRealtimeModel = "gpt-realtime-2.1";

    /// <summary>
    /// Default model for full-duplex GPT-Live sessions (<c>/v1/live/sessions</c>). It accepts live video input.
    /// </summary>
    public const string DefaultLiveModel = "gpt-live-1.2";

    /// <summary>
    /// GPT-Live models that accept a WebRTC video track alongside microphone audio.
    /// </summary>
    public static IReadOnlyList<string> LiveVideoModels { get; } = new[] { DefaultLiveModel };

    /// <summary>
    /// Returns whether a GPT-Live model accepts video input.
    /// </summary>
    public static bool SupportsLiveVideoInput(string? model) {
        if (string.IsNullOrWhiteSpace(model)) {
            return false;
        }
        foreach (var candidate in LiveVideoModels) {
            if (string.Equals(candidate, model!.Trim(), StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Current default model used by OpenAI's image-generation capability.
    /// </summary>
    public const string DefaultImageModel = "gpt-image-2";

    private static readonly string[] BaselineFallbackModels = {
        DefaultModel,
        "gpt-6.2-astra",
        "gpt-6.3-astra",
        "gpt-6.1-terra",
        "gpt-6.1-sol",
        "gpt-6-astra",
        "gpt-6-sol",
        "gpt-6-luna",
        "gpt-5.6-sol",
        "gpt-5.6-terra",
        "gpt-5.6-luna",
        "gpt-5.5",
        "gpt-5.4",
        "gpt-5.4-codex",
        "gpt-5-mini",
        "gpt-5-nano",
        "gpt-5.3",
        "gpt-5.3-codex",
        "gpt-5.2",
        "gpt-5.2-codex",
        "gpt-5.1",
        "gpt-5.1-codex"
    };

    /// <summary>
    /// Normalizes provider-prefixed model identifiers while preserving known mode suffixes such as <c>/fast</c>.
    /// </summary>
    public static string NormalizeModelId(string? model, string? fallback = null) {
        var value = string.IsNullOrWhiteSpace(model) ? fallback : model;
        if (string.IsNullOrWhiteSpace(value)) {
            return DefaultModel;
        }

        var trimmed = value!.Trim();
        var rawParts = trimmed.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<string>(rawParts.Length);
        for (var i = 0; i < rawParts.Length; i++) {
            var part = rawParts[i].Trim();
            if (part.Length > 0) {
                parts.Add(part);
            }
        }

        if (parts.Count <= 1) {
            return trimmed;
        }

        var firstModeIndex = parts.Count;
        while (firstModeIndex > 0 && IsModeToken(parts[firstModeIndex - 1])) {
            firstModeIndex--;
        }
        if (firstModeIndex > 0 && firstModeIndex < parts.Count) {
            return string.Join("/", parts.GetRange(firstModeIndex - 1, parts.Count - firstModeIndex + 1));
        }

        return parts[parts.Count - 1];
    }

    /// <summary>
    /// Returns the normalized base model id without known OpenAI mode suffixes such as <c>/fast</c> or <c>/spark</c>.
    /// </summary>
    public static string NormalizeBaseModelId(string? model, string? fallback = null) {
        var normalized = NormalizeModelId(model, fallback).Trim();
        var rawParts = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<string>(rawParts.Length);
        for (var i = 0; i < rawParts.Length; i++) {
            var part = rawParts[i].Trim();
            if (part.Length > 0) {
                parts.Add(part);
            }
        }

        while (parts.Count > 1 && IsModeToken(parts[parts.Count - 1])) {
            parts.RemoveAt(parts.Count - 1);
        }

        return parts.Count == 0 ? DefaultModel : string.Join("/", parts);
    }

    internal static IReadOnlyList<string> GetBaselineFallbackModels() => BaselineFallbackModels;

    internal static int CompareChatGptFallbackPriority(string currentModel, string left, string right) {
        var leftScore = GetChatGptFallbackScore(currentModel, left);
        var rightScore = GetChatGptFallbackScore(currentModel, right);
        if (leftScore != rightScore) {
            return rightScore.CompareTo(leftScore);
        }
        return string.CompareOrdinal(left, right);
    }

    /// <summary>
    /// Classifies usage events into stable surface buckets, including fast-tier Codex usage when exposed by telemetry.
    /// </summary>
    /// <param name="surface">Raw product surface identifier.</param>
    /// <param name="processingTier">Optional processing tier or service tier identifier.</param>
    /// <returns>A normalized surface bucket name.</returns>
    public static string ClassifyProductSurface(string? surface, string? processingTier = null) {
        var normalizedSurface = string.IsNullOrWhiteSpace(surface) ? string.Empty : surface!.Trim().ToLowerInvariant();
        var normalizedTier = string.IsNullOrWhiteSpace(processingTier) ? string.Empty : processingTier!.Trim().ToLowerInvariant();

        var isFast = ContainsFastQualifier(normalizedSurface) ||
                     normalizedTier.IndexOf("fast", StringComparison.Ordinal) >= 0 ||
                     normalizedTier.IndexOf("priority", StringComparison.Ordinal) >= 0;
        var isSpark = normalizedSurface.IndexOf("spark", StringComparison.Ordinal) >= 0;
        var isCodex = normalizedSurface.IndexOf("codex", StringComparison.Ordinal) >= 0;

        if (isSpark) {
            return isFast ? "spark-fast" : "spark";
        }
        if (isCodex) {
            return isFast ? "codex-fast" : "codex";
        }
        if (isFast) {
            return "fast";
        }
        return string.IsNullOrWhiteSpace(normalizedSurface) ? "unknown" : normalizedSurface;
    }

    private static int GetChatGptFallbackScore(string currentModel, string candidate) {
        var current = NormalizeModelId(currentModel, DefaultModel).ToLowerInvariant();
        var normalized = NormalizeModelId(candidate, DefaultModel).ToLowerInvariant();

        var score = 0;
        var versionScore = TryGetGptVersionScore(normalized);
        if (versionScore.HasValue) {
            score += versionScore.Value;
        }
        score += GetNamedTierScore(normalized);

        if (normalized.IndexOf("codex", StringComparison.Ordinal) >= 0) {
            score += 30;
        }

        if (HasSameQualifier(current, normalized,
                delegate(string value) { return value.IndexOf("codex", StringComparison.Ordinal) >= 0; })) {
            score += 8;
        }
        score += ScoreModeAffinity(
            current,
            normalized,
            delegate(string value) { return value.IndexOf("spark", StringComparison.Ordinal) >= 0; },
            reward: 14,
            penalty: 8);
        score += ScoreModeAffinity(
            current,
            normalized,
            ContainsFastQualifier,
            reward: 10,
            penalty: 6);

        return score;
    }

    private static int ScoreModeAffinity(string current, string candidate, Func<string, bool> detector, int reward, int penalty) {
        var currentHasMode = detector(current);
        var candidateHasMode = detector(candidate);
        if (currentHasMode == candidateHasMode) {
            return reward;
        }
        return candidateHasMode ? -penalty : 0;
    }

    private static bool HasSameQualifier(string current, string candidate, Func<string, bool> detector) {
        return detector(current) == detector(candidate);
    }

    private static bool ContainsFastQualifier(string value) {
        return value.IndexOf("fast", StringComparison.Ordinal) >= 0;
    }

    private static int? TryGetGptVersionScore(string value) {
        var index = value.IndexOf("gpt-", StringComparison.Ordinal);
        if (index < 0) {
            return null;
        }

        index += "gpt-".Length;
        var majorStart = index;
        while (index < value.Length && char.IsDigit(value[index])) {
            index++;
        }
        if (index == majorStart ||
            !int.TryParse(value.Substring(majorStart, index - majorStart), out var major) ||
            major > 1000) {
            return null;
        }

        var minor = 0;
        if (index < value.Length && value[index] == '.') {
            index++;
            var minorStart = index;
            while (index < value.Length && char.IsDigit(value[index])) {
                index++;
            }
            if (index == minorStart ||
                !int.TryParse(value.Substring(minorStart, index - minorStart), out minor) ||
                minor > 999) {
                return null;
            }
        }

        // A minor version step outweighs every tier and qualifier bonus, so a newer generation always ranks first.
        return major * 100_000 + minor * 1_000;
    }

    private static int GetNamedTierScore(string value) {
        var baseModel = NormalizeBaseModelId(value);
        if (baseModel.IndexOf("gpt-", StringComparison.Ordinal) < 0) {
            return 0;
        }
        if (baseModel.EndsWith("-astra", StringComparison.Ordinal)) {
            return 300;
        }
        if (baseModel.EndsWith("-sol", StringComparison.Ordinal)) {
            return 200;
        }
        if (baseModel.EndsWith("-terra", StringComparison.Ordinal)) {
            return 150;
        }
        if (baseModel.EndsWith("-luna", StringComparison.Ordinal)) {
            return 100;
        }
        return 0;
    }

    private static bool IsModeToken(string value) {
        return value.Equals("fast", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("spark", StringComparison.OrdinalIgnoreCase);
    }
}
