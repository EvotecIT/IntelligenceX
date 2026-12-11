using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;
using IntelligenceX.Ledger.Storage;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class CheckoutReporterCoverageTests {
    [Fact]
    public async Task RetirementUsesEveryCurrentReporterEvenWhenAnotherReporterOnTheMachineIsFresh() {
        var root = LedgerTestPaths.NewDirectory("checkout-coverage");
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        const string repo = "example/project";
        try {
            using var store = new LedgerStore(Path.Combine(root, "ledger.sqlite"), new(new()));
            await store.InitializeAsync();
            var expected = new Dictionary<string, string[]> { ["owner"] = ["first", "second"] };

            async Task<RepositoryActivity> Activity() =>
                (await store.RepositoryActivityAsync(repo, now, default, recent24h: false, details: true,
                    expectedReporters: expected)) with { ExpectedCheckoutMachines = ["owner"] };

            var old = new CheckoutObservation(repo, "/retired", "partial", false, "topic");
            await store.UpdateReporterHealthAsync(new ReporterHealth("owner", "retired", "synthetic", now, []) {
                Checkouts = new(now.AddHours(-1), ["/retired"], [old], Truncated: true)
            }, now: now);
            await store.UpdateReporterHealthAsync(new ReporterHealth("owner", "first", "synthetic", now, []) {
                Checkouts = new(now, ["/first"], [])
            }, now: now);
            await store.UpdateReporterHealthAsync(new ReporterHealth("owner", "second", "synthetic", now, []), now: now);
            var missing = await Activity();
            Assert.True(Assert.Single(missing.CheckoutScans!).Truncated);
            Assert.False(PrDeliveryHost.HasOwnershipCoverage(missing, "owner", now));

            var current = new CheckoutObservation(repo, "/second/project", "observed", true, "topic");
            await store.UpdateReporterHealthAsync(new ReporterHealth("owner", "second", "synthetic", now, []) {
                Checkouts = new(now.AddMinutes(-21), ["/second"], [current])
            }, now: now);
            var stale = await Activity();
            Assert.Equal(now.AddMinutes(-21), Assert.Single(stale.CheckoutScans!).ObservedAtUtc);
            Assert.False(PrDeliveryHost.HasOwnershipCoverage(stale, "owner", now));

            await store.UpdateReporterHealthAsync(new ReporterHealth("owner", "second", "synthetic", now, []) {
                Checkouts = new(now, ["/second"], [current])
            }, now: now);
            var complete = await Activity();
            Assert.True(PrDeliveryHost.HasOwnershipCoverage(complete, "owner", now));
            Assert.Equal(current, Assert.Single(complete.Checkouts!).Checkout);
        } finally { await LedgerTestPaths.DeleteServedDirectoryAsync(root); }
    }
}
