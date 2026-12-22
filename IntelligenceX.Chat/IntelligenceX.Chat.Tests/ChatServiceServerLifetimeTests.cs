using System.Diagnostics;
using IntelligenceX.Chat.Service;
using Xunit;

namespace IntelligenceX.Chat.Tests;

/// <summary>
/// Covers how long a service that belongs to an app keeps running.
/// </summary>
public sealed class ChatServiceServerLifetimeTests {
    /// <summary>
    /// Ensures the service stops by itself once the app that started it has ended.
    /// </summary>
    [Fact]
    public async Task RunAsync_StopsWhenTheParentProcessEnds() {
        using var parent = Process.Start(new ProcessStartInfo("dotnet", "--version") { RedirectStandardOutput = true, UseShellExecute = false })!;
        var options = ServiceOptions.Parse(new[] {
            "--pipe", "ix-lifetime-" + Guid.NewGuid().ToString("N"), "--no-state-db", "--exit-on-disconnect", "--parent-pid", parent.Id.ToString()
        }, out var error);
        Assert.True(string.IsNullOrWhiteSpace(error), error);

        await new ChatServiceServer(options).RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(parent.HasExited);
    }
}
