using IntelligenceX.Desktop.Model;
using IntelligenceX.Telemetry.Limits;

namespace IntelligenceX.Desktop.Sources;

/// <summary>Limits asked from the providers with the sign-ins already on this PC. Off until the person turns it on.</summary>
internal sealed class ProviderLimitsSource(ProviderLimitSnapshotService service, IReadOnlyList<string> providers)
    : PolledSource(ProviderLimitSnapshotService.MaximumRecommendedReadingAge) {
    protected override async Task<DeskPart> ReadAsync(CancellationToken token) {
        var snapshots = await service.FetchAsync(providers, token).ConfigureAwait(false);
        return Read(snapshots.Values.ToArray());
    }

    private readonly Dictionary<string, LimitItem[]> _known = [];
    private readonly HashSet<string> _read = [];

    /// <summary>
    /// A provider that can't be read reports nothing at all. One that was read before stays in the list and is named; one that never was,
    /// such as a provider without a sign-in on this PC, stays out.
    /// </summary>
    internal DeskPart Read(IReadOnlyCollection<ProviderLimitSnapshot> snapshots) {
        var limits = new List<LimitItem>();
        var failed = new List<string>();
        foreach (var snapshot in snapshots) {
            var read = Project(snapshot).ToArray();
            if (read.Length > 0) _known[snapshot.ProviderId] = read;
            else if (_known.TryGetValue(snapshot.ProviderId, out var known)) read = known.Select(Readings.Missing).ToArray();
            _read.UnionWith(read.Where(HasNumber).Select(limit => limit.Key));
            if (read.Any(limit => !HasNumber(limit) && _read.Contains(limit.Key))) {
                failed.Add(Providers.Name(snapshot.ProviderId));
                DeskLog.Write("Limits not read from " + snapshot.ProviderId + ": " + snapshot.DetailMessage);
            }
            limits.AddRange(read);
        }
        return new() { Limits = limits, Resets = Resets(snapshots, DateTimeOffset.UtcNow).ToArray(), Problem = failed.Count == 0 ? null : string.Join(" and ", failed) + " didn't share limits this time. The last known ones are shown for an hour." };
    }

    private static bool HasNumber(LimitItem limit) => limit.UsedPercent is not null || limit.Others.Any(window => window.UsedPercent is not null);

    /// <summary>Saved resets of the accounts that have any. Some lists leave out a reset the count includes.</summary>
    internal static IEnumerable<ResetItem> Resets(IEnumerable<ProviderLimitSnapshot> snapshots, DateTimeOffset now) {
        foreach (var snapshot in snapshots) {
            foreach (var account in snapshot.Accounts) {
                if (account.ResetCredits is not { } saved) continue;
                var open = saved.Credits.Where(credit => credit.RedeemedAt is null && credit.RedeemStartedAt is null && !(credit.ExpiresAt <= now)).ToArray();
                var count = saved.AvailableCount ?? open.Length;
                if (count <= 0) continue;
                yield return new(Label(snapshot, account), count) {
                    ExpiresAtUtc = open.Min(credit => credit.ExpiresAt),
                    Note = account.Windows.Any(window => window.UsedPercent >= 90) ? "The limit is nearly used up, so one may help now."
                        : saved.ApplicableAvailableCount is 0 ? "None applies to the current limits." : null
                };
            }
        }
    }

    private static string Label(ProviderLimitSnapshot snapshot, ProviderLimitAccountSnapshot account) => Providers.Name(snapshot.ProviderId) is var name &&
        snapshot.Accounts.Count > 1 && account.PlanLabel is { Length: > 0 } plan ? name + " · " + plan : name;

    internal static IEnumerable<LimitItem> Project(ProviderLimitSnapshot snapshot) {
        var name = Providers.Name(snapshot.ProviderId);
        if (snapshot.Accounts.Count == 0) {
            if (Limit(snapshot.ProviderId, name, snapshot.Windows) is { } only) yield return only;
            yield break;
        }
        foreach (var account in snapshot.Accounts) {
            var label = Label(snapshot, account);
            // An account that stopped answering stays visible as "no reading" rather than disappearing.
            yield return Limit(snapshot.ProviderId + ":" + account.AccountId, label, account.Windows)
                ?? new LimitItem(snapshot.ProviderId + ":" + account.AccountId, label, null);
        }
    }

    private static LimitItem? Limit(string key, string name, IReadOnlyList<ProviderLimitWindow> windows) {
        LimitItem[] all = [.. windows.OrderByDescending(window => window.UsedPercent ?? -1).Select(window => new LimitItem(key, name, window.UsedPercent) { Window = window.WindowDuration, ResetsAtUtc = window.ResetsAt })];
        return all.Length == 0 ? null : all[0] with { Others = all[1..] };
    }

    protected override string Explain(Exception error) => "Limits couldn't be read. They show what was last known.";
}
