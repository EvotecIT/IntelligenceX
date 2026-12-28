namespace IntelligenceX.Ledger.Reporting;

/// <summary>Observe local processes regardless of the launcher. Never send or log command lines.</summary>
internal static class BenchmarkActivity {
    internal static async Task<bool?> ObserveAsync(CancellationToken token) {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return null;
        var rows = await ReporterWorkspaceCache.RunBoundedAsync("/bin/ps", "", ["-axww", "-o", "args="],
            token, TimeSpan.FromSeconds(2), nonInteractive: true);
        return string.IsNullOrWhiteSpace(rows) ? null : rows.Split('\n').Any(IsBenchmark);
    }

    // Match the executable or the program being launched, never arbitrary arguments (e.g. editor paths or SSH commands).
    internal static bool IsBenchmark(string command) {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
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
