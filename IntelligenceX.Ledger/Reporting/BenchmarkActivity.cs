using System.Runtime.InteropServices;
using System.Text;

namespace IntelligenceX.Ledger.Reporting;

/// <summary>Observe local processes regardless of the launcher. Never send or log command lines.</summary>
internal static class BenchmarkActivity {
    internal static async Task<bool?> ObserveAsync(CancellationToken token) {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return null;
        var rows = await ReporterWorkspaceCache.RunBoundedAsync("/bin/ps", "", ["-axww", "-o", "pid=,args="],
            token, TimeSpan.FromSeconds(2), nonInteractive: true);
        if (string.IsNullOrWhiteSpace(rows)) return null;
        // ps flattens argv. Use it only to shortlist PIDs, never to infer argument boundaries.
        byte[]? buffer = null;
        var incomplete = false;
        foreach (var row in rows.Split('\n')) {
            token.ThrowIfCancellationRequested();
            if (!row.Contains("bench", StringComparison.OrdinalIgnoreCase)) continue;
            var line = row.TrimStart();
            var separator = line.IndexOf(' ');
            if (separator <= 0 || !int.TryParse(line.AsSpan(0, separator), out var pid) || pid <= 0) continue;
            buffer ??= new byte[1024 * 1024];
            var arguments = Arguments(pid, buffer);
            if (arguments is null) incomplete = true;
            else if (IsBenchmark(arguments)) return true;
        }
        return incomplete ? null : false;
    }

    private const int ControlKernel = 1, KernelProcessArguments2 = 49;

    [DllImport("libc", EntryPoint = "sysctl")]
    private static extern int Sysctl(int[] name, uint count, [Out] byte[] output, ref nuint size, IntPtr input, nuint length);

    private static string[]? Arguments(int pid, byte[] buffer) {
        try {
            if (OperatingSystem.IsMacOS()) {
                nuint size = (nuint)buffer.Length;
                if (Sysctl([ControlKernel, KernelProcessArguments2, pid], 3, buffer, ref size, IntPtr.Zero, 0) != 0 ||
                    size > (nuint)buffer.Length) return null;
                return MacArguments(buffer.AsSpan(0, (int)size));
            }
            using var file = File.OpenRead($"/proc/{pid}/cmdline");
            var read = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return read == 0 || read == buffer.Length ? null : Encoding.UTF8.GetString(buffer, 0, read).TrimEnd('\0').Split('\0');
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            // Access can be restricted or the process can exit between the two observations.
            return null;
        } finally {
            Array.Clear(buffer);
        }
    }

    internal static string[]? MacArguments(ReadOnlySpan<byte> data) {
        // argc, executable path, padding, then NUL-delimited argv. Never decode trailing environment data.
        if (data.Length < sizeof(int)) return null;
        var count = BitConverter.ToInt32(data);
        data = data[sizeof(int)..];
        var end = data.IndexOf((byte)0);
        if (count is <= 0 or > 16384 || end < 0) return null;
        data = data[end..].TrimStart((byte)0);
        var arguments = new string[count];
        for (var i = 0; i < count; i++) {
            end = data.IndexOf((byte)0);
            if (end < 0) return null;
            arguments[i] = Encoding.UTF8.GetString(data[..end]);
            data = data[(end + 1)..];
        }
        return arguments;
    }

    // Match the executable or the program being launched, never arbitrary arguments (e.g. editor paths or SSH commands).
    internal static bool IsBenchmark(string[] parts) {
        if (parts.Length == 0) return false;
        var launcher = Path.GetFileName(parts[0]).ToLowerInvariant();
        if (launcher == "cargo") return parts is [_, "bench", ..];
        if (launcher == "go") return parts is [_, "test", ..] && parts.Any(p => p == "-bench" || p.StartsWith("-bench=", StringComparison.Ordinal));
        if (launcher == "dotnet") {
            if (parts is [_, "run", ..]) {
                var index = Array.IndexOf(parts, "--project");
                return index > 0 && index + 1 < parts.Length && !parts[..index].Contains("--") && Named(parts[index + 1]);
            }
            if (parts is [_, "exec", _, ..]) return Named(parts[2]);
            if (parts is [_, _, ..] && Named(parts[1])) return true;
            return parts is [_, _, "--anonymousPipes", _, _, "--benchmarkName", _, ..];
        }
        if (launcher is "pwsh" or "powershell") {
            var index = Array.FindIndex(parts, p => p.Equals("-File", StringComparison.OrdinalIgnoreCase));
            return index > 0 && index + 1 < parts.Length && !parts[..index].Any(p =>
                p.Equals("-Command", StringComparison.OrdinalIgnoreCase) || p.Equals("-c", StringComparison.OrdinalIgnoreCase))
                && Named(parts[index + 1]);
        }
        if (launcher is "python" or "python3" or "bash" or "sh" or "node")
            return parts.Length > 1 && Named(parts[1]);
        return Named(parts[0]) || parts is [_, "--anonymousPipes", _, _, "--benchmarkName", _, ..];
    }

    private static bool Named(string path) {
        var name = Path.GetFileName(path.TrimEnd('/'));
        if (name.StartsWith('-')) return false;
        if (Path.GetExtension(name).ToLowerInvariant() is ".dll" or ".exe" or ".csproj" or ".ps1" or ".py" or ".sh" or ".js")
            name = Path.GetFileNameWithoutExtension(name);
        return name.EndsWith("Benchmark", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("Benchmarks", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("bench", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".Bench", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-bench", StringComparison.OrdinalIgnoreCase);
    }
}
