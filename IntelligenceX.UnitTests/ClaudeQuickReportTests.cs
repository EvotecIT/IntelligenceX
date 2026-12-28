using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IntelligenceX.Telemetry.Usage;
using Xunit;

namespace IntelligenceX.UnitTests;

public sealed class ClaudeQuickReportTests {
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
            File.WriteAllText(Path.Combine(folder, "portal", "three.jsonl"), Line("a", "07:50:00.000") + Line("b", "07:59:00.000") + Line("c", "08:01:00.000") + Line("e", "09:00:00.000"));

            var result = await new UsageTelemetryQuickReportScanner().ScanAsync(new[] { new SourceRootRecord("root", "claude", UsageSourceKind.LocalLogs, folder) });

            // A day can start between 07:59 and 08:01 somewhere, so those two stay apart.
            Assert.Equal(new[] { 15L, 15L, 15L, 30L }, result.RawEvents.Select(item => item.TotalTokens!.Value).OrderBy(value => value));
            Assert.Equal(75, Assert.Single(result.Events).TotalTokens);
        } finally {
            Directory.Delete(folder, recursive: true);
        }
    }
}
