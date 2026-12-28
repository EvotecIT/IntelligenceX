using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Mcp;
using ModelContextProtocol;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class ModelCatalogTests : IDisposable {
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private static readonly CoordinationPrincipal Sessions = new("pc-sessions", "client", "unused", ["sample"], "pc");
    private readonly string _directory = Directory.CreateDirectory(LedgerTestPaths.NewDirectory("model-catalog")).FullName;

    // The shape Codex writes to models_cache.json, trimmed to the fields the reader uses. Hidden models are left out.
    private const string CodexCache = """
        {"fetched_at":"2030-01-01T00:00:00Z","client_version":"0.1.0","models":[
          {"slug":"gpt-6.3-astra","display_name":"GPT-6.3-Astra","visibility":"list","default_reasoning_level":"medium",
           "supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"},{"effort":"max"},{"effort":"ultra"},{"effort":"persistent"}]},
          {"slug":"gpt-6.2-astra","display_name":"GPT-6.2-Astra","visibility":"list","supported_reasoning_levels":[{"effort":"low"},{"effort":"high"}]},
          {"slug":"gpt-6.2-sol","display_name":"GPT-6.2-Sol","visibility":"list",
           "supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"},{"effort":"xhigh"},{"effort":"max"},{"effort":"ultra"}]},
          {"slug":"gpt-reserve","display_name":"GPT-Reserve","visibility":"hide","supported_reasoning_levels":[{"effort":"low"}]},
          {"slug":"gpt-6.1-terra","display_name":"GPT-6.1 Terra","visibility":"list","supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"}]},
          {"slug":"gpt-5.6-terra","display_name":"GPT-5.6-Terra","visibility":"list","supported_reasoning_levels":[{"effort":"low"}]}
        ]}
        """;

    private ProviderCatalog Codex() {
        File.WriteAllText(Path.Combine(_directory, "models_cache.json"), CodexCache);
        File.WriteAllText(Path.Combine(_directory, "config.toml"), "model = 'gpt-6.2-sol'\nmodel_reasoning_effort = \"high\"\n[profiles.other]\nmodel = \"gpt-6.1-terra\"\n");
        return ModelCatalogReader.Codex(_directory, ["gpt-6.2-sol"])!;
    }

    private static ProviderCatalog Claude() => ModelCatalogReader.Claude(
        "  --effort <level>   Effort level (low, medium, high, xhigh, max)\n  --model <model>   Use an alias (e.g. 'fable', 'opus', or 'sonnet') or a full name.\n",
        ["claude-opus-5-5", "claude-haiku-5-5"])!;

    [Fact]
    public void ShortNamesResolveToTheExactIdsTheClientLists() {
        var codex = Codex();
        Assert.Equal(("codex", "gpt-6.2-sol"), (codex.Provider, codex.DefaultModel));
        Assert.DoesNotContain(codex.Models, model => model.Id == "gpt-reserve");
        Assert.True(codex.Models.Single(model => model.Id == "gpt-6.2-sol").Observed);
        Assert.Equal("gpt-6.2-sol", ModelAliases.Resolve("sol-6.2", codex.Models));
        Assert.Equal("gpt-6.2-sol", ModelAliases.Resolve("Sol 6.2", codex.Models));
        Assert.Equal("gpt-6.2-sol", ModelAliases.Resolve("sol", codex.Models));
        Assert.Equal("gpt-6.3-astra", ModelAliases.Resolve("astra 6.3", codex.Models));
        Assert.Equal("gpt-6.2-astra", ModelAliases.Resolve("astra-6.2", codex.Models));
        // A bare family name takes the client's preferred model of that family.
        Assert.Equal("gpt-6.1-terra", ModelAliases.Resolve("terra", codex.Models));
        Assert.Equal("gpt-6.1-terra", ModelAliases.Resolve("GPT-6.1 Terra", codex.Models));
        Assert.Equal("gpt-6.3-astra", ModelAliases.Resolve("GPT-6.3-ASTRA", codex.Models));
        Assert.Null(ModelAliases.Resolve("sol 6.9", codex.Models));
        Assert.Null(ModelAliases.Resolve("luna", codex.Models));
        Assert.Null(ModelAliases.Resolve("gpt", codex.Models));

        var claude = Claude();
        Assert.Equal("opus", ModelAliases.Resolve("Opus", claude.Models));
        Assert.Equal("claude-opus-5-5", ModelAliases.Resolve("opus 5.5", claude.Models));
        Assert.Equal("claude-haiku-5-5", ModelAliases.Resolve("haiku", claude.Models));
        Assert.Equal("claude-sonnet-4-20250514", ModelAliases.Resolve("sonnet 4", [new CatalogModel("claude-sonnet-4-20250514")]));
        Assert.Null(ModelAliases.Resolve("claude-sonnet-4-20250515", [new CatalogModel("claude-sonnet-4-20250514")]));
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], claude.Models.Single(model => model.Id == "claude-opus-5-5").Efforts);
    }

    private CoordinationEngine Engine(out CoordinationState state, bool catalog = true) {
        state = new CoordinationState { Policy = new(1, [
            new("pc", 4, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["claude", "codex"]),
            new("mac", 4, 1, 4, 4096, ["macos-shell"], AllowedCreateProviders: ["codex"]) ]) };
        return new CoordinationEngine(state, Now) {
            ModelCatalogs = catalog ? new Dictionary<string, ProviderCatalog[]> { ["pc"] = [Codex(), Claude()] } : null
        };
    }

    private static CoordinationAsk Ask(string id) =>
        new(id, "Release the package.", "sample", "main", Commit, "claude", "requester-session", "pc", "codex");

    [Fact]
    public void AnAskKeepsItsModelNameAndAModelOrEffortTheMachineLacksIsRefusedBeforeAdmission() {
        var engine = Engine(out var state);
        var work = engine.Ask(Ask("sol") with { Model = "sol 6.2", Effort = "medium" }, Sessions);
        Assert.Equal(("sol-6.2", "medium"), (work.Request.Helper!.Model, work.Request.Helper.Effort));
        Assert.Equal(("gpt-6.2-sol", "verified"), (engine.LastAskPreview!.Model, engine.LastAskPreview.Check));
        // A retry that repeats the name is the same ask, also once the machine's catalog has expired.
        Assert.Same(state.Work["sol"], engine.Ask(Ask("sol") with { Model = "sol 6.2", Effort = "medium" }, Sessions));
        Assert.Same(state.Work["sol"], new CoordinationEngine(state, Now).Ask(Ask("sol") with { Model = "sol 6.2", Effort = "medium" }, Sessions));

        Assert.Equal(CoordinationEngine.ModelUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("missing") with { Model = "sol-9" }, Sessions)).Message);
        Assert.Equal(CoordinationEngine.EffortUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("persistent-sol") with { Model = "sol", Effort = "persistent" }, Sessions)).Message);
        // With no model named, the effort is checked against the model Codex is configured to use.
        Assert.Equal(CoordinationEngine.EffortUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("persistent-default") with { Effort = "persistent" }, Sessions)).Message);
        Assert.Equal("persistent", engine.Ask(Ask("persistent-astra") with { Model = "astra", Effort = "persistent" }, Sessions)
            .Request.Helper!.Effort);
        Assert.DoesNotContain("missing", state.Work.Keys);
        Assert.DoesNotContain("persistent-sol", state.Work.Keys);

        engine.Ask(Ask("claude") with { Provider = "claude", Model = "opus 5.5" }, Sessions);
        Assert.Equal("claude-opus-5-5", engine.LastAskPreview!.Model);
        // Claude's list is partial: a full id it hasn't seen goes through unverified, but its effort list still applies.
        engine.Ask(Ask("claude-new") with { Provider = "claude", Model = "claude-sonnet-5-5" }, Sessions);
        Assert.Equal(("claude-sonnet-5-5", "unverified"), (engine.LastAskPreview!.Model, engine.LastAskPreview.Check));
        Assert.Equal(CoordinationEngine.EffortUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("claude-ultra") with { Provider = "claude", Model = "opus", Effort = "minimal" }, Sessions)).Message);
    }

    [Fact]
    public void AMachineThatCanRunTheChoiceIsFoundAndOnlyItGetsTheHelper() {
        static ProviderCatalog Listing(string id, params string[] efforts) =>
            new("codex", "test", Now, null, [new CatalogModel(id) { Efforts = efforts }]);
        var state = new CoordinationState { Policy = new(1, [
            new("pc", 4, 1, 4, 4096, ["shared"], AllowedCreateProviders: ["codex"]),
            new("mac", 4, 1, 4, 4096, ["shared"], AllowedCreateProviders: ["codex"]),
            new("studio", 4, 1, 4, 4096, ["shared"], AllowedCreateProviders: ["codex"]) ]) };
        var catalogs = new Dictionary<string, ProviderCatalog[]> {
            ["pc"] = [Listing("gpt-6.2-sol", "low")], ["mac"] = [Listing("gpt-6.3-sol", "low", "high")] };
        var engine = new CoordinationEngine(state, Now) { ModelCatalogs = catalogs };
        // The model and effort are one choice: the Mac's sol takes high effort even though the PC's sol comes first.
        var choice = engine.CheckModel("codex", ["pc", "mac"], "sol", "high", fromAsk: true);
        Assert.Equal(("gpt-6.3-sol", true), (choice.Model, choice.Verified));
        Assert.Equal(CoordinationEngine.EffortUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.CheckModel("codex", ["pc", "mac"], "sol", "max", fromAsk: true)).Message);
        // The studio reported nothing, so a model the others lack might still run there.
        Assert.Equal(("new-model", false), (engine.CheckModel("codex", ["pc", "mac", "studio"], "new-model", null, true) is var open
            ? (open.Model, open.Verified) : default));
        Assert.Equal(CoordinationEngine.ModelUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.CheckModel("codex", ["pc", "mac"], "new-model", null, true)).Message);

        // A machine with no helper slot can't run the ask, so its listing doesn't admit it; the others are tried in the
        // scheduler's order, so the preview names the model the Mac would run.
        var asks = new CoordinationState { Policy = new(1, [
            new("pc", 0, 1, 4, 4096, ["shared"], AllowedCreateProviders: ["codex"]),
            new("mac", 4, 1, 4, 4096, ["shared"], AllowedCreateProviders: ["codex"]) ]) };
        var admission = new CoordinationEngine(asks, Now) { ModelCatalogs = new Dictionary<string, ProviderCatalog[]> {
            ["pc"] = [Listing("gpt-6.2-sol", "low")], ["mac"] = [Listing("gpt-6.3-sol", "low")] } };
        Assert.Equal(CoordinationEngine.ModelUnsupported, Assert.Throws<CoordinationConflictException>(() => admission.Ask(
            Ask("pc-only") with { MachineId = null, Capability = "shared", Model = "gpt-6.2-sol", Effort = "low" }, Sessions)).Message);
        admission.Ask(Ask("any-sol") with { MachineId = null, Capability = "shared", Model = "sol", Effort = "low" }, Sessions);
        Assert.Equal("gpt-6.3-sol", admission.LastAskPreview!.Model);

        foreach (var node in state.Policy.Machines)
            engine.ObserveHost(new(node.Id, "boot", Now, ["shared"], CreatableProviders: ["codex"]),
                new(node.Id + "-host", "host", "unused", ["sample"], node.Id));
        var portable = Ask("shared-first") with { MachineId = null, Capability = "shared", Model = "sol", Effort = "low" };
        Assert.Equal("mac", engine.Ask(portable, Sessions).Machine);
        Assert.Equal("pc", engine.Ask(portable with { Id = "shared-second" }, Sessions).Machine);
        Assert.Equal(("pc", "gpt-6.2-sol", "verified"), (engine.LastAskPreview!.Machine, engine.LastAskPreview.Model, engine.LastAskPreview.Check));

        var request = new CoordinationRequest("help", "goal", "help", "shared", null, null, new(AgentSlots: 1),
            new("sample", "main", Commit, null, "ask", "ask"), [], 1, "ask", "codex", Helper: new("sol", "high"));
        Assert.Equal(["mac", "studio"], new[] { "pc", "mac", "studio" }.Where(machine => engine.ModelPlaceable(request, machine)));
    }

    [Fact]
    public void TheRunningMachineTurnsTheNameIntoItsClientsId() {
        var before = LocalModels.Latest;
        try {
            LocalModels.Latest = new(Now, [Codex(), Claude()]);
            Assert.Equal("gpt-6.2-sol", LocalModels.Resolve("codex", "sol-6.2"));
            Assert.Equal("claude-opus-5-5", LocalModels.Resolve("claude", "opus-5.5"));
            Assert.Equal("opus", LocalModels.Resolve("claude", "opus"));
            Assert.Equal("not-listed", LocalModels.Resolve("codex", "not-listed"));
            Assert.Null(LocalModels.Resolve("codex", null));
        } finally { LocalModels.Latest = before; }
    }

    [Fact]
    public void ABadPolicyDefaultIsNamedAndAMachineWithoutACatalogStaysUnverified() {
        var engine = Engine(out var state);
        state.Policy.Ask.Models["engine"]["codex"] = new() { Model = "gpt-4-retired", Effort = "high" };
        Assert.Equal(CoordinationEngine.PolicyModelUnsupported, Assert.Throws<CoordinationConflictException>(() =>
            engine.Ask(Ask("policy"), Sessions)).Message);

        // The Mac has reported no catalog, so its asks go through as they always did.
        var mac = engine.Ask(Ask("mac") with { MachineId = "mac", Model = "anything-new" }, Sessions);
        Assert.Equal("anything-new", mac.Request.Helper!.Model);
        Assert.Equal("unverified", engine.LastAskPreview!.Check);

        var unchecked_ = Engine(out _, catalog: false);
        Assert.Equal("sol-6.2", unchecked_.Ask(Ask("plain") with { Model = "sol-6.2" }, Sessions).Request.Helper!.Model);
    }

    [Fact]
    public void ThePreviewSaysWhereTheModelAndEffortCameFrom() {
        var engine = Engine(out _);
        engine.Ask(Ask("from-policy"), Sessions);
        var preview = engine.LastAskPreview!;
        Assert.Equal(("codex", null, "client-default", "high", "policy", "verified"),
            (preview.Provider, preview.Model, preview.ModelSource, preview.Effort, preview.EffortSource, preview.Check));
        Assert.Contains(preview.Choices.Single().Providers.Single().Models, model => model.Id == "gpt-6.3-astra");

        engine.Ask(Ask("named") with { Model = "terra", Effort = "low" }, Sessions);
        Assert.Equal(("gpt-6.1-terra", "terra", "ask"), (engine.LastAskPreview!.Model, engine.LastAskPreview.RequestedModel,
            engine.LastAskPreview.ModelSource));
    }

    [Fact]
    public async Task TheObservedModelOfASessionIsKeptForStatusAndCatalogsSurviveARestart() {
        var session = Guid.NewGuid().ToString();
        var counters = new UsageCounters("codex", "rollout.jsonl");
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        foreach (var line in new[] {
            $$$"""{"type":"session_meta","timestamp":"{{{at.AddSeconds(-2):O}}}","payload":{"id":"{{{session}}}"}}""",
            $$$"""{"type":"turn_context","timestamp":"{{{at.AddSeconds(-1):O}}}","payload":{"model":"gpt-6.2-sol","effort":"medium"}}""",
            "{\"type\":\"event_msg\",\"timestamp\":\"" + at.ToString("O") + "\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"input_tokens\":120,\"output_tokens\":30}}}}"
        }) {
            using var json = JsonDocument.Parse(line);
            counters.Read(json.RootElement);
        }
        var now = DateTimeOffset.UtcNow;
        var observed = Assert.Single(ModelCatalogReader.Sessions(counters.Samples.Values, now));
        Assert.Equal((session, "gpt-6.2-sol", "medium"), (observed.SessionId, observed.Model, observed.Effort));
        Assert.Equal(new ModelTokens("gpt-6.2-sol", "medium", 120, 30), Assert.Single(observed.Models));

        var policy = new CoordinationPolicy(1, [new("pc", 4, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["codex"])]);
        var snapshot = new MachineModelSnapshot(now, [Codex()]) { Sessions = [observed] };
        Assert.True(CoordinationStore.ValidModels(snapshot, now));
        Assert.False(CoordinationStore.ValidModels(snapshot with { Sessions = [observed with { SessionId = "C:/private/path" }] }, now));
        var path = Path.Combine(_directory, "coordination.db");
        using (var store = new CoordinationStore(path, policy)) {
            await store.InitializeAsync();
            Assert.True(await store.PublishModelsAsync("pc", snapshot, default));
            var view = store.SessionModel("pc", "codex", session.ToUpperInvariant(), now)!;
            Assert.Equal(("gpt-6.2-sol", "medium"), (view.Model, view.Effort));
            Assert.Null(store.SessionModel("pc", "claude", session, now));
            Assert.Equal(new ModelTokens("gpt-6.2-sol", "medium", 120, 30), Assert.Single(store.RecentModelUsage("codex", now)));
        }
        using var reopened = new CoordinationStore(path, policy);
        await reopened.InitializeAsync();
        var report = await reopened.ModelCatalogAsync(now, default);
        Assert.Equal("gpt-6.2-sol", Assert.Single(Assert.Single(report.Machines).Providers).DefaultModel);
        Assert.Equal("high", report.Defaults["engine"]["codex"].Effort);
        // An ask admitted right after the restart is already checked.
        var refused = await Assert.ThrowsAsync<CoordinationConflictException>(() => reopened.AskAsync(
            new("after-restart", "Release.", "sample", "main", Commit, "claude", "requester", "pc", "codex", Model: "sol-9"),
            new("pc-sessions", "client", "unused", ["sample"], "pc"), now, default));
        Assert.Equal(CoordinationEngine.ModelUnsupported, refused.Message);
    }

    [Fact]
    public async Task ARejectedModelListsTheValidChoicesOverTheService() {
        var sessionsToken = new string('s', 32);
        var hostToken = new string('h', 32);
        var codex = Codex();
        await CoordinationHttpTests.WithService(new() {
            InitialPolicy = new(1, [new("synthetic-machine", 1, 1, 4, 4096, ["windows-shell"], AllowedCreateProviders: ["codex", "claude"])]),
            Principals = [
                new("sessions", "client", sessionsToken, ["sample"], "synthetic-machine"),
                new("host", "host", hostToken, ["sample"], "synthetic-machine")
            ]
        }, async (endpoint, settings, token) => {
            using var sessions = LedgerReadClient.ForCoordination(new(endpoint, sessionsToken), LedgerTestLimits.Unhurried);
            using var host = LedgerReadClient.ForCoordination(new(endpoint, hostToken), LedgerTestLimits.Unhurried);
            using var reader = new LedgerReadClient(new LedgerClientSettings { Endpoint = endpoint, ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            Assert.Empty(Assert.Single((await reader.ModelCatalogAsync(token)).Machines).Providers);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => sessions.PublishModelCatalogAsync(new(DateTimeOffset.UtcNow, [codex]), token));
            await host.PublishModelCatalogAsync(new(DateTimeOffset.UtcNow, [codex]), token);
            Assert.Equal("gpt-6.2-sol", Assert.Single(Assert.Single((await reader.ModelCatalogAsync(token)).Machines).Providers).DefaultModel);

            var ask = new CoordinationAsk("ask-sol", "Release.", "sample", "main", Commit, "codex", "requester-thread",
                "synthetic-machine", "codex", Model: "sol 6.2", Effort: "medium");
            var preview = await sessions.PreviewAskAsync(ask, token);
            Assert.Equal(("gpt-6.2-sol", "sol 6.2", "verified"), (preview.Model, preview.RequestedModel, preview.Check));
            // The preview created nothing.
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => sessions.RequestAsync("ask-sol", token));
            Assert.Equal("sol-6.2", (await sessions.AskAsync(ask, token)).Request.Helper!.Model);
            // A preview of the recorded ask, with its title, matches it.
            Assert.Equal("recorded", (await sessions.PreviewAskAsync(ask, token)).ModelSource);

            var tools = new AskTools(sessions);
            var previewError = await Assert.ThrowsAsync<McpException>(() => tools.AskPreview(machine: "synthetic-machine",
                provider: "claude", model: "opus", project: "sample", branch: "main", commit: Commit,
                sessionProvider: "claude", sessionId: "source", fallback: new("codex", "sol-6.9", "medium"), token: token));
            using var invalidModel = JsonDocument.Parse(previewError.Message);
            Assert.Equal("fallback.model", invalidModel.RootElement.GetProperty("field").GetString());
            Assert.Equal("sol-6.9", invalidModel.RootElement.GetProperty("requested").GetString());
            Assert.Equal("codex", Assert.Single(invalidModel.RootElement.GetProperty("choices").EnumerateArray()).GetProperty("provider").GetString());
            var askError = await Assert.ThrowsAsync<McpException>(() => tools.Ask("Release.", machine: "synthetic-machine",
                provider: "claude", model: "opus", project: "sample", branch: "main", commit: Commit,
                sessionProvider: "claude", sessionId: "source", fallback: new("codex", "sol-6.2", "invalid"), token: token));
            using var invalidEffort = JsonDocument.Parse(askError.Message);
            Assert.Equal("fallback.effort", invalidEffort.RootElement.GetProperty("field").GetString());
            Assert.Equal("invalid", invalidEffort.RootElement.GetProperty("requested").GetString());

            var bad = ask with { Id = "ask-bad", Model = "sol-6.9" };
            var rejected = await Assert.ThrowsAsync<CoordinationCommandRejectedException>(() => sessions.AskAsync(bad, token));
            Assert.Equal("ask-model-unsupported", rejected.ErrorCode);
            var text = await AskTools.ModelRejectionAsync(sessions, rejected.ErrorCode, "synthetic-machine", "codex",
                "sol-6.9", null, token);
            using var reply = JsonDocument.Parse(text);
            Assert.Equal("model", reply.RootElement.GetProperty("field").GetString());
            var choice = Assert.Single(reply.RootElement.GetProperty("choices").EnumerateArray());
            Assert.Contains(choice.GetProperty("models").EnumerateArray(), model => model.GetProperty("id").GetString() == "gpt-6.1-terra");
        });
    }

    public void Dispose() {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
