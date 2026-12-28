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
        if (!gate.Available()) return null;
        try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException error) { if (IsTimeout(error)) gate.Failed(); return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static void Record(string path, IOException error) {
        if (IsTimeout(error)) Gate(path)?.Failed();
    }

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
    private Task<bool>? _pending;
    private int _failures;
    private DateTimeOffset _next;
    private static readonly int[] DelaySeconds = [5, 15, 60, 120, 240, 480, 900];

    // Heartbeats must not wait on a filesystem probe.
    internal bool NotResponding => Volatile.Read(ref _failures) != 0;

    internal void Failed() {
        lock (_sync) {
            Volatile.Write(ref _failures, Math.Min(_failures + 1, DelaySeconds.Length));
            _next = time.GetUtcNow().AddSeconds(DelaySeconds[_failures - 1]);
        }
    }

    internal bool Available() {
        lock (_sync) {
            if (time.GetUtcNow() < _next) return _failures == 0;
            if (_pending is { IsCompleted: false }) return false;
            if (_pending != null) _ = _pending.Exception;
            _pending = check();
            try {
                if (_pending.WaitAsync(deadline ?? TimeSpan.FromSeconds(2)).GetAwaiter().GetResult()) {
                    Volatile.Write(ref _failures, 0);
                    _next = time.GetUtcNow().AddSeconds(30);
                    return true;
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) { }
            Failed();
            return false;
        }
    }
}
#endif
