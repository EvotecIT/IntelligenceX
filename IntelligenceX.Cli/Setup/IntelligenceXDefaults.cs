using IntelligenceX.Authentication.GitHub;

namespace IntelligenceX.Cli.Setup;

/// <summary>
/// Default values for IntelligenceX setup.
/// </summary>
public static class IntelligenceXDefaults {
    /// <summary>
    /// Default GitHub OAuth App Client ID for device flow authentication.
    /// This is the official IntelligenceX Review app.
    /// The Client ID is public (not a secret) and is safe to embed in source.
    /// </summary>
    public const string GitHubClientId = IntelligenceXGitHubApp.ClientId;

    /// <summary>
    /// Default GitHub App name shown during setup.
    /// </summary>
    public const string GitHubAppName = "IntelligenceX Review";

    /// <summary>
    /// URL to the IntelligenceX Review GitHub App.
    /// </summary>
    public const string GitHubAppUrl = "https://github.com/apps/intelligencex-review";

    /// <summary>
    /// Environment variable to override the default GitHub Client ID.
    /// </summary>
    public const string GitHubClientIdEnvVar = IntelligenceXGitHubApp.ClientIdVariable;

    /// <summary>
    /// Default OAuth scopes for GitHub authentication.
    /// </summary>
    public const string GitHubScopes = "repo workflow read:org";

    /// <summary>
    /// Default review provider.
    /// </summary>
    public const string DefaultProvider = SetupProviderCatalog.OpenAiProvider;

    /// <summary>
    /// Gets the effective GitHub Client ID, checking environment variable first.
    /// </summary>
    public static string GetEffectiveGitHubClientId() => IntelligenceXGitHubApp.GetClientId();

    /// <summary>
    /// Returns true if the default Client ID is being used (not overridden).
    /// </summary>
    public static bool IsUsingDefaultClientId() {
        var envValue = System.Environment.GetEnvironmentVariable(GitHubClientIdEnvVar);
        return string.IsNullOrWhiteSpace(envValue);
    }
}
