using System;

namespace IntelligenceX.Authentication.GitHub;

/// <summary>The registered GitHub app IntelligenceX products sign in with. The client ID is public.</summary>
public static class IntelligenceXGitHubApp {
    /// <summary>Client ID of the IntelligenceX app.</summary>
    public const string ClientId = "Iv23li0wcHDzWa25HKz3";

    /// <summary>Environment variable that selects another registered app.</summary>
    public const string ClientIdVariable = "INTELLIGENCEX_GITHUB_CLIENT_ID";

    /// <summary>Returns the client ID to use, with the environment variable first.</summary>
    public static string GetClientId() =>
        Environment.GetEnvironmentVariable(ClientIdVariable) is { } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : ClientId;
}
