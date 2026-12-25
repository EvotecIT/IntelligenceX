using IntelligenceX.Ledger.Agents;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class AgentPassTests {
    [Fact]
    public async Task ASlowHeartbeatDoesNotOverlapItselfOrStopTheFeeds() {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beats = 0;
        var scansWhileBlocked = 0;

        Task Beat(CancellationToken token) => Interlocked.Increment(ref beats) == 1
            ? Task.CompletedTask : Task.Delay(Timeout.Infinite, token);

        Task Sweep(CancellationToken token) {
            if (Volatile.Read(ref beats) >= 2 && ++scansWhileBlocked == 3) continued.TrySetResult();
            return Task.CompletedTask;
        }

        var running = AgentService.RunPassesAsync(Beat, Sweep, () => { },
            () => TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10), stop.Token);
        try {
            await continued.Task.WaitAsync(stop.Token);
            Assert.Equal(2, Volatile.Read(ref beats));
        } finally {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
    }

    [Fact]
    public async Task ABlockedSweepDoesNotHideTheHostAndShutdownDrainsIt() {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beats = 0;
        var sweeps = 0;
        var checks = 0;
        var firstSweepAfterBeat = false;

        Task Beat(CancellationToken token) {
            var count = Interlocked.Increment(ref beats);
            if (count == 2) throw new IOException("transient heartbeat failure");
            if (count > 2 && Volatile.Read(ref sweeps) > 0) renewed.TrySetResult();
            return Task.CompletedTask;
        }

        async Task Sweep(CancellationToken token) {
            firstSweepAfterBeat = Volatile.Read(ref beats) > 0;
            Interlocked.Increment(ref sweeps);
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { drained.TrySetResult(); }
        }

        var running = AgentService.RunPassesAsync(Beat, Sweep, () => Interlocked.Increment(ref checks),
            () => TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(5), stop.Token);
        try {
            await renewed.Task.WaitAsync(stop.Token);
            Assert.True(firstSweepAfterBeat);
            Assert.Equal(1, Volatile.Read(ref sweeps));
            Assert.True(Volatile.Read(ref checks) >= 3);
            Assert.False(drained.Task.IsCompleted);
        } finally {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        Assert.True(drained.Task.IsCompletedSuccessfully);
    }
}
