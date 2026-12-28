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

    /// <summary>Saved resets of the accounts that say how many they have. Some lists leave out a reset the count includes.</summary>
    internal static IEnumerable<ResetItem> Resets(IEnumerable<ProviderLimitSnapshot> snapshots, DateTimeOffset now) {
        foreach (var snapshot in snapshots) {
            foreach (var (account, key, label) in Accounts(snapshot)) {
                if (account.ResetCredits is not { } saved) continue;
                var open = saved.Credits.Where(credit => credit.RedeemedAt is null && credit.RedeemStartedAt is null && !(credit.ExpiresAt <= now)).ToArray();
                var count = saved.AvailableCount ?? open.Length;
                yield return new(key, label, count) {
                    Expires = open.Select(credit => credit.ExpiresAt).OfType<DateTimeOffset>().Take((int)Math.Clamp(count, 0, open.Length)).ToArray(),
                    Note = account.Windows.Any(window => window.UsedPercent >= 90) ? "The limit is nearly used up, so one may help now."
                        : saved.ApplicableAvailableCount is 0 ? "None applies to the current limits." : null
                };
            }
        }
    }

    /// <summary>Each account with a key that stays its own and a name that no other account of the provider has: by plan
    /// where that tells them apart, otherwise by who signed in.</summary>
    private static IEnumerable<(ProviderLimitAccountSnapshot Account, string Key, string Label)> Accounts(ProviderLimitSnapshot snapshot) {
        var (name, all) = (Providers.Name(snapshot.ProviderId), snapshot.Accounts);
        Func<ProviderLimitAccountSnapshot, string?>[] ways = [account => account.PlanLabel, account => account.AccountLabel?.Split('@')[0], account => account.AccountLabel];
        var way = ways.FirstOrDefault(way => all.All(account => way(account) is { Length: > 0 }) && all.Select(way).Distinct(StringComparer.OrdinalIgnoreCase).Count() == all.Count);
        return all.Select((account, index) => (account, snapshot.ProviderId + ":" + (account.AccountId ?? account.AccountLabel ?? "login " + (index + 1)),
            all.Count == 1 ? name : name + " · " + (way?.Invoke(account) ?? "account " + (index + 1))));
    }

    internal static IEnumerable<LimitItem> Project(ProviderLimitSnapshot snapshot) {
        var name = Providers.Name(snapshot.ProviderId);
        if (snapshot.Accounts.Count == 0) {
            if (Limit(snapshot.ProviderId, name, snapshot.Windows) is { } only) yield return only;
            yield break;
        }
        foreach (var (account, key, label) in Accounts(snapshot)) {
            // An account that stopped answering stays visible as "no reading" rather than disappearing.
            yield return Limit(key, label, account.Windows) ?? new LimitItem(key, label, null);
        }
    }

    private static LimitItem? Limit(string key, string name, IReadOnlyList<ProviderLimitWindow> windows) {
        LimitItem[] all = [.. windows.OrderByDescending(window => window.UsedPercent ?? -1).Select(window => new LimitItem(key, name, window.UsedPercent) {
            Window = window.WindowDuration, ResetsAtUtc = window.ResetsAt,
            // "Week" says too little beside a week for one model.
            WindowName = window.WindowDuration is null || windows.Count(other => other.WindowDuration == window.WindowDuration) > 1 ? window.Label : null
        })];
        return all.Length == 0 ? null : all[0] with { Others = all[1..] };
    }

    protected override string Explain(Exception error) => "Limits couldn't be read. They show what was last known.";
}
