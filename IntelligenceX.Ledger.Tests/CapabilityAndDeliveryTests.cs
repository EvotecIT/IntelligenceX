using System.Text.Json;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Contracts;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CapabilityAndDeliveryTests {
    [Fact]
    public void DiscoveryKeepsUnknownLevelsAndExcludesHiddenModelsAndUnrelatedFields() {
        using var data = JsonDocument.Parse("""
            {"models":[{"visibility":"hide","slug":"private"},
             {"visibility":"list","slug":"next-1","supported_reasoning_levels":[{"effort":"new_level"}],
             "input_modalities":["text","image"],"instructions":"never export this"}]}
            """);
        var model = Assert.Single(CapabilityCommand.Codex(data.RootElement));
        Assert.Equal("next-1", model.Id);
        Assert.Equal(["new_level"], model.Efforts);
        Assert.Equal(["text", "image"], model.Inputs);
        var aliases = CapabilityCommand.Claude("  --effort <level> (low, max)\n  --model <model> e.g. 'next'\n  --other <name> 'wrong'");
        Assert.Equal("next", Assert.Single(aliases).Id);
        Assert.Equal(["low", "max"], aliases[0].Efforts);
    }

    [Fact]
    public async Task RestartReadsSameJobAndChangedPlanStopsBeforeCredentialsOrGit() {
        var root = Directory.CreateTempSubdirectory("ix-queue-");
        try {
            var file = Path.Combine(root.FullName, "plan.json");
            var digest = new string('a', 64);
            File.WriteAllText(file, "{}");
            var path = PrDeliveryQueue.Enqueue(root.FullName, file, digest, "missing", "agent");
            Assert.Equal(path, PrDeliveryQueue.Enqueue(root.FullName, file, digest, "missing", "agent"));
            Assert.Throws<PrHold>(() => PrDeliveryQueue.Enqueue(root.FullName, file, digest, "different", "agent"));
            await PrDeliveryQueue.StepAsync(path, "agent", default);
            using var state = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("next").ValueKind);
            Assert.Equal(1, state.RootElement.GetProperty("steps").GetInt32());
            Assert.Equal(0, state.RootElement.GetProperty("quietWaits").GetInt32());
        } finally { root.Delete(true); }
    }

    [Fact]
    public async Task ReconfiguredAgentCannotMoveAReceiptToAnotherDirectory() {
        var root = Directory.CreateTempSubdirectory("ix-queue-");
        try {
            var dir = root.FullName;
            var config = Path.Combine(dir, "agent.json");
            var file = Path.Combine(dir, "plan.json");
            var changed = Path.Combine(dir, "different");
            File.WriteAllText(config, JsonSerializer.Serialize(new {
                machineId = "pc", reporterConfig = "reporter", coordinationConfig = "host",
                stateDirectory = changed, workspaceRoot = dir, capabilities = Array.Empty<string>()
            }));
            var plan = new PrDeliveryPlan("example/repo", dir, "feature/a", "main", new string('a', 40),
                new string('b', 40), "title", "body", "owner", "lease", "authority", "test", DateTimeOffset.UtcNow.AddMinutes(2));
            var source = JsonSerializer.Serialize(plan, LedgerJson.Options);
            File.WriteAllText(file, source);
            var path = PrDeliveryQueue.Enqueue(dir, file, LedgerScope.Id(source), "missing", config);
            await PrDeliveryQueue.StepAsync(path, config, default);
            using var state = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("queue-directory-changed", state.RootElement.GetProperty("state").GetString());
            Assert.False(Directory.Exists(changed));
        } finally { root.Delete(true); }
    }

    [Fact]
    public async Task DiscoveryDoesNotStartRelativeNativeCommands() {
        // A bare dotnet would find the test runtime on PATH and return its help.
        Assert.Null(await CapabilityCommand.ClaudeHelpAsync("dotnet", []));
    }

    [Fact]
    public async Task WindowsNpmProbeUsesTheSelectedDirectoryAndOnlyRequestsHelp() {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("ix npm & test ");
        try {
            Assert.Null(await CapabilityCommand.ClaudeHelpAsync(null, [root.FullName]));
            File.WriteAllText(Path.Combine(root.FullName, "claude.cmd"), """
                @echo off
                if not "%~1"=="--help" exit /b 9
                echo   --model ^<name^> e.g. 'fixture'
                """);
            var help = await CapabilityCommand.ClaudeHelpAsync(null, [".", root.FullName]);
            Assert.Equal("fixture", Assert.Single(CapabilityCommand.Claude(help!)).Id);
        } finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(null, "branch-busy")]
    [InlineData("settling", "explicit-enqueue-required")]
    [InlineData("agent-required", "agent-required")]
    public async Task BusyBranchRetriesOnlyUnstoppedJobs(string? stoppedState, string expected) {
        var root = Directory.CreateTempSubdirectory("ix-lock-");
        try {
            var dir = root.FullName;
            var queue = Directory.CreateDirectory(Path.Combine(dir, "pr-delivery")).FullName;
            var config = Path.Combine(dir, "agent.json");
            var file = Path.Combine(dir, "plan.json");
            var leases = Path.Combine(dir, "leases.json");
            File.WriteAllText(config, JsonSerializer.Serialize(new {
                machineId = "pc", reporterConfig = "reporter", coordinationConfig = "host",
                stateDirectory = dir, workspaceRoot = dir, capabilities = Array.Empty<string>()
            }));
            File.WriteAllText(leases, JsonSerializer.Serialize(new {
                endpoint = "http://127.0.0.1:7348", readToken = new string('a', 36), writeToken = new string('b', 36)
            }));
            var plan = new PrDeliveryPlan("example/repo", dir, "feature/a", "main", new string('a', 40),
                new string('b', 40), "title", "body", "owner", "lease", "authority", "test", DateTimeOffset.UtcNow.AddMinutes(2));
            var source = JsonSerializer.Serialize(plan, LedgerJson.Options);
            File.WriteAllText(file, source);
            var digest = LedgerScope.Id(source);
            var path = PrDeliveryQueue.Enqueue(queue, file, digest, leases, config);
            var alternate = Path.Combine(dir, "AGENT.json");
            Assert.Throws<PrHold>(() => PrDeliveryQueue.Enqueue(queue, file, digest, leases, config + ".other"));
            if (OperatingSystem.IsWindows()) {
                Assert.Equal(path, PrDeliveryQueue.Enqueue(queue, file, digest, leases, alternate));
                config = alternate;
            } else {
                Assert.Throws<PrHold>(() => PrDeliveryQueue.Enqueue(queue, file, digest, leases, alternate));
                var original = File.ReadAllText(path);
                await PrDeliveryQueue.StepAsync(path, alternate, default);
                Assert.Equal(original, File.ReadAllText(path));
            }
            var receiptPath = Path.Combine(queue, digest + ".json");
            var receipt = JsonSerializer.Serialize(new PrProgress(digest, stoppedState ?? "new", 17, QueueStopped: true), LedgerJson.Options);
            if (stoppedState is not null) File.WriteAllText(receiptPath, receipt);
            var key = LedgerScope.Id(plan.Repo, plan.Branch);
            using var held = new FileStream(Path.Combine(queue, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var before = DateTimeOffset.UtcNow;
            await PrDeliveryQueue.StepAsync(path, config, default);
            PrDeliveryQueue.Job Read() => JsonSerializer.Deserialize<PrDeliveryQueue.Job>(File.ReadAllText(path), LedgerJson.Options)!;
            var busy = Read();
            Assert.Equal(expected, busy.State);
            if (stoppedState is not null) {
                Assert.Null(busy.Next);
                Assert.Equal(17, busy.Number);
                Assert.Equal(0, busy.QuietWaits);
                Assert.Equal(receipt, File.ReadAllText(receiptPath));
                return;
            }
            Assert.InRange(busy.Next!.Value, before.AddSeconds(15), DateTimeOffset.UtcNow.AddSeconds(15));
            Assert.False(File.Exists(Path.Combine(queue, digest + ".json")));
            File.WriteAllText(file + ".pause", "");
            File.WriteAllText(path, JsonSerializer.Serialize(busy with { Next = before }, LedgerJson.Options));
            await PrDeliveryQueue.StepAsync(path, config, default);
            Assert.Equal("plan-expired-paused-or-changed", Read().State);
            Assert.Null(Read().Next);
        } finally { root.Delete(true); }
    }

    [Fact]
    public void PersistentlyDueJobsCannotReclaimEverySlot() {
        string[] paths = ["e", "c", "a", "d", "b", "f"];
        var first = PrDeliveryQueue.RoundRobin(paths, null).Take(4).ToArray();
        Assert.Equal(["a", "b", "c", "d"], first);
        Assert.Equal(["e", "f", "a", "b"], PrDeliveryQueue.RoundRobin(paths, first[^1]).Take(4).ToArray());
        Assert.Equal("e", PrDeliveryQueue.RoundRobin(paths.Where(p => p != "d"), "d").First());
    }

    [Fact]
    public void WorkerOnlyReschedulesQuietStates() {
        var now = DateTimeOffset.UtcNow;
        var job = new PrDeliveryQueue.Job("file", "digest", "lease", "config", now);
        var next = job.Advance(new("digest", "waiting", 42), now.AddSeconds(15));
        Assert.Equal(now.AddSeconds(15), next.Next);
        var done = next.Advance(new("digest", "agent-required"), now);
        Assert.Equal(42, done.Number);
        Assert.Null(done.Next);
        Assert.Equal(2, done.Steps);
        Assert.Equal(1, done.QuietWaits);
    }
}
