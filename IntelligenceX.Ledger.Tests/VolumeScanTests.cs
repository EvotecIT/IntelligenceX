using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Telemetry.Agents;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class VolumeScanTests {
    private sealed class Clock : TimeProvider {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void RepeatedFailuresBackOffPerVolumeAndRecover() {
        var clock = new Clock();
        var attempts = 0;
        var ready = false;
        var gate = new VolumeScanGate(() => {
            attempts++;
            return ready ? Task.FromResult(true) : Task.FromException<bool>(new TimeoutException());
        }, clock);
        var healthy = new VolumeScanGate(() => Task.FromResult(true), clock, Timeout.InfiniteTimeSpan);
        for (var second = 0; second < 720; second++) {
            for (var i = 0; i < 8; i++) Assert.False(gate.Available());
            Assert.True(healthy.Available());
            clock.Now = clock.Now.AddSeconds(1);
        }
        Assert.True(gate.NotResponding);
        Assert.Equal(6, attempts);
        ready = true;
        clock.Now = clock.Now.AddMinutes(15);
        Assert.True(gate.Available());
        Assert.False(gate.NotResponding);
        Assert.True(gate.Available());
        Assert.Equal(7, attempts);
    }

    [Fact]
    public void HungProbeNeverAccumulatesWorkersAndLateSuccessRequiresFreshEvidence() {
        var clock = new Clock();
        var stuck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var gate = new VolumeScanGate(() => ++attempts == 1 ? stuck.Task : Task.FromResult(true), clock, TimeSpan.Zero);
        Assert.False(gate.Available());
        clock.Now = clock.Now.AddHours(1);
        Parallel.For(0, 100, _ => Assert.False(gate.Available()));
        Assert.Equal(1, attempts);
        Assert.True(gate.NotResponding);
        stuck.SetResult(true);
        Assert.True(gate.Available());
        Assert.Equal(2, attempts);
        Assert.False(gate.NotResponding);
    }

    [Fact]
    public void HealthyMountCannotResetBackoffForChildTimeouts() {
        var clock = new Clock();
        var gate = new VolumeScanGate(() => Task.FromResult(true), clock, Timeout.InfiniteTimeSpan);
        var calls = 0;
        bool Read() => gate.Read<bool>(() => { calls++; throw new TimeoutException(); }, false);
        Assert.False(Read());
        clock.Now = clock.Now.AddSeconds(5);
        Assert.False(Read());
        clock.Now = clock.Now.AddSeconds(14);
        Assert.False(Read());
        Assert.True(gate.NotResponding);
        Assert.Equal(2, calls);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.True(gate.Read(() => true, false));
        Assert.False(gate.NotResponding);
    }

    [Fact]
    public void AbsentVolumeSkipsWorkWithoutIndefiniteDriveAlert() {
        var clock = new Clock();
        var gate = new VolumeScanGate(() => Task.FromException<bool>(new DirectoryNotFoundException()), clock);
        Assert.False(gate.Available());
        Assert.False(gate.NotResponding);
        gate.Failed();
        Assert.True(gate.NotResponding);
        clock.Now = clock.Now.AddHours(1);
        Assert.False(gate.NotResponding);
    }

    [Fact]
    public async Task ScanDeadlinesAreDistinctFromGitFailuresAndCallerCancellation() {
        var directory = Path.GetTempPath();
        Assert.Null(await Reporting.ReporterWorkspaceCache.ScanGitAsync(directory, ["rev-parse", "--verify", "invalid revision"], default, Timeout.InfiniteTimeSpan));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Reporting.ReporterWorkspaceCache.RunBoundedAsync("git", directory, ["--version"], default,
                TimeSpan.FromMilliseconds(20), false, (_, ct) => Task.Delay(Timeout.Infinite, ct), backgroundScan: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Reporting.ReporterWorkspaceCache.ScanGitAsync(directory, ["--version"], new CancellationToken(true)));
    }

    [Fact]
    public async Task ConcurrentReadSkipsBusyMountInsteadOfWaitingBehindInventory() {
        var gate = new VolumeScanGate(() => Task.FromResult(true), new Clock(), Timeout.InfiniteTimeSpan);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inventory = Task.Run(() => gate.Read(() => {
            started.SetResult();
            return release.Wait(LedgerTestLimits.Hang);
        }, false));
        try {
            await started.Task.WaitAsync(LedgerTestLimits.Hang);
            Assert.False(gate.Read(() => true, false));
            Assert.False(gate.NotResponding);
        } finally { release.Set(); }
        Assert.True(await inventory);
    }

    [Fact]
    public async Task BusyScanSkipsMeasurementsWithoutReportingDriveFailure() {
        var gate = new VolumeScanGate(() => Task.FromResult(true), new Clock(), Timeout.InfiniteTimeSpan);
        var exit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = gate.ScanAsync(() => exit.Task, Timeout.InfiniteTimeSpan, default);
        Assert.False(gate.Read(() => true, false));
        Assert.False(gate.NotResponding);
        exit.SetResult(true);
        Assert.True(await operation);
        Assert.True(gate.Read(() => true, false));
    }

    [Fact]
    public async Task TimedOutGitProcessHoldsItsSlotUntilExit() {
        var clock = new Clock();
        var gate = new VolumeScanGate(() => Task.FromResult(true), clock);
        var exit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<bool> Launch() { Interlocked.Increment(ref calls); return exit.Task; }
        await Assert.ThrowsAsync<TimeoutException>(() => gate.ScanAsync(Launch, TimeSpan.Zero, default));
        clock.Now = clock.Now.AddHours(1);
        Assert.True(gate.NotResponding);
        await Assert.ThrowsAsync<TimeoutException>(() => gate.ScanAsync(Launch, TimeSpan.FromSeconds(1), default));
        Assert.False(gate.Read(() => true, false));
        exit.SetResult(true);
        Assert.True(SpinWait.SpinUntil(gate.Available, LedgerTestLimits.Hang));
        Assert.Equal(1, calls);
        Assert.False(gate.NotResponding);
    }

    [Fact]
    public async Task IncompleteDiscoveryWithNoReadableRootStillProducesTruncatedCoverage() {
        var census = await Reporting.CheckoutScanner.ScanAsync([], DateTimeOffset.UtcNow, default, incomplete: true);
        Assert.True(census.Truncated);
        Assert.Empty(census.Checkouts);
    }

    [Fact]
    public void UnreadableChildPreservesReadableSiblingsAndInvalidatesCoverage() {
        var (children, complete) = Reporting.CheckoutScanner.Repositories(["first", "denied", "last"],
            path => path == Path.Combine("denied", ".git") ? null : true, default);
        Assert.False(complete);
        Assert.Equal(["first", "last"], children);
    }

    [Fact]
    public void AgentDriveWarningExpiresWithHeartbeat() {
        var now = DateTimeOffset.UtcNow;
        var host = new CoordinationHost("sample", "boot", now, []) { DriveNotResponding = true };
        Assert.True(CoordinationEngine.AgentStatus(host, 30, now).DriveNotResponding);
        Assert.False(CoordinationEngine.AgentStatus(host, 30, now.AddMinutes(1)).DriveNotResponding);
    }

    [Fact]
    public void LocalAliasesAndDirectMountPathsShareOneGateWithoutFollowingTheTarget() {
        if (OperatingSystem.IsWindows()) return;
        var reads = 0;
        string? Read(string path) {
            reads++;
            return path == "/home/sample/repo" ? "/Volumes/Build Drive/project" : null;
        }
        Assert.Equal("/Volumes/Build Drive", MacVolumeScan.Volume("/Volumes/Build Drive/other", "/home/sample", Read));
        Assert.Equal(0, reads);
        Assert.Equal("/Volumes/Build Drive", MacVolumeScan.Volume("/home/sample/repo/folder", "/home/sample", Read));
        Assert.Equal(1, reads);
        string? Aliases(string path) => path switch {
            "/home/sample/link" => "mounts",
            "/home/sample/mounts" => "/Volumes",
            "/home/sample/loop" => "loop",
            _ => throw new InvalidOperationException("Unexpected lookup at " + path)
        };
        Assert.Equal("/Volumes/Build Drive", MacVolumeScan.Volume("/home/sample/link/Build Drive/repo", "/home/sample", Aliases));
        Assert.Null(MacVolumeScan.Volume("/home/sample/loop/repo", "/home/sample", Aliases));
        Assert.Null(MacVolumeScan.Volume("/Volumes2/local", "/home/sample", Read));
    }
}
