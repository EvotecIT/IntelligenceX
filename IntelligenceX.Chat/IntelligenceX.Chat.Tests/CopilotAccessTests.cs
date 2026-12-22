using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Authentication.GitHub;
using IntelligenceX.Chat.Service;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.Auth;
using Xunit;

namespace IntelligenceX.Chat.Tests;

public sealed class CopilotAccessTests {
    private readonly Dictionary<string, string?> _environment = [];
    private readonly Store _store = new();
    private readonly GitHub _gitHub = new();

    private CopilotAccess Access() => new(_store, _gitHub, _environment.GetValueOrDefault);

    [Fact]
    public async Task The_configured_token_comes_first_then_the_sign_in_then_a_general_token() {
        using var access = Access();
        await Assert.ThrowsAsync<OpenAIAuthenticationRequiredException>(() => access.GetTokenAsync(default));
        _environment["GH_TOKEN"] = "general";
        Assert.Equal("general", await access.GetTokenAsync(default));
        _store.Bundle = new("copilot", "saved", "", null) { AccountId = "42" };
        Assert.Equal("saved", await access.GetTokenAsync(default));
        _environment[CopilotAccess.ConfiguredVariable] = "configured";
        Assert.Equal("configured", await access.GetTokenAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.LoginAsync(_ => { }, default));
    }

    [Fact]
    public async Task Signing_in_shows_the_code_and_is_used_by_the_next_request() {
        using var access = Access();
        GitHubDeviceAuthorization? shown = null;
        await access.LoginAsync(code => shown = code, default);
        Assert.Equal("ABCD-1234", shown!.UserCode);
        Assert.Equal("https://github.com/login/device", shown.VerificationUri.AbsoluteUri);
        Assert.Contains(IntelligenceXGitHubApp.GetClientId(), _gitHub.Form);
        Assert.Equal("approved", await access.GetTokenAsync(default));
        using var restarted = Access();
        Assert.Equal("approved", await restarted.GetTokenAsync(default));
    }

    [Fact]
    public async Task A_sign_in_that_can_not_be_renewed_asks_for_a_new_one() {
        _store.Bundle = new("copilot", "old", "refresh", DateTimeOffset.UtcNow.AddDays(-1)) { AccountId = "42" };
        _gitHub.Token = "{\"error\":\"bad_refresh_token\"}";
        using var access = Access();
        await Assert.ThrowsAsync<OpenAIAuthenticationRequiredException>(() => access.GetTokenAsync(default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sign_in_that_stops_working_never_turns_into_another_account(bool removed) {
        _environment["GH_TOKEN"] = "another account";
        using var access = Access();
        _store.Bundle = new("copilot", "saved", "refresh", null) { AccountId = "42" };
        if (removed) Assert.Equal("saved", await access.GetTokenAsync(default));
        _store.Bundle = removed ? null : new("copilot", "old", "refresh", DateTimeOffset.UtcNow.AddDays(-1)) { AccountId = "42" };
        _gitHub.Token = "{\"error\":\"bad_refresh_token\"}";
        await Assert.ThrowsAsync<OpenAIAuthenticationRequiredException>(() => access.GetTokenAsync(default));
    }

    [Theory]
    [InlineData("https://copilot.example.com/", false)]
    [InlineData("https://githubcopilot.com.example.com/", false)]
    [InlineData("https://api.business.githubcopilot.com/", true)]
    public async Task The_saved_sign_in_only_goes_to_GitHub(string address, bool goes) {
        _environment[CopilotAccess.AddressVariable] = address;
        _store.Bundle = new("copilot", "saved", "", null) { AccountId = "42" };
        using var access = Access();
        if (goes) {
            Assert.Equal("saved", await access.GetTokenAsync(default));
            return;
        }

        Assert.Contains(CopilotAccess.ConfiguredVariable, (await Assert.ThrowsAsync<InvalidOperationException>(() => access.GetTokenAsync(default))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.LoginAsync(_ => { }, default));
        _environment["GH_TOKEN"] = "general";
        Assert.Equal("general", await access.GetTokenAsync(default));
    }

    private sealed class GitHub : HttpMessageHandler {
        public string Token = "{\"access_token\":\"approved\"}";
        public string Form = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            if (request.RequestUri!.AbsolutePath == "/login/device/code") {
                Form = await request.Content!.ReadAsStringAsync(cancellationToken);
            }

            return new(HttpStatusCode.OK) {
                Content = new StringContent(request.RequestUri.AbsolutePath switch {
                    "/login/device/code" => "{\"device_code\":\"private\",\"user_code\":\"ABCD-1234\",\"verification_uri\":\"https://github.com/login/device\",\"expires_in\":60,\"interval\":1}",
                    "/login/oauth/access_token" => Token,
                    _ => "{\"id\":42,\"login\":\"octocat\"}"
                })
            };
        }
    }

    private sealed class Store : IAuthBundleStore {
        public AuthBundle? Bundle;
        public Task<AuthBundle?> GetAsync(string provider, string? accountId = null, CancellationToken cancellationToken = default) => Task.FromResult(Bundle);
        public Task<IReadOnlyList<AuthBundle>> ListAsync(string provider, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AuthBundle>>(Bundle is null ? [] : [Bundle]);
        public Task SaveAsync(AuthBundle bundle, CancellationToken cancellationToken = default) { Bundle = bundle; return Task.CompletedTask; }
    }
}
