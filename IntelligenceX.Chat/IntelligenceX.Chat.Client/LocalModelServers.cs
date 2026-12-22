using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Chat.Client;

internal enum ModelServerState {
    Unavailable = 0,
    Available = 1,
    NeedsKey = 2
}

/// <summary>A model server people run on their own PC, and where it listens unless they changed that.</summary>
internal sealed record LocalModelServer(string Name, string BaseUrl, string Site);

/// <summary>
/// Knows the local model servers and finds out whether one answers. Every desktop shell uses this one.
/// </summary>
internal static class LocalModelServers {
    public const string LmStudioBaseUrl = "http://127.0.0.1:1234/v1";
    public const string OllamaBaseUrl = "http://127.0.0.1:11434";

    public static readonly IReadOnlyList<LocalModelServer> All = [
        new("LM Studio", LmStudioBaseUrl, "https://lmstudio.ai"),
        new("Ollama", OllamaBaseUrl, "https://ollama.com")
    ];

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Asks a server for its models. It never throws: a server that doesn't answer is unavailable.</summary>
    public static async Task<ModelServerState> ProbeAsync(string? baseUrl, CancellationToken cancellationToken = default) {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = ProbeTimeout };
        try {
            using var response = await client.GetAsync(ModelsUrl(baseUrl), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return Classify(response.StatusCode);
        } catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException or NotSupportedException) {
            return ModelServerState.Unavailable;
        }
    }

    internal static ModelServerState Classify(HttpStatusCode status) => status switch {
        >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => ModelServerState.Available,
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ModelServerState.NeedsKey,
        _ => ModelServerState.Unavailable
    };

    /// <summary>Whether something is there, even when it wants a key first.</summary>
    internal static bool Answers(ModelServerState state) => state is ModelServerState.Available or ModelServerState.NeedsKey;

    internal static string ModelsUrl(string? baseUrl) {
        var normalized = (baseUrl ?? string.Empty).Trim();
        if (normalized.Length == 0) {
            normalized = OllamaBaseUrl;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) {
            return normalized;
        }

        var path = uri.AbsolutePath.TrimEnd('/') + "/";
        if (!path.Contains("/v1/", StringComparison.OrdinalIgnoreCase)) {
            path += "v1/";
        }

        return new UriBuilder(uri) { Path = path + "models", Query = string.Empty }.Uri.ToString();
    }
}
