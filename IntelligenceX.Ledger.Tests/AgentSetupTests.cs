using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Agents;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class AgentSetupTests : IDisposable {
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ix-agent-setup-" + Guid.NewGuid().ToString("N"));

    // Tests never find the real Codex or Claude CLIs, so they can't change this machine's registrations.
    private static string? NoClis(string name) => null;

    private string Reporter(JsonObject? agent = null) {
        Directory.CreateDirectory(Path.Combine(_root, "coordination"));
        File.WriteAllText(Path.Combine(_root, "coordination", "host-client.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "coordination", "sessions-client.json"), "{}");
        var reporter = new JsonObject { ["machineId"] = "mac", ["endpoint"] = "https://ledger/" };
        if (agent is not null) reporter["agent"] = agent;
        var path = Path.Combine(_root, "reporter.json");
        File.WriteAllText(path, reporter.ToJsonString());
        return path;
    }

    /// <summary>An installed version folder as Install-LedgerAgent.ps1 leaves it.</summary>
    private string Version(bool hook) {
        var version = Path.Combine(_root, "agent-service", "versions", new string('a', 40));
        Directory.CreateDirectory(Path.Combine(version, "tools", "mcp"));
        File.WriteAllText(Path.Combine(version, "tools", "mcp", "IntelligenceX.Ledger.Mcp.dll"), "mcp");
        if (hook) {
            Directory.CreateDirectory(Path.Combine(version, "tools", "hook"));
            File.WriteAllText(Path.Combine(version, "tools", "hook", OperatingSystem.IsWindows() ? "IntelligenceX.Ledger.Hook.exe" : "IntelligenceX.Ledger.Hook"), "hook");
        }
        return version;
    }

    private AgentInstaller.Options Options(string reporter, string version, string[] capabilities) =>
        new(reporter, version, Path.Combine(_root, "agent.json"), Path.Combine(_root, "work"), capabilities, null, null, Apply: true);

    [Fact]
    public async Task InstallMovesTheAgentSettingsOutOfTheReporterOnceAndAgainIsANoOp() {
        var config = Reporter(new JsonObject { ["stateDirectory"] = "/state", ["capabilities"] = new JsonArray("macos-shell"), ["sweepSeconds"] = 5 });
        var options = Options(config, Version(hook: false), []);
        var steps = AgentInstaller.Plan(options, _root, NoClis);
        Assert.DoesNotContain(steps, s => s.Action.StartsWith("register-", StringComparison.Ordinal));
        Assert.Equal(["write-agent-config", "remove-reporter-agent-section", "restart-reporter"], steps.Select(s => s.Action).ToArray());
        foreach (var step in steps.Where(s => s.Apply is not null)) await step.Apply!();

        Assert.Null(JsonNode.Parse(File.ReadAllText(config))!["agent"]);
        Assert.True(File.Exists(config + ".before-agent-install"));
        var agent = AgentHost.Load(Path.Combine(_root, "agent.json"));
        Assert.Equal(("mac", config, "/state", 5d), (agent.MachineId, agent.ReporterConfig, agent.StateDirectory, agent.SweepSeconds));
        Assert.Equal(Path.Combine(_root, "coordination", "host-client.json"), agent.CoordinationConfig);
        Assert.Empty(AgentInstaller.Plan(options, _root, NoClis));
    }

    [Fact]
    public void RewrittenFilesKeepTheirOwnerOnlyPermissions() {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "private.json");
        LocalFiles.WriteAtomic(path, "{}");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        LocalFiles.WriteAtomic(path, "{\"a\":1}");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(path));
    }

    [Fact]
    public void AStoredCliThatIsNotInstalledIsLeftOut() {
        var config = Reporter();
        var reporter = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        var existing = new JsonObject { ["capabilities"] = new JsonArray("macos-shell"), ["claudeExecutable"] = "claude" };
        var agent = AgentInstaller.AgentSettings(Options(config, Version(hook: false), []), existing, reporter, _root, "host.json", NoClis);
        Assert.Null(agent["claudeExecutable"]);
    }

    // The repository roots decide what the local store's bootstrap policy allows. They live in the reporter's settings,
    // which older agent versions also read, so a reinstall keeps them and only an explicit --repository-root replaces them.
    [Fact]
    public void RepositoryRootsStayInTheReporterUnlessReplaced() {
        var config = Reporter();
        var reporter = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
        reporter["repositoryRoots"] = new JsonArray("/stored");
        var options = Options(config, Version(hook: false), ["macos-shell"]);
        Assert.Null(AgentInstaller.RepositoryRoots(options, reporter));
        Assert.Equal(["/chosen"], AgentInstaller.RepositoryRoots(options with { RepositoryRoots = ["/chosen"] }, reporter)!);
        Assert.Null(AgentInstaller.AgentSettings(options with { RepositoryRoots = ["/chosen"] }, null, reporter, _root, "host.json",
            NoClis)["repositoryRoots"]);
    }

    [Fact]
    public void InstallNeedsTheMachineClientFilesAnInstalledVersionAndACapability() {
        var config = Reporter();
        var options = Options(config, Path.Combine(_root, "missing"), ["macos-shell"]);
        Assert.Contains("tools/mcp", Assert.Throws<InvalidOperationException>(() => AgentInstaller.Plan(options, _root, NoClis)).Message);
        options = options with { Version = Version(hook: false) };
        File.Delete(Path.Combine(_root, "coordination", "sessions-client.json"));
        Assert.Contains("agent-enroll", Assert.Throws<InvalidOperationException>(() => AgentInstaller.Plan(options, _root, NoClis)).Message);
        File.WriteAllText(Path.Combine(_root, "coordination", "sessions-client.json"), "{}");
        Assert.Contains("--capability", Assert.Throws<InvalidOperationException>(() =>
            AgentInstaller.Plan(options with { Capabilities = [] }, _root, NoClis)).Message);
    }

    [Fact]
    public void TheInboxHookReplacesEarlierOnesAndKeepsOtherHooks() {
        Directory.CreateDirectory(Path.Combine(_root, ".claude"));
        var settings = Path.Combine(_root, ".claude", "settings.json");
        File.WriteAllText(settings, """
            {"model":"opus","hooks":{"SessionStart":[
              {"hooks":[{"type":"command","command":"dotnet ledger.dll hook --config r.json","async":true}]},
              {"hooks":[{"type":"command","command":"dotnet old/ledger.dll inbox --config r.json","timeout":30}]}],
              "CwdChanged":[{"hooks":[{"type":"command","command":"other-cwd-hook"}]}]}}
            """);
        AgentInstaller.RegisterHook(settings, "\"new/hook\" inbox --config \"r.json\"");
        AgentInstaller.RegisterHook(settings, "\"new/hook\" inbox --config \"r.json\"");
        var hooks = JsonNode.Parse(File.ReadAllText(settings))!["hooks"]!;
        var start = hooks["SessionStart"]!.AsArray().SelectMany(g => g!["hooks"]!.AsArray()).Select(h => h!["command"]!.GetValue<string>()).ToArray();
        Assert.Equal(["dotnet ledger.dll hook --config r.json", "\"new/hook\" inbox --config \"r.json\""], start);
        var cwd = hooks["CwdChanged"]!.AsArray().SelectMany(g => g!["hooks"]!.AsArray()).Select(h => h!["command"]!.GetValue<string>()).ToArray();
        Assert.Equal(["other-cwd-hook", "\"new/hook\" inbox --config \"r.json\""], cwd);
        Assert.Single(hooks["UserPromptSubmit"]!.AsArray());
        var changed = Assert.Single(Assert.Single(hooks["FileChanged"]!.AsArray())!["hooks"]!.AsArray())!;
        Assert.True(changed["asyncRewake"]!.GetValue<bool>());
        var stop = Assert.Single(Assert.Single(hooks["Stop"]!.AsArray())!["hooks"]!.AsArray())!;
        Assert.True(stop["async"]!.GetValue<bool>());
        Assert.True(AgentInstaller.HookRegistered(settings, "\"new/hook\" inbox --config \"r.json\""));
        Assert.False(AgentInstaller.HookRegistered(settings, "\"other/hook\" inbox --config \"r.json\""));
        Assert.Equal("opus", JsonNode.Parse(File.ReadAllText(settings))!["model"]!.GetValue<string>());
    }

    // An update removes old version folders, so read tools registered from one of them would stop starting. Registering again
    // drops every setting but the command, so a customized one stays as it is.
    [Theory]
    [InlineData("  Scope: User config (all projects)\n  Status: Connected\n  Type: stdio\n  Command: {0}\n  Args: {1}\n  Environment:\n\nTo remove this server, run: x\n", "", true)]
    [InlineData("  enabled: true\n  transport: stdio\n  command: {0}\n  args: {1}\n  cwd: -\n  env: -\n  remove: x\n", "", true)]
    [InlineData("  enabled: true\n  transport: stdio\n  command: {0}\n  args: {1}\n  cwd: -\n  env: -\n  remove: x\n", "backup", false)]
    [InlineData("  enabled: false\n  transport: stdio\n  command: {0}\n  args: {1}\n", "", false)]
    [InlineData("  enabled: true\n  disabled_tools: lease_acquire\n  command: {0}\n  args: {1}\n", "", false)]
    [InlineData("  enabled: true\n  command: {0}\n  args: {1}\n  cwd: /work\n", "", false)]
    [InlineData("  Scope: User config\n  Status: Failed to connect\n  Issue: CONNECTION_CLOSED: Connection closed\n  Type: stdio\n  Command: {0}\n  Args: {1}\n  Environment:\n", "", true)]
    [InlineData("  Scope: User config\n  Issue: CONNECTION_CLOSED: Connection closed\n  Command: {0}\n  Args: {1}\n  Environment:\n    MODE=test\n", "", false)]
    [InlineData("  Scope: Project config\n  Command: {0}\n  Args: {1}\n", "", false)]
    [InlineData("  Scope: User config\n  Command: {0}\n  Args: {1}\n  Environment:\n    TOKEN=x\n", "", false)]
    public void ReadToolsRegisteredFromAnOlderVersionMoveToTheNewOne(string output, string elsewhere, bool moves) {
        var versions = Path.Combine(_root, "versions");
        var config = Path.Combine(_root, "with space", "client.json");
        string[] Command(string folder, string mode) {
            var command = AgentInstaller.McpCommand(folder, config, mode);
            if (!OperatingSystem.IsWindows()) command[0] = "/other/dotnet";
            return command;
        }
        string Get(string folder, string mode) => "ix_ledger:\n" + string.Format(output, Command(folder, mode)[0], string.Join(' ', Command(folder, mode).Skip(1)));
        var old = Path.Combine(elsewhere.Length > 0 ? Path.Combine(_root, elsewhere) + versions : versions, new string('a', 40));
        // A preview plans from the kit's folder, an install from the installed one.
        foreach (var mode in new[] { "--context-config", "--lease-config" }) {
            foreach (var target in new[] { Path.Combine(_root, "kit"), Path.Combine(versions, new string('b', 40)) }) {
                var move = AgentInstaller.ReadMcpMove(Get(old, mode), versions, target);
                Assert.Equal(moves ? Command(target, mode) : null, move?.Moved);
                Assert.Equal(moves ? Command(old, mode) : null, move?.Current);
            }
            Assert.Null(AgentInstaller.ReadMcpMove(Get(old, mode), versions, old));
        }
    }

    [Fact]
    public void EnrollAddsScopedPrincipalsOnceAndWritesTheMachineFiles() {
        Directory.CreateDirectory(_root);
        var configuration = Path.Combine(_root, "configuration.json");
        File.WriteAllText(configuration, """
            {"principals":[{"id":"pc-host","role":"host","token":"t1","projects":["IntelligenceX"],"machineId":"workstation"}],
             "initialPolicy":{"machines":[{"id":"workstation"},{"id":"builder"}]}}
            """);
        var service = Path.Combine(_root, "service.json");
        File.WriteAllText(service, new JsonObject { ["coordinationConfigPath"] = configuration, ["port"] = 7348 }.ToJsonString());
        var output = Path.Combine(_root, "out");

        var preview = AgentEnrollment.Enroll(service, "builder", output, local: true, apply: false);
        Assert.True(preview.ConfigurationChanged);
        Assert.False(Directory.Exists(output));
        var applied = AgentEnrollment.Enroll(service, "builder", output, local: true, apply: true);
        Assert.Equal(("builder-host", "builder-sessions"), (applied.HostPrincipal, applied.SessionsPrincipal));
        var principals = JsonNode.Parse(File.ReadAllText(configuration))!["principals"]!.AsArray();
        Assert.Equal(3, principals.Count);
        Assert.Empty(principals[1]!["projects"]!.AsArray());
        Assert.Empty(principals[2]!["projects"]!.AsArray());
        Assert.Throws<InvalidOperationException>(() =>
            AgentEnrollment.Enroll(service, "builder", output, local: true, apply: true, ["example/private"]));
        Assert.Equal("http://127.0.0.1:7348/", JsonNode.Parse(File.ReadAllText(Path.Combine(output, "sessions-client.json")))!["endpoint"]!.GetValue<string>());

        Assert.False(AgentEnrollment.Enroll(service, "builder", output, local: true, apply: true).ConfigurationChanged);
        Assert.Equal("pc-host", AgentEnrollment.Enroll(service, "workstation", output, local: true, apply: false).HostPrincipal);
        Assert.Throws<InvalidOperationException>(() => AgentEnrollment.Enroll(service, "not a machine", output, local: true, apply: false));
    }

    [Fact]
    public void EnrollmentRefusesAnOversizedFinalConfigurationBeforePublishingAnyCredentials() {
        Directory.CreateDirectory(_root);
        var configuration = Path.Combine(_root, "configuration.json");
        var principals = new JsonArray();
        for (var i = 0; i < Coordination.CoordinationConfiguration.MaximumPrincipals - 1; i++)
            principals.Add(new JsonObject { ["role"] = "client", ["id"] = $"client-{i}", ["machineId"] = "existing" });
        var original = new JsonObject { ["principals"] = principals }.ToJsonString();
        File.WriteAllText(configuration, original);
        var service = Path.Combine(_root, "service.json");
        File.WriteAllText(service, new JsonObject { ["coordinationConfigPath"] = configuration }.ToJsonString());
        var output = Path.Combine(_root, "out");
        var error = Assert.Throws<InvalidOperationException>(() => AgentEnrollment.Enroll(service, "new-host", output, true, true));
        Assert.Contains("configuration limits", error.Message);
        Assert.Equal(original, File.ReadAllText(configuration));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void RemoteEnrollmentPinsTheConfiguredServerCertificate() {
        Directory.CreateDirectory(_root);
        const string password = "ledger-enrollment-fixture";
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ledger-fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var pfx = Path.Combine(_root, "ledger.pfx");
        File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, password));

        var configuration = Path.Combine(_root, "configuration.json");
        File.WriteAllText(configuration, """
            {"principals":[{"id":"pc-host","role":"host","token":"t1","projects":["IntelligenceX"],"machineId":"workstation"}]}
            """);
        var service = Path.Combine(_root, "service.json");
        File.WriteAllText(service, new JsonObject {
            ["coordinationConfigPath"] = configuration,
            ["lanAddress"] = "192.0.2.1",
            ["port"] = 17348,
            ["certificatePath"] = pfx,
            ["certificatePassword"] = password
        }.ToJsonString());
        var output = Path.Combine(_root, "out");

        AgentEnrollment.Enroll(service, "builder", output, local: false, apply: true);

        foreach (var file in new[] { "host-client.json", "sessions-client.json" }) {
            var client = JsonNode.Parse(File.ReadAllText(Path.Combine(output, file)))!;
            Assert.Equal("https://192.0.2.1:17348/", client["endpoint"]!.GetValue<string>());
            Assert.Equal(certificate.GetCertHashString(HashAlgorithmName.SHA256), client["certificateSha256"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task StopEndsOnlyTheAgentItsReceiptNamesAndLeavesOtherLedgerProcessesRunning() {
        // Runs the real installer script, so it needs PowerShell 7.5 (the script's minimum) and the source tree.
        var script = FindScript();
        var pwsh = await FindPowerShellAsync();
        if (script is null || pwsh is null) return;
        var started = new List<System.Diagnostics.Process>();
        try {
            var agent = Sleeper(pwsh, started);
            // Stands in for an MCP server whose path sits under the same install, as session MCP servers do.
            var mcp = Sleeper(pwsh, started);
            var state = Path.Combine(_root, "state");
            Directory.CreateDirectory(state);
            File.WriteAllText(Path.Combine(_root, "agent.json"), new JsonObject { ["stateDirectory"] = state }.ToJsonString());
            File.WriteAllText(Path.Combine(state, "agent-process.json"), new JsonObject {
                ["pid"] = agent.Id, ["startedAtUtc"] = agent.StartTime.ToUniversalTime().ToString("o")
            }.ToJsonString());
            var (exit, output, errors) = await RunAsync(pwsh, started, "-NoProfile", "-NonInteractive", "-File", script, "-Action", "Stop", "-Root", _root);
            Assert.True(exit == 0, errors);
            Assert.Contains(agent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), output);
            Assert.True(agent.HasExited);
            Assert.False(mcp.HasExited);
        } finally {
            foreach (var process in started) {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.Dispose();
            }
        }
    }

    [Fact]
    public async Task OldVersionsGoExceptOnesARunningProcessWasStartedFrom() {
        var script = FindScript();
        var pwsh = await FindPowerShellAsync();
        if (script is null || pwsh is null) return;
        var versions = Path.Combine(_root, "agent-service", "versions");
        string Folder(string name) { var path = Path.Combine(versions, name, "tools", "mcp"); Directory.CreateDirectory(path); return path; }
        foreach (var name in new[] { "current", "previous", "unused" }) File.WriteAllText(Path.Combine(Folder(name), "a.dll"), "x");
        // Stands in for the MCP server of a session that is still open. Like dotnet hosting the MCP dll on macOS,
        // the process runs from a host outside the folder and names a file inside it.
        var registered = Path.Combine(Folder("registered-José"), "server.dll");
        var client = Path.Combine(_root, "client.json");
        File.WriteAllText(client, System.Text.Json.JsonSerializer.Serialize(new {
            args = new[] { registered, @"\\server\share\versions\old\server.dll" }
        }));
        Assert.Contains(@"Jos\u00E9", File.ReadAllText(client));
        var toml = Path.Combine(_root, "config.toml");
        File.WriteAllText(toml, "command = '" + Path.Combine(Folder("toml"), "server.dll") + "'");
        var hosted = Path.Combine(Folder("in-use"), "server.ps1");
        File.WriteAllText(hosted, "Start-Sleep 120");
        var started = new List<System.Diagnostics.Process>();
        try {
            started.Add(System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(pwsh) {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-File", hosted } })!);
            // Loads only the function from the script, so nothing else in it runs.
            var command = $$"""
                $ast = [System.Management.Automation.Language.Parser]::ParseFile('{{script.Replace("'", "''")}}', [ref]$null, [ref]$null)
                $ast.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -in 'Remove-OldVersions','Get-LedgerClientReferences' }, $true) | ForEach-Object { Invoke-Expression $_.Extent.Text }
                if (@(Get-LedgerClientReferences '{{client.Replace("'", "''")}}') -cnotcontains '//server/share/versions/old/server.dll') {
                    throw 'Lost the network share prefix.'
                }
                $Versions = '{{versions.Replace("'", "''")}}'
                Remove-OldVersions @('current', 'previous') -ClientFiles @('{{client.Replace("'", "''")}}','{{toml.Replace("'", "''")}}')
                """;
            var (exit, output, errors) = await RunAsync(pwsh, started, "-NoProfile", "-NonInteractive", "-Command", command);
            Assert.True(exit == 0, errors);
            Assert.Equal("", errors.Trim());
            Assert.Contains("Kept in-use: 1 running process(es)", output);
            Assert.Equal(["current", "in-use", "previous", "registered-José", "toml"],
                Directory.GetDirectories(versions).Select(path => Path.GetFileName(path)!).Order().ToArray());
            Assert.True(File.Exists(hosted));
        } finally {
            foreach (var process in started) {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.WaitForExit();
                process.Dispose();
            }
        }
    }

    private static System.Diagnostics.Process Sleeper(string pwsh, List<System.Diagnostics.Process> started) {
        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(pwsh) {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep 120" } })!;
        started.Add(process);
        return process;
    }

    /// <summary>Runs a process with a one-minute limit; on timeout it is killed and the test fails.</summary>
    private static async Task<(int Exit, string Output, string Errors)> RunAsync(string file, List<System.Diagnostics.Process> started,
        params string[] arguments) {
        var info = new System.Diagnostics.ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var process = System.Diagnostics.Process.Start(info)!;
        started.Add(process);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var errors = process.StandardError.ReadToEndAsync(limit.Token);
        await process.WaitForExitAsync(limit.Token);
        return (process.ExitCode, await output, await errors);
    }

    /// <summary>The first pwsh on PATH that is at least 7.5, or null when there is none.</summary>
    private static async Task<string?> FindPowerShellAsync() {
        var name = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
            var candidate = Path.Combine(folder, name);
            if (!File.Exists(candidate)) continue;
            var started = new List<System.Diagnostics.Process>();
            try {
                var (exit, output, _) = await RunAsync(candidate, started, "-NoProfile", "-NonInteractive", "-Command", "$PSVersionTable.PSVersion.ToString()");
                if (exit == 0 && System.Version.TryParse(output.Trim().Split('-')[0], out var version) && version >= new System.Version(7, 5)) return candidate;
            } catch (Exception error) when (error is System.ComponentModel.Win32Exception or OperationCanceledException) {
            } finally { foreach (var process in started) process.Dispose(); }
        }
        return null;
    }

    private static string? FindScript() {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent) {
            var candidate = Path.Combine(folder.FullName, "IntelligenceX.Ledger", "Install", "Install-LedgerAgent.ps1");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public void Dispose() {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
