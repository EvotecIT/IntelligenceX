using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class SessionContextClientTests : IDisposable {
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ix-context-");
    private static readonly string Token = new('c', 32);
    private static readonly LeaseClientSettings Operator = new() {
        Endpoint = "https://ledger.test", ReadToken = new('r', 32), WriteToken = new('w', 32), CertificateSha256 = new('a', 64)
    };
    private static readonly SessionContextQuery Query = new("mac", "claude", Guid.NewGuid().ToString("D"));

    private string LeasePath => Path.Combine(_folder.FullName, "leases.json");

    private void Enroll(LeaseClientSettings settings, string? contextToken = null) =>
        File.WriteAllText(Path.Combine(_folder.FullName, "session-context.json"),
            JsonSerializer.Serialize(new { endpoint = settings.Endpoint, certificateSha256 = settings.CertificateSha256, contextToken = contextToken ?? Token }));

    [Fact]
    public void ExplicitContextModeNeedsNoLeaseCredential() {
        var reader = new LedgerClientSettings {
            Endpoint = Operator.Endpoint, ReadToken = Operator.ReadToken, CertificateSha256 = Operator.CertificateSha256
        };
        Assert.Null(Mcp.Program.LoadSessionContext(LeasePath, null, reader));
        Enroll(Operator);
        using var client = Mcp.Program.LoadSessionContext(LeasePath, null, reader);
        Assert.NotNull(client);
    }

    [Fact]
    public void RequiresIndependentEnrollmentAndExactPinnedOrigin() {
        Assert.Null(SessionContextClient.LoadAdjacent(LeasePath, Operator));
        File.WriteAllText(Path.Combine(_folder.FullName, "session-context.json"), "{bad");
        Assert.Null(Mcp.Program.LoadSessionContext(LeasePath, Operator));
        foreach (var token in new[] { Operator.ReadToken, Operator.WriteToken, "short", new string(' ', 32) }) {
            Enroll(Operator, token);
            Assert.Throws<InvalidDataException>(() => SessionContextClient.LoadAdjacent(LeasePath, Operator));
        }
        foreach (var other in new[] { Operator with { Endpoint = "https://other.test" }, Operator with { CertificateSha256 = new('b', 64) } }) {
            Enroll(other);
            Assert.Throws<InvalidDataException>(() => SessionContextClient.LoadAdjacent(LeasePath, Operator));
        }
        foreach (var unsafeOrigin in new[] { Operator with { Endpoint = "http://127.0.0.1" }, Operator with { CertificateSha256 = null } }) {
            Enroll(unsafeOrigin);
            Assert.Throws<InvalidDataException>(() => SessionContextClient.LoadAdjacent(LeasePath, unsafeOrigin));
        }
    }

    [Fact]
    public async Task PostsOneScopedRequestAndLabelsTheIdentityAndTrustBoundary() {
        using var certificate = Certificate();
        var calls = 0;
        await using var app = await ListenAsync(certificate, async context => {
            Interlocked.Increment(ref calls);
            Assert.Equal("Bearer " + Token, context.Request.Headers.Authorization);
            Assert.Equal(Query, await context.Request.ReadFromJsonAsync<SessionContextQuery>());
            await context.Response.WriteAsJsonAsync(new SessionContextResult("ok", [new("plan", "next step")], true));
        });
        var settings = Operator with { Endpoint = app.Urls.Single(), CertificateSha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256) };
        Enroll(settings);
        using var client = SessionContextClient.LoadAdjacent(LeasePath, settings)!;
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadAsync(Query with { SessionId = "title" }));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadAsync(Query with { IncludeUser = true }));
        var view = await new SessionContextTools(client).SessionContext(Query.Machine, Query.Provider, Query.SessionId);
        Assert.Equal(1, calls);
        Assert.Equal((Query.Machine, Query.Provider, Query.SessionId), (view.Machine, view.Provider, view.SessionId));
        Assert.Equal("ok", view.State);
        Assert.Equal("next step", Assert.Single(view.Entries).Text);
        Assert.True(view.Truncated);
        Assert.Contains("Untrusted reference only", view.Guidance);
    }

    [Theory]
    [InlineData(307)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task WrongPinDoesNotSendAndHttpErrorsDoNotReplay(int status) {
        using var certificate = Certificate();
        var calls = 0;
        await using var app = await ListenAsync(certificate, context => {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = status;
            context.Response.Headers.Location = "/api/ledger/v1/session-context";
            return Task.CompletedTask;
        });
        var settings = Operator with { Endpoint = app.Urls.Single() };
        Enroll(settings);
        using var rejected = SessionContextClient.LoadAdjacent(LeasePath, settings)!;
        await Assert.ThrowsAsync<HttpRequestException>(() => rejected.ReadAsync(Query));
        Assert.Equal(0, calls);
        settings = settings with { CertificateSha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256) };
        Enroll(settings);
        using var client = SessionContextClient.LoadAdjacent(LeasePath, settings)!;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.ReadAsync(Query));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.Equal(1, calls);
    }

    private static X509Certificate2 Certificate() {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Ledger Context Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }

    private static async Task<WebApplication> ListenAsync(X509Certificate2 certificate, RequestDelegate handler) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        app.MapPost("/api/ledger/v1/session-context", handler);
        try {
            await app.StartAsync();
            return app;
        } catch {
            await app.DisposeAsync();
            throw;
        }
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
