using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CodexQueueProtocolTests {
    private static readonly Guid Thread = Guid.Parse("56161893-325d-4149-b9fc-93eeee6810f8");

    [Theory]
    [InlineData("""{"data":[],"nextCursor":null}""", null)]
    [InlineData("""{"data":[{"input":"another store's wake"}],"nextCursor":null}""", "codex-background-queue-busy")]
    [InlineData("""{"data":[],"nextCursor":"incomplete"}""", "codex-background-queue-unavailable")]
    public async Task NativeQueueAdmissionDependsOnCurrentInputFromAnySender(string nativePage, string? hold) {
        using var page = JsonDocument.Parse(nativePage);
        var decision = await CodexQueueReader.WakeHoldAsync((method, parameters, _, _) => {
            Assert.Equal("thread/queue/list", method);
            Assert.Equal(Thread.ToString("D"), parameters!["threadId"]!.GetValue<string>());
            return Task.FromResult(page.RootElement);
        }, Thread, default);

        Assert.Equal(hold, decision);
    }

    [Theory]
    [InlineData("complete", 2, 3, true)]
    [InlineData("limit", 4, 100, false)]
    [InlineData("cycle", 2, null, false)]
    public async Task NativePagesProduceOnlyACountWithExplicitCompleteness(string scenario, int pages, int? pending, bool complete) {
        var calls = 0;
        var observed = await CodexQueueReader.ReadOneAsync((method, parameters, _, _) => {
            Assert.Equal("thread/queue/list", method);
            Assert.Equal(Thread.ToString("D"), parameters!["threadId"]!.GetValue<string>());
            Assert.Equal(25, parameters["limit"]!.GetValue<int>());
            Assert.Equal(calls == 0 ? null : "page-" + calls, parameters["cursor"]?.GetValue<string>());
            calls++;
            var nextCursor = scenario == "complete" && calls == 2 ? null : scenario == "cycle" ? "page-1" : "page-" + calls;
            var data = Enumerable.Repeat(new { input = "private native input", id = "private input identity" },
                scenario == "limit" ? 25 : calls);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { data, nextCursor }));
        }, Thread, default);
        Assert.Equal(pages, calls);
        Assert.Equal(pending is null ? "unavailable" : "known", observed.State);
        Assert.Equal(pending, observed.Pending);
        Assert.Equal(complete, observed.Complete);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(observed));
    }

    [Fact]
    public async Task PickupObserverReadsExactTextFromNativeQueueInputsOnly() {
        using var page = JsonDocument.Parse("""
            {"data":[
              {"id":"pending","input":[{"type":"text","text":"Question 1 from exact request","text_elements":[]}]},
              {"id":"image","input":[{"type":"image","text":"metadata only"}]},
              {"id":"malformed","input":"unstructured"}
            ],"nextCursor":null}
            """);
        var inputs = new List<string>();
        var observed = await CodexQueueReader.ReadOneAsync((_, _, _, _) => Task.FromResult(page.RootElement), Thread, default, inputs.Add);
        Assert.Equal(["Question 1 from exact request"], inputs);
        Assert.Equal(3, observed.Pending);
        Assert.DoesNotContain("exact request", JsonSerializer.Serialize(observed));
    }
}
