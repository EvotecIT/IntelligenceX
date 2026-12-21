using System.Text.Json;
using System.Text.RegularExpressions;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal static class CapabilityCommand {
    internal sealed record Model(string Id, string[] Efforts, string[] Inputs, string? Name = null, string? DefaultEffort = null);

    internal static Model[] Codex(JsonElement root) {
        static string[] Values(JsonElement item, string key) =>
            item.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array
                ? array.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.Object &&
                    value.TryGetProperty("effort", out var effort) ? effort : value)
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!).Where(Identifier).Distinct().Take(32).ToArray() : [];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Array) return [];
        var result = new List<Model>();
        foreach (var model in models.EnumerateArray()) {
            if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("visibility", out var visibility) ||
                visibility.ValueKind != JsonValueKind.String || !visibility.ValueEquals("list") || !model.TryGetProperty("slug", out var id) ||
                id.ValueKind != JsonValueKind.String || !Identifier(id.GetString()!)) continue;
            static string? Text(JsonElement item, string key) => item.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 128 } text &&
                !text.Any(char.IsControl) ? text : null;
            result.Add(new(id.GetString()!, Values(model, "supported_reasoning_levels"), Values(model, "input_modalities"),
                Text(model, "display_name"), Text(model, "default_reasoning_level") is { } level && Identifier(level) ? level : null));
            if (result.Count == 128) break;
        }
        return result.ToArray();
    }

    private static bool Identifier(string text) => text.Length is > 0 and <= 128 &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // The local help exposes examples, never account entitlement. Unknown formats yield no guesses.
    internal static Model[] Claude(string help) {
        var sections = Regex.Split(help.ReplaceLineEndings("\n"), @"(?m)^ +--");
        string Section(string flag) => sections.FirstOrDefault(s => s.StartsWith(flag + " <", StringComparison.Ordinal)) ?? "";
        var levels = Regex.Match(Section("effort"), @"\(([a-z, ]+)\)").Groups[1].Value
            .Split(',', StringSplitOptions.TrimEntries).Where(Identifier).ToArray();
        return Regex.Matches(Section("model"), "'([a-z0-9.-]+)'").Select(match => match.Groups[1].Value)
            .Where(Identifier).Distinct().Take(32).Select(alias => new Model(alias, levels, [])).ToArray();
    }

    internal static async Task<string?> ClaudeHelpAsync(string? native, IEnumerable<string> search) {
        var timeout = TimeSpan.FromSeconds(5);
        if (native is not null && Path.IsPathFullyQualified(native))
            return await ReporterWorkspaceCache.RunBoundedAsync(native, "", ["--help"], default, timeout, true);
        if (!OperatingSystem.IsWindows()) return null;

        // npm's launcher needs cmd. Keep paths out of the command text, disable AutoRun,
        // and select the exact shim by working directory rather than searching from the checkout.
        foreach (var entry in search) {
            var folder = entry.Trim('"');
            if (!Path.IsPathFullyQualified(folder) || Path.GetPathRoot(folder)?.Length != 3 ||
                !File.Exists(Path.Combine(folder, "claude.cmd"))) continue;
            return await ReporterWorkspaceCache.RunBoundedAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                folder, ["/d", "/v:off", "/c", @".\claude.cmd", "--help"], default, timeout, true, workingDirectory: folder);
        }
        return null;
    }

    internal static async Task<int> RunAsync(string[] args) {
        if (args is not ([_] or [_, "--client", _])) return 2;
        LedgerCapabilities? writer = null;
        string? failure = null;
        if (args.Length == 3) {
            try {
                using var client = new LedgerReadClient(LedgerClientSettings.Load(args[2]));
                writer = await client.CapabilitiesAsync();
            } catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or
                InvalidDataException or OperationCanceledException or UnauthorizedAccessException) { failure = ex.GetType().Name; }
        }
        var home = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var cache = new FileInfo(Path.Combine(home, "models_cache.json"));
        Model[] codex = [];
        DateTime? observed = null;
        try {
            if (cache.Exists && cache.Length <= 16 * 1024 * 1024) {
                using var document = JsonDocument.Parse(File.ReadAllBytes(cache.FullName));
                codex = Codex(document.RootElement);
                observed = cache.LastWriteTimeUtc;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        var search = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var help = await ClaudeHelpAsync(Agents.AgentInstaller.Find("claude"),
            search.Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm")));
        Console.WriteLine(JsonSerializer.Serialize(new {
            build = Program.BuildCommit, local = new[] { "pr-submit", "watch", "enqueue" }, writer, failure,
            codexCacheUtc = observed, codex, claudeCliExamples = Claude(help ?? "")
        }, LedgerJson.Options));
        return failure is null ? 0 : 1;
    }
}
