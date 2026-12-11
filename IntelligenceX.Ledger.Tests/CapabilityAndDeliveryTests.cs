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
