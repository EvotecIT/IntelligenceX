#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace IntelligenceX.Telemetry.Agents;

/// <summary>Back off optional background reads of an unresponsive Mac volume. Never authorize a write or infer absence.</summary>
internal static class MacVolumeScan {
    private static readonly ConcurrentDictionary<string, VolumeScanGate> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (long At, string? Target)> Links = new(StringComparer.Ordinal);
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal static bool NotResponding => !Gates.IsEmpty && Gates.Values.Any(gate => gate.NotResponding);

    internal static bool Allowed(string path) => Gate(path)?.Available() ?? true;

    // Stat failures are not equivalent to a missing checkout. Directory.Exists hides ETIMEDOUT.
    internal static bool? IsDirectory(string path) {
        var gate = Gate(path);
        if (gate == null) return Directory.Exists(path);
        return gate.Read<bool?>(() => {
            try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException error) when (!IsTimeout(error)) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }, null);
    }

    internal static T Read<T>(string path, Func<T> read, T fallback, TimeSpan? timeout = null) =>
        Gate(path) is { } gate ? gate.Read(read, fallback, timeout) : read();

    internal static bool External(string path) => Gate(path) != null;

    internal static void TimedOut(string path) => Gate(path)?.Failed();

    internal static bool IsTimeout(IOException error) =>
        (error.HResult & 0xffff) == 60 || error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 60 };

    private static VolumeScanGate? Gate(string path) {
        if (!OperatingSystem.IsMacOS() || !Path.IsPathFullyQualified(path)) return null;
        var volume = Volume(Path.GetFullPath(path), Home, ReadLink);
        return volume == null ? null : Gates.GetOrAdd(volume, root => new VolumeScanGate(
            () => Task.Run(() => (File.GetAttributes(root) & FileAttributes.Directory) != 0), TimeProvider.System));
    }

    // A reporter can see thousands of sessions under the same local link. Cache only the advisory routing
    // decision, never file identity, ownership, or a path used for deletion.
    private static string? ReadLink(string part) {
        var now = Environment.TickCount64;
        if (Links.TryGetValue(part, out var cached) && now - cached.At < 30_000) return cached.Target;
        var target = new DirectoryInfo(part).LinkTarget;
        if (Links.Count >= 4096) Links.Clear();
        Links[part] = (now, target);
        return target;
    }

    // Read the local link itself, never resolve the external target to find its mount.
    internal static string? Volume(string path, string home, Func<string, string?> link) {
        const string prefix = "/Volumes/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && home.Length != 0 &&
            path.StartsWith(home + "/", StringComparison.Ordinal)) {
            var part = home;
            foreach (var segment in path[(home.Length + 1)..].Split('/')) {
                var previous = part;
                part = Path.Combine(part, segment);
                try {
                    if (link(part) is not { } target) continue;
                    path = Path.GetFullPath(target, previous);
                    break;
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { break; }
            }
        }
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length <= prefix.Length) return null;
        var end = path.IndexOf('/', prefix.Length);
        return end < 0 ? path : path[..end];
    }
}

/// <summary>One in-flight check per mount. An overdue system call keeps its slot until the OS releases it.</summary>
internal sealed class VolumeScanGate(Func<Task<bool>> check, TimeProvider time, TimeSpan? deadline = null) {
    private readonly object _sync = new();
    private Task? _pending;
    private int _failures;
    private bool _available;
    private DateTimeOffset _next, _resetAfter;
    private long _warningUntil;
    private static readonly int[] DelaySeconds = [5, 15, 60, 120, 240, 480, 900];

    // Heartbeats never wait on _sync or filesystem calls. Age out warnings from abandoned paths.
    internal bool NotResponding {
        get {
            var until = Volatile.Read(ref _warningUntil);
            return until != 0 && (until > time.GetUtcNow().Ticks || Volatile.Read(ref _pending) is { IsCompleted: false });
        }
    }

    internal void Failed(bool timeout = true) {
        lock (_sync) {
            _available = false;
            _failures = Math.Min(_failures + 1, DelaySeconds.Length);
            _next = time.GetUtcNow().AddSeconds(DelaySeconds[_failures - 1]);
            _resetAfter = _next.AddMinutes(5);
            Volatile.Write(ref _warningUntil, timeout ? time.GetUtcNow().AddMinutes(16).Ticks : 0);
        }
    }

    internal bool Available() {
        lock (_sync) {
            if (time.GetUtcNow() < _next) return _available;
            if (_pending is { IsCompleted: false }) return false;
            if (_pending != null) _ = _pending.Exception;
            try {
                var probe = check();
                _pending = probe;
                if (probe.WaitAsync(deadline ?? TimeSpan.FromSeconds(2)).GetAwaiter().GetResult()) {
                    // A responsive mount point does not prove that a child path or a Git read recovered.
                    if (time.GetUtcNow() >= _resetAfter) _failures = 0;
                    Volatile.Write(ref _warningUntil, 0);
                    _next = time.GetUtcNow().AddSeconds(30);
                    return _available = true;
                }
                Failed(false);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) {
                Failed(e is TimeoutException || e is IOException io && MacVolumeScan.IsTimeout(io));
            }
            return false;
        }
    }

    internal T Read<T>(Func<T> read, T fallback, TimeSpan? timeout = null) {
        lock (_sync) {
            if (!Available()) return fallback;
            var operation = Task.Run(read);
            _pending = operation;
            try {
                return operation.WaitAsync(timeout ?? deadline ?? TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            } catch (Exception e) when (e is TimeoutException || e is IOException io && MacVolumeScan.IsTimeout(io)) {
                Failed();
                return fallback;
            }
        }
    }
}
#endif
