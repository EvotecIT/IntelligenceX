using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Contracts;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class ActionsHistoryTests {
    [Fact]
    public void DurationsPreserveUnknownsAndSeparateQueueFromExecution() {
        var now = DateTimeOffset.UtcNow;
        var job = PullRequestReadinessService.Timing(new(12, "compile", 2, "completed", "success", now, now.AddSeconds(4),
            now.AddSeconds(20), [
                new(1, "build", "completed", "success", now.AddSeconds(5), now.AddSeconds(9)),
                new(2, "skipped", "completed", "skipped", null, null),
                new(3, "clock", "completed", "success", now, now.AddSeconds(-1))
            ], 2));
        Assert.Equal(4d, job.QueueSeconds);
        Assert.Equal(16d, job.ExecutionSeconds);
        Assert.Equal(4d, job.Steps![0].Seconds);
        Assert.Null(job.Steps[1].Seconds);
        Assert.Null(job.Steps[2].Seconds);
        Assert.Equal(2, job.StepsOmitted);
        var summary = ActionsTiming.FromPage(new("org/repo", "observed", now, 1, 23, 2, 42, Jobs: [job]));
        Assert.Equal(2, summary.NextPage);
        Assert.Equal(1, summary.JobsWithPartialSteps);
        Assert.Equal(4d, Assert.Single(summary.LongestQueues).Seconds);
        Assert.Equal("build", Assert.Single(summary.SlowestSteps).Step);
        Assert.Equal(16d, Assert.Single(summary.LongestJobs).Seconds);
    }
}
