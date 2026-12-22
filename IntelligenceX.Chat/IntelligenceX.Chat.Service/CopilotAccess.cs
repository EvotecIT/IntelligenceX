using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Authentication.GitHub;
using IntelligenceX.Copilot.Native;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.AppServer.Models;
using IntelligenceX.OpenAI.Auth;

namespace IntelligenceX.Chat.Service;

/// <summary>
/// Picks the GitHub credential for Copilot, freshly for every request: the one configured for this service, then the saved
/// sign-in, then a general GitHub token from the environment.
/// </summary>
internal sealed class CopilotAccess : IDisposable {
    internal const string ConfiguredVariable = "COPILOT_GITHUB_TOKEN";
    private static readonly string[] GeneralVariables = ["GH_TOKEN", "GITHUB_TOKEN"];

    private readonly Func<string, string?> _environment;
    private readonly Lazy<CopilotNativeAuthentication> _signIn;

    public CopilotAccess(IAuthBundleStore? store = null, HttpMessageHandler? handler = null, Func<string, string?>? environment = null) {
        _environment = environment ?? Environment.GetEnvironmentVariable;
        // The store is opened only when Copilot is used.
        _signIn = new(() => new CopilotNativeAuthentication(new() {
            AuthStore = store ?? new FileAuthBundleStore(),
            GitHubClientId = IntelligenceXGitHubApp.GetClientId(),
            HttpMessageHandler = handler
        }));
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken) {
        if (Read(ConfiguredVariable) is { } configured) {
            return configured;
        }

        try {
            return await _signIn.Value.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        } catch (OpenAIAuthenticationRequiredException) when (GeneralToken() is not null) {
            return GeneralToken()!;
        }
    }

    /// <summary>Signs in with a code the person types on GitHub's page, and saves the result for the next start.</summary>
    public Task<AccountInfo> LoginAsync(Action<GitHubDeviceAuthorization> onCode, CancellationToken cancellationToken) =>
        Read(ConfiguredVariable) is null
            ? _signIn.Value.LoginAsync(onCode, cancellationToken)
            : throw new InvalidOperationException(ConfiguredVariable + " is set on this PC and is used instead of signing in. Correct or remove it, then try again.");

    private string? GeneralToken() {
        foreach (var variable in GeneralVariables) {
            if (Read(variable) is { } token) {
                return token;
            }
        }

        return null;
    }

    private string? Read(string variable) => _environment(variable) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    public void Dispose() {
        if (_signIn.IsValueCreated) {
            _signIn.Value.Dispose();
        }
    }
}
