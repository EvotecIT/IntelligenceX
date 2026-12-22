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
/// sign-in, then a general GitHub token from the environment. The saved sign-in only goes to GitHub, never to another address.
/// </summary>
internal sealed class CopilotAccess : IDisposable {
    internal const string ConfiguredVariable = "COPILOT_GITHUB_TOKEN";
    internal const string AddressVariable = "COPILOT_BASE_URL";
    private static readonly string[] GeneralVariables = ["GH_TOKEN", "GITHUB_TOKEN"];

    private readonly Func<string, string?> _environment;
    private readonly Lazy<IAuthBundleStore> _store;
    private readonly Lazy<CopilotNativeAuthentication> _signIn;
    private bool _usedSignIn;

    public CopilotAccess(IAuthBundleStore? store = null, HttpMessageHandler? handler = null, Func<string, string?>? environment = null) {
        _environment = environment ?? Environment.GetEnvironmentVariable;
        // The store is opened only when Copilot is used.
        _store = new(() => store ?? new FileAuthBundleStore());
        _signIn = new(() => new CopilotNativeAuthentication(new() {
            AuthStore = _store.Value,
            GitHubClientId = IntelligenceXGitHubApp.GetClientId(),
            HttpMessageHandler = handler
        }));
    }

    /// <summary>The address set for Copilot on this PC, or null for the usual one.</summary>
    public string? CustomAddress => Read(AddressVariable);

    private bool GoesToGitHub => CustomAddress is not { } address || Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.IdnHost.Equals("githubcopilot.com", StringComparison.OrdinalIgnoreCase) || uri.IdnHost.EndsWith(".githubcopilot.com", StringComparison.OrdinalIgnoreCase));

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken) {
        if (Read(ConfiguredVariable) is { } configured) {
            return configured;
        }

        if (!GoesToGitHub) {
            return GeneralToken() ?? throw new InvalidOperationException(SetToken);
        }

        try {
            var token = await _signIn.Value.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            _usedSignIn = true;
            return token;
        } catch (OpenAIAuthenticationRequiredException) when (!_usedSignIn && GeneralToken() is not null) {
            // Someone who signed in chose that account. A sign-in that stopped working must not turn into another one.
            if (await _store.Value.GetAsync(CopilotNativeAuthentication.Provider, cancellationToken: cancellationToken).ConfigureAwait(false) is not null) {
                throw;
            }

            return GeneralToken()!;
        }
    }

    /// <summary>Signs in with a code the person types on GitHub's page, and saves the result for the next start.</summary>
    public async Task<AccountInfo> LoginAsync(Action<GitHubDeviceAuthorization> onCode, CancellationToken cancellationToken) {
        if (Read(ConfiguredVariable) is not null) {
            throw new InvalidOperationException(ConfiguredVariable + " is set on this PC and is used instead of signing in. Correct or remove it, then try again.");
        }

        if (!GoesToGitHub) {
            throw new InvalidOperationException(SetToken);
        }

        var account = await _signIn.Value.LoginAsync(onCode, cancellationToken).ConfigureAwait(false);
        _usedSignIn = true;
        return account;
    }

    private static string SetToken => AddressVariable + " points to another server, which doesn't get your GitHub sign-in. Set " + ConfiguredVariable + " for it, or remove the address.";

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
