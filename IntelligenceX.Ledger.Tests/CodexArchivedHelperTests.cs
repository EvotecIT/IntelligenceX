using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Agents;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CodexArchivedHelperTests {
    [Theory]
    [InlineData(true, true, "notLoaded", "interrupted", true, false, true)]
    [InlineData(true, true, "notLoaded", "interrupted", true, true, false)]
    [InlineData(false, true, "notLoaded", "interrupted", true, false, false)]
    [InlineData(true, false, "notLoaded", "interrupted", true, false, false)]
    [InlineData(true, true, "active", "completed", true, false, false)]
    [InlineData(true, true, "notLoaded", "inProgress", false, false, false)]
    [InlineData(true, true, "notLoaded", "completed", false, false, false)]
    public async Task ExcludesExecutionOnlyForTheExactUnloadedArchiveWithATerminalNativeTurn(
        bool sameId, bool sameCheckout, string threadStatus, string turnStatus, bool ended, bool restored, bool expected) {
        var id = Guid.NewGuid();
        var checkout = Path.Combine(Path.GetTempPath(), "ledger-helper");
        var requests = new List<string>();
        Task<JsonElement> Request(string method, JsonObject? parameters, TimeSpan _, CancellationToken token) {
            requests.Add(method);
            Assert.NotNull(parameters);
            if (method == "thread/list") {
                Assert.True(parameters["archived"]!.GetValue<bool>());
                Assert.Equal(id.ToString("D"), parameters["includedThreadIds"]![0]!.GetValue<string>());
                return Task.FromResult(JsonSerializer.SerializeToElement(new {
                    data = restored && requests.Count > 1 ? [] : new[] { new {
                        id = sameId ? id : Guid.NewGuid(), cwd = sameCheckout ? checkout : checkout + "-other",
                        status = new { type = threadStatus }
                    } },
                    nextCursor = (string?)null
                }));
            }

            Assert.Equal("thread/turns/list", method);
            Assert.Equal(id.ToString("D"), parameters["threadId"]!.GetValue<string>());
            Assert.Equal(1, parameters["limit"]!.GetValue<int>());
            Assert.Equal("desc", parameters["sortDirection"]!.GetValue<string>());
            Assert.Equal("notLoaded", parameters["itemsView"]!.GetValue<string>());
            return Task.FromResult(JsonSerializer.SerializeToElement(new {
                data = new[] { new { id = Guid.NewGuid(), status = turnStatus, completedAt = ended ? 1796632937L : (long?)null } }
            }));
        }

        Assert.Equal(expected, await CodexRunner.ArchivedHelperEndedAsync(Request, id, checkout, default));
        var matches = sameId && sameCheckout && threadStatus == "notLoaded";
        Assert.Equal(matches ? ended ? ["thread/list", "thread/turns/list", "thread/list"] : ["thread/list", "thread/turns/list"]
            : new[] { "thread/list" }, requests);
    }

    [Fact]
    public async Task RestoreDuringLastTurnReadKeepsTheWorkspace() {
        var id = Guid.NewGuid();
        var checkout = Path.GetTempPath();
        var turns = 0;
        Task<JsonElement> Request(string method, JsonObject? _, TimeSpan __, CancellationToken ___) {
            if (method == "thread/list") {
                var match = new { id, cwd = checkout, status = new { type = "notLoaded" } };
                return Task.FromResult(JsonSerializer.SerializeToElement(new {
                    data = turns == 2 ? [] : new[] { match }, nextCursor = (string?)null
                }));
            }
            turns++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new {
                data = new[] { new { id = "accepted", status = "completed", completedAt = 123 } }
            }));
        }
        Assert.False(await CodexRunner.ArchivedHelperEndedAsync(Request, id, checkout, default, "accepted"));
        Assert.Equal(2, turns);
    }

    [Fact]
    public async Task ReopenedAndRearchivedHelperCannotReleaseAnEarlierTurnsWorkspace() {
        var id = Guid.NewGuid();
        var checkout = Path.GetTempPath();
        var first = true;
        string LatestTurn() {
            if (!first) return "new";
            first = false;
            return "old";
        }
        Task<JsonElement> Request(string method, JsonObject? _, TimeSpan __, CancellationToken ___) =>
            Task.FromResult(method == "thread/list"
                ? JsonSerializer.SerializeToElement(new {
                    data = new[] { new { id, cwd = checkout, status = new { type = "notLoaded" } } },
                    nextCursor = (string?)null
                })
                : JsonSerializer.SerializeToElement(new { data = new[] { new { id = LatestTurn(), status = "completed", completedAt = 123 } } }));
        Assert.False(await CodexRunner.ArchivedHelperEndedAsync(Request, id, checkout, default, "old"));
        Assert.True(await CodexRunner.ArchivedHelperEndedAsync(Request, id, checkout, default, "new"));
    }

    [Fact]
    public async Task MissingArchiveResultIsReportedAsUnavailable() {
        await Assert.ThrowsAsync<InvalidDataException>(() => CodexRunner.ArchivedHelperEndedAsync(
            (_, _, _, _) => Task.FromResult(default(JsonElement)), Guid.NewGuid(), Path.GetTempPath(), default));
    }

    [Fact]
    public async Task NullTurnResultDoesNotConfirmTheHelperEnded() {
        var id = Guid.NewGuid();
        var checkout = Path.GetTempPath();
        Task<JsonElement> Request(string method, JsonObject? _, TimeSpan __, CancellationToken ___) =>
            Task.FromResult(method == "thread/list"
                ? JsonSerializer.SerializeToElement(new {
                    data = new[] { new { id, cwd = checkout, status = new { type = "notLoaded" } } },
                    nextCursor = (string?)null
                })
                : JsonSerializer.SerializeToElement<object?>(null));

        Assert.False(await CodexRunner.ArchivedHelperEndedAsync(Request, id, checkout, default));
    }
}
