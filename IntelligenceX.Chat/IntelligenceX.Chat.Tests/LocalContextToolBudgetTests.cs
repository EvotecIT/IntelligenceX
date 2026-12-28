using System;
using System.Collections.Generic;
using System.Linq;
using IntelligenceX.Chat.Service;
using IntelligenceX.Json;
using IntelligenceX.OpenAI;
using IntelligenceX.OpenAI.AppServer.Models;
using IntelligenceX.OpenAI.Chat;
using IntelligenceX.Tools;
using Xunit;

namespace IntelligenceX.Chat.Tests;

/// <summary>A model on this PC reads far less at once than the tool descriptions of all packs take.</summary>
public sealed class LocalContextToolBudgetTests {
    private const string LocalServer = "http://127.0.0.1:1234/v1";

    [Theory]
    [InlineData("Which mail servers does example.com have?")]
    [InlineData("Jakie serwery pocztowe ma example.com?")]
    [InlineData("example.com のメールサーバーは？")]
    [InlineData("ما هي خوادم البريد لنطاق example.com؟")]
    public void OpeningAllToolsKeepsALocalModelWithinItsContext(string question) {
        var tools = Tools(216);
        var session = Session(OpenAITransportKind.CompatibleHttp, LocalServer);

        var opened = session.ExpandToFullToolAvailabilityForPromptExposureForTesting(tools, question, out var options);

        Assert.NotEmpty(opened);
        Assert.True(opened.Count < tools.Count);
        // A quarter of the 8,192 tokens a local server loads by default.
        Assert.InRange(opened.Sum(Size), 1, 8_192 * 3 / 4);
        Assert.Equal(opened, options.Tools);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "https://models.example.com/v1")]
    public void HostedModelsStillGetEveryTool(bool compatible, string? address) {
        var tools = Tools(216);
        var session = Session(compatible ? OpenAITransportKind.CompatibleHttp : OpenAITransportKind.Native, address);

        Assert.Equal(tools.Count, session.ExpandToFullToolAvailabilityForPromptExposureForTesting(tools, "example.com", out _).Count);
    }

    [Fact]
    public void AFewSmallToolsAreLeftAlone() {
        var tools = Tools(5);

        Assert.Equal(5, Session(OpenAITransportKind.CompatibleHttp, LocalServer).ExpandToFullToolAvailabilityForPromptExposureForTesting(tools, "example.com", out _).Count);
    }

    [Fact]
    public void TheModelPicksFromTheNamesOfAllToolsAndTheyFit() {
        var tools = Tools(216);

        var prompt = Session(OpenAITransportKind.CompatibleHttp, LocalServer).BuildToolNamesPlannerPrompt("example.com のメールサーバーは？", tools, 6, model: null);

        Assert.All(tools, tool => Assert.Contains(tool.Name, prompt, StringComparison.Ordinal));
        Assert.Contains("example.com のメールサーバーは？", prompt, StringComparison.Ordinal);
        Assert.InRange(prompt.Length, 1, 8_192 * 3 * 6 / 10);
    }

    [Theory]
    [InlineData("Which mail servers does example.com have?", false)]
    [InlineData("Jakie serwery pocztowe ma example.com?", false)]
    [InlineData("example.com のメールサーバーは？", false)]
    [InlineData("run pack3_check_12", true)]
    [InlineData("uruchom pack3_check_12", true)]
    [InlineData("pack3_check_12 を実行", true)]
    public void OnlyANamedToolNarrowsAQuestionToOnePack(string question, bool narrows) =>
        Assert.Equal(narrows, ChatServiceSession.NamesATool(question, Tools(60)));

    [Theory]
    [InlineData(8_192, true)]
    [InlineData(65_536, false)]
    public void ASmallContextGetsTheShortInstructions(long loaded, bool compact) {
        var session = Session(OpenAITransportKind.CompatibleHttp, LocalServer);
        session.SetModelsForTesting(new ModelInfo("local", "local", "local", string.Empty, [], null, false, new JsonObject(), null, maxContextLength: 262_144, loadedContextLength: loaded));

        var instructions = session.BuildTurnInstructionsWithRuntimeIdentityForTesting("local", "The full instructions.");

        Assert.Equal(!compact, instructions!.Contains("The full instructions.", StringComparison.Ordinal));
        Assert.Contains("active model: local", instructions, StringComparison.Ordinal);
        if (compact) Assert.InRange(instructions.Length, 200, 4_000);
    }

    /// <summary>The model doesn't get tools that wait for an approval, so it has to know their names to propose one.</summary>
    [Fact]
    public void TheInstructionsNameToolsThatWaitForAnApproval() {
        var session = Session(OpenAITransportKind.CompatibleHttp, LocalServer);

        Assert.Contains("ad_reset, ad_unlock", session.BuildTurnInstructionsWithRuntimeIdentityForTesting("local", null, ["ad_reset", "ad_unlock"]), StringComparison.Ordinal);
        Assert.DoesNotContain("off until the user confirms", session.BuildTurnInstructionsWithRuntimeIdentityForTesting("local"), StringComparison.Ordinal);
    }

    private static int Size(ToolDefinition tool) => tool.Name.Length + (tool.GetDescriptionWithTags()?.Length ?? 0) + JsonLite.Serialize(JsonValue.From(tool.Parameters!)).Length;

    private static ChatServiceSession Session(OpenAITransportKind transport, string? address) {
        var options = ChatServiceTestSessionFactory.CreateIsolatedOptions();
        options.OpenAITransport = transport;
        options.OpenAIBaseUrl = address;
        return new ChatServiceSession(options, System.IO.Stream.Null);
    }

    private static List<ToolDefinition> Tools(int count) => Enumerable.Range(0, count)
        .Select(static index => new ToolDefinition($"pack{index % 9}_check_{index}", $"Reads record {index}. " + new string('x', 300), Schema(index), routing: new ToolRoutingContract {
            IsRoutingAware = true, RoutingSource = ToolRoutingTaxonomy.SourceExplicit, PackId = $"pack{index % 9}", Role = ToolRoutingTaxonomy.RoleOperational
        }))
        .ToList();

    private static JsonObject Schema(int index) => new JsonObject()
        .Add("type", "object")
        .Add("properties", new JsonObject().Add($"field_{index}", new JsonObject().Add("type", "string").Add("description", new string('y', 500))));
}
