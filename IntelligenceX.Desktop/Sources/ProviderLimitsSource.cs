using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Limits;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Limits asked from the providers with the sign-ins already on this PC. Off until the person turns it on.</summary>
internal sealed class ProviderLimitsSource(ProviderLimitSnapshotService service, IReadOnlyList<string> providers)
    : PolledSource(ProviderLimitSnapshotService.MaximumRecommendedReadingAge) {
    protected override async Task<DeskPart> ReadAsync(CancellationToken token) {
        var snapshots = await service.FetchAsync(providers, token).ConfigureAwait(false);
        return new() { Limits = snapshots.Values.SelectMany(Project).ToArray() };
    }

    internal static IEnumerable<LimitItem> Project(ProviderLimitSnapshot snapshot) {
        var name = Providers.Name(snapshot.ProviderId);
        if (snapshot.Accounts.Count == 0) {
            if (Tightest(snapshot.ProviderId, name, snapshot.Windows) is { } only) yield return only;
            yield break;
        }
        foreach (var account in snapshot.Accounts) {
            var label = snapshot.Accounts.Count > 1 && account.PlanLabel is { Length: > 0 } plan ? name + " · " + plan : name;
            // An account that stopped answering stays visible as "no reading" rather than disappearing.
            yield return Tightest(snapshot.ProviderId + ":" + account.AccountId, label, account.Windows)
                ?? new LimitItem(snapshot.ProviderId + ":" + account.AccountId, label, null);
        }
    }

    private static LimitItem? Tightest(string key, string name, IReadOnlyList<ProviderLimitWindow> windows) =>
        windows.MaxBy(window => window.UsedPercent ?? -1) is not { } window ? null
            : new(key, name, window.UsedPercent) { Window = window.WindowDuration, ResetsAtUtc = window.ResetsAt };

    protected override string Explain(Exception error) => "Limits couldn't be read. They show what was last known.";
}
