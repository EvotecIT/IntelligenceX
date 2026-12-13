using IntelligenceX.Telemetry.GitHub;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Reads a repository as the GitHub App where its installation covers it, and as the user where it doesn't (it isn't
/// installed there, or lacks a permission that only private repositories need). Which repositories the App can't see is remembered
/// for a while, so those reads don't ask twice each time.</summary>
internal sealed class GitHubReadRoute(Func<DateTimeOffset>? clock = null) {
    internal static readonly TimeSpan RetryApp = TimeSpan.FromHours(1);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, DateTimeOffset> _userUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><paramref name="user"/> is null when there is no App, or no user token beside it.</summary>
    internal async Task<T> ReadAsync<T>(string repository, Func<GitHubDashboardService> primary, Func<GitHubDashboardService>? user,
        Func<GitHubDashboardService, Task<T>> read) {
        if (user is not null && PrefersUser(repository)) {
            try {
                using var remembered = user();
                return await read(remembered).ConfigureAwait(false);
            } catch (GitHubRepositoryAccessException) {
                // The user lost access meanwhile; the App may have gained it.
                lock (_userUntil) _userUntil.Remove(repository);
                user = null;
            }
        }
        try {
            using var github = primary();
            return await read(github).ConfigureAwait(false);
        } catch (GitHubRepositoryAccessException) when (user is not null) {
            using var fallback = user();
            var value = await read(fallback).ConfigureAwait(false);
            lock (_userUntil) _userUntil[repository] = _clock() + RetryApp;
            return value;
        }
    }

    private bool PrefersUser(string repository) {
        lock (_userUntil) {
            if (!_userUntil.TryGetValue(repository, out var until)) return false;
            if (_clock() < until) return true;
            _userUntil.Remove(repository);
            return false;
        }
    }
}
