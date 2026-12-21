using System;

namespace IntelligenceX.OpenAI.Live;

/// <summary>
/// How readily GPT-Live starts speaking after the user pauses.
/// </summary>
public enum OpenAILiveSpeechEagerness {
    /// <summary>Waits longer before answering.</summary>
    Low,
    /// <summary>The service default.</summary>
    Medium,
    /// <summary>Answers as soon as the user pauses.</summary>
    High
}

/// <summary>
/// Where GPT-Live sends work it cannot answer by itself.
/// </summary>
public enum OpenAILiveDelegationType {
    /// <summary>The app receives delegation events and answers them itself.</summary>
    Client,
    /// <summary>OpenAI runs a Responses model for each delegation.</summary>
    Responses
}

/// <summary>
/// Responses delegation settings for a GPT-Live session.
/// </summary>
public sealed class OpenAILiveDelegation {
    /// <summary>Delegation target.</summary>
    public OpenAILiveDelegationType Type { get; set; } = OpenAILiveDelegationType.Client;

    /// <summary>Responses model used when <see cref="Type"/> is <see cref="OpenAILiveDelegationType.Responses"/>.</summary>
    public string? ResponsesModel { get; set; }

    /// <summary>Optional instructions for the delegated Responses model.</summary>
    public string? ResponsesInstructions { get; set; }
}

/// <summary>
/// Session settings sent to <c>POST /v1/live/sessions</c>. Model, instructions and voice
/// cannot change after the session starts.
/// </summary>
public sealed class OpenAILiveSessionOptions {
    /// <summary>GPT-Live model. Defaults to <see cref="OpenAIModelCatalog.DefaultLiveModel"/>.</summary>
    public string Model { get; set; } = OpenAIModelCatalog.DefaultLiveModel;

    /// <summary>Frontend instructions for the voice model.</summary>
    public string? Instructions { get; set; }

    /// <summary>Built-in output voice from <see cref="OpenAILiveVoices"/>. Defaults to <c>marin</c>.</summary>
    public string? Voice { get; set; } = OpenAILiveVoices.Marin;

    /// <summary>Custom voice ID. When set, it is sent instead of <see cref="Voice"/>.</summary>
    public string? CustomVoiceId { get; set; }

    /// <summary>Optional turn-taking eagerness. The service default is medium.</summary>
    public OpenAILiveSpeechEagerness? SpeechEagerness { get; set; }

    /// <summary>Optional delegation settings.</summary>
    public OpenAILiveDelegation? Delegation { get; set; }

    /// <summary>Whether OpenAI stores the session. Omitted when null.</summary>
    public bool? Store { get; set; }

    /// <summary>
    /// Requires the WebRTC offer to carry a video section. Only models in
    /// <see cref="OpenAIModelCatalog.LiveVideoModels"/> accept video.
    /// </summary>
    public bool SendsVideo { get; set; }

    internal void Validate() {
        if (string.IsNullOrWhiteSpace(Model)) {
            throw new ArgumentException("A GPT-Live model is required.", nameof(Model));
        }
        Model = Model.Trim();
        if (SendsVideo && !OpenAIModelCatalog.SupportsLiveVideoInput(Model)) {
            throw new ArgumentException($"{Model} does not accept video input.", nameof(SendsVideo));
        }
        if (Delegation is { Type: OpenAILiveDelegationType.Responses } &&
            string.IsNullOrWhiteSpace(Delegation.ResponsesModel)) {
            throw new ArgumentException("Responses delegation needs a Responses model.", nameof(Delegation));
        }
    }
}
