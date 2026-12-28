using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class LedgerRouteTests {
    private static readonly string Token = new('t', 32);
    private static CoordinationHost Observation() => new("worker", "boot", DateTimeOffset.UtcNow, ["build"]);

    [Fact]
    public async Task ATlsFailureTriesTheSamePinnedWriterWithoutSendingTheCommandToTheWrongCertificate() {
        using var rejectedCertificate = Certificate();
        using var writerCertificate = Certificate();
        var wrongWriterRequests = 0;
        var writerRequests = 0;
        await using var rejected = await RunAsync(rejectedCertificate, _ => {
            Interlocked.Increment(ref wrongWriterRequests);
            return Task.CompletedTask;
        });
        await using var writer = await RunAsync(writerCertificate, async context => {
            Assert.Equal("Bearer " + Token, context.Request.Headers.Authorization);
            var observation = await context.Request.ReadFromJsonAsync<CoordinationHost>();
            Assert.Equal("worker", observation!.MachineId);
            Assert.False(observation.DriveNotResponding);
            Assert.Equal("1", context.Request.Headers[CoordinationHost.DriveWarningHeader].ToString());
            Interlocked.Increment(ref writerRequests);
            await context.Response.WriteAsJsonAsync(new CoordinationAcknowledgement(true));
        });

        using var ledger = LedgerReadClient.ForCoordination(Settings(rejected, writer, writerCertificate), LedgerTestLimits.Unhurried);
        Assert.True((await ledger.HostAsync(Observation() with { DriveNotResponding = true })).Acknowledged);
        Assert.Equal(0, wrongWriterRequests);
        Assert.Equal(1, writerRequests);
    }

    [Fact]
    public async Task AnOpenedConnectionThatLosesTheResponseDoesNotSendTheCommandToAnotherAddress() {
        using var certificate = Certificate();
        var firstRequests = 0;
        var secondRequests = 0;
        await using var first = await RunAsync(certificate, async context => {
            var observation = await context.Request.ReadFromJsonAsync<CoordinationHost>();
            Assert.Equal("worker", observation!.MachineId);
            Interlocked.Increment(ref firstRequests);
            context.Abort();
        });
        await using var second = await RunAsync(certificate, async context => {
            Interlocked.Increment(ref secondRequests);
            await context.Response.WriteAsJsonAsync(new CoordinationAcknowledgement(true));
        });

        using var ledger = LedgerReadClient.ForCoordination(Settings(first, second, certificate), LedgerTestLimits.Unhurried);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => ledger.HostAsync(Observation()));
        Assert.Equal(1, firstRequests);
        Assert.Equal(0, secondRequests);
    }

    [Fact]
    public async Task ARefusedTcpConnectionCanUseAnAlternateAddress() {
        using var certificate = Certificate();
        await using var writer = await RunAsync(certificate,
            context => context.Response.WriteAsJsonAsync(new CoordinationAcknowledgement(true)));
        using var closed = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        using var ledger = LedgerReadClient.ForCoordination(new($"https://127.0.0.1:{port}/", Token, Pin(certificate)) {
            AlternateEndpoints = [writer.Urls.Single()]
        }, LedgerTestLimits.Unhurried);

        Assert.True((await ledger.HostAsync(Observation())).Acknowledged);
    }

    [Fact]
    public async Task ReporterJsonCanReachTheSameWriterViaTheAlternate() {
        using var rejectedCertificate = Certificate();
        using var writerCertificate = Certificate();
        var writerRequests = 0;
        await using var rejected = await RunAsync(rejectedCertificate, _ => throw new InvalidOperationException("Wrong pin"));
        await using var writer = await RunAsync(writerCertificate, async context => {
            var observation = await context.Request.ReadFromJsonAsync<CoordinationHost>();
            Assert.Equal("worker", observation!.MachineId);
            Assert.Equal("Bearer " + Token, context.Request.Headers.Authorization);
            Interlocked.Increment(ref writerRequests);
            await context.Response.WriteAsJsonAsync(new CoordinationAcknowledgement(true));
        });
        using var reporter = LocalReporter.CreateClient(new() {
            Endpoint = rejected.Urls.Single(), Token = Token, CertificateSha256 = Pin(writerCertificate),
            AlternateEndpoints = [writer.Urls.Single()], MachineId = "worker", ReporterId = "test", SpoolDirectory = "."
        }, LedgerTestLimits.Unhurried);
        using var response = await reporter.PostAsJsonAsync("api/coordination/v1/hosts", Observation());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, writerRequests);
    }

    [Fact]
    public async Task ThreeStalledHandshakesStayUnreachableAndCallerCancellationStaysCancellation() {
        using var first = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        using var third = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        foreach (var endpoint in new[] { first, second, third }) endpoint.Start();
        static string Address(System.Net.Sockets.TcpListener listener) => $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        var settings = new CoordinationClientSettings(Address(first), Token, new string('a', 64)) {
            AlternateEndpoints = [Address(second), Address(third)]
        };
        // The real limits leave time for a third address. This client keeps their order but much more room between them,
        // so a slow computer cannot run into the request limit first.
        var limits = LedgerTransportLimits.Default;
        Assert.True(3 * limits.RouteSetup < limits.Request);
        using var ledger = LedgerReadClient.ForCoordination(settings, new() {
            RouteSetup = TimeSpan.FromSeconds(1), Request = LedgerTestLimits.Hang
        });

        var failure = await Assert.ThrowsAsync<LedgerUnreachableException>(() => ledger.HostAsync(Observation()));
        Assert.Equal("connect-timeout", failure.Reason);
        Assert.True(first.Pending());
        Assert.True(second.Pending());
        Assert.True(third.Pending());

        // Without setup limits only the caller can end this attempt.
        using var patient = LedgerReadClient.ForCoordination(settings, LedgerTestLimits.Unhurried);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => patient.HostAsync(Observation(), cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Fact]
    public void AlternateEndpointsNeedTheSameExplicitPinAndUseOnlyHttpsOrigins() {
        var settings = new LedgerClientSettings {
            Endpoint = "https://ledger.example/", ReadToken = Token, AlternateEndpoints = ["https://backup.example/"]
        };
        Assert.Throws<InvalidDataException>(settings.Validate);
        var pinned = settings with { CertificateSha256 = new string('a', 64) };
        pinned.Validate();
        Assert.Throws<InvalidDataException>((pinned with { AlternateEndpoints = ["http://127.0.0.1/"] }).Validate);
        Assert.Throws<InvalidDataException>((pinned with { AlternateEndpoints = ["https://backup.example/other"] }).Validate);
        Assert.Throws<InvalidDataException>((pinned with { AlternateEndpoints = ["https://ledger.example/"] }).Validate);
    }

    private static CoordinationClientSettings Settings(WebApplication first, WebApplication second, X509Certificate2 certificate) =>
        new(first.Urls.Single(), Token, Pin(certificate)) { AlternateEndpoints = [second.Urls.Single()] };

    private static string Pin(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData));

    private static X509Certificate2 Certificate() {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Ledger Route Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }

    private static async Task<WebApplication> RunAsync(X509Certificate2 certificate, RequestDelegate command) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        app.MapPost("/api/coordination/v1/hosts", command);
        try {
            await app.StartAsync();
            return app;
        } catch {
            await app.DisposeAsync();
            throw;
        }
    }
}
