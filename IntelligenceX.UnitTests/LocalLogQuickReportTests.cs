using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IntelligenceX.Telemetry.Usage;
using Xunit;

namespace IntelligenceX.UnitTests;

public sealed class LocalLogQuickReportTests {
    [Fact]
    public async Task SessionsOfOneDay_AddUp_AndKeepTheirTimes() {
        var folder = Directory.CreateTempSubdirectory("ix-claude-").FullName;
        try {
            static string Line(string id, string time) =>
                "{\"type\":\"assistant\",\"timestamp\":\"2026-12-22T" + time + "Z\",\"message\":{\"id\":\"" + id + "\",\"model\":\"claude-test\",\"usage\":{\"input_tokens\":10,\"output_tokens\":5}}}\n";
            Directory.CreateDirectory(Path.Combine(folder, "portal"));
            File.WriteAllText(Path.Combine(folder, "portal", "one.jsonl"), Line("a", "07:50:00.000") + Line("b", "07:59:00.000") + Line("c", "08:01:00.000"));
            File.WriteAllText(Path.Combine(folder, "portal", "two.jsonl"), Line("d", "07:55:00.000"));
            // A session continued in a new file starts with a copy of its history.
            File.WriteAllText(Path.Combine(folder, "portal", "three.jsonl"), Line("a", "07:50:00.000") + Line("b", "07:59:00.000") + Line("c", "08:01:00.000") + Line("e", "08:02:00.000"));

            var options = new UsageTelemetryQuickReportOptions { RawArtifactStore = new InMemoryRawArtifactStore() };
            // The second read takes the files from the cache and has to come to the same result.
            for (var read = 0; read < 2; read++) {
                var result = await new UsageTelemetryQuickReportScanner().ScanAsync(new[] { new SourceRootRecord("root", "claude", UsageSourceKind.LocalLogs, folder) }, options);

                Assert.Equal(read * 3, result.ArtifactsReused);
                // A day can start at 08:00 somewhere, so what came before and after stays apart.
                Assert.Equal(new[] { (7, 45L), (8, 30L) }, result.RawEvents.GroupBy(item => item.TimestampUtc.Hour).Select(hour => (hour.Key, hour.Sum(item => item.TotalTokens!.Value))).OrderBy(hour => hour.Key));
                Assert.Equal(75, Assert.Single(result.Events).TotalTokens);
            }
        } finally {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task CopiedLmStudioChat_CountsOnce() {
        var folder = Directory.CreateTempSubdirectory("ix-lmstudio-").FullName;
        try {
            static string Step(string id) => "{\"stepIdentifier\":\"" + id + "\",\"genInfo\":{\"identifier\":\"test\",\"stats\":{\"promptTokensCount\":10,\"predictedTokensCount\":5,\"totalTokensCount\":15}}}";
            static string Chat(params string[] steps) =>
                "{\"messages\":[{\"currentlySelected\":0,\"versions\":[{\"role\":\"assistant\",\"steps\":[" + string.Join(",", steps) + "]}]}]}";
            var chats = Directory.CreateDirectory(Path.Combine(folder, "conversations")).FullName;
            File.WriteAllText(Path.Combine(chats, "one.conversation.json"), Chat(Step("1772608817846-0.1")));
            File.WriteAllText(Path.Combine(chats, "two.conversation.json"), Chat(Step("1772608817846-0.1"), Step("1772608818000-0.2")));

            var result = await new UsageTelemetryQuickReportScanner().ScanAsync(new[] { new SourceRootRecord("root", "lmstudio", UsageSourceKind.LocalLogs, folder) });

            Assert.Equal(30, result.RawEvents.Sum(item => item.TotalTokens!.Value));
        } finally {
            Directory.Delete(folder, recursive: true);
        }
    }
}
