using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

internal static class WatchedReviewSource {
    internal const string Capability = "pr-watch-review-v1";
    private const string Prefix = "review-base-";

    internal static string Reference(string @base) => Prefix + @base;
    internal static bool UsesBaseReference(WorkCheckpoint checkpoint) => checkpoint.NextActionRef.StartsWith(Prefix, StringComparison.Ordinal);

    internal static string? BaseCommit(CoordinationRequest request) =>
        request is { ReadOnly: true, Checkpoint.PullRequest: not null } &&
        UsesBaseReference(request.Checkpoint) &&
        request.Checkpoint.NextActionRef[Prefix.Length..] is { Length: 40 } commit && commit.All(Uri.IsHexDigit) ? commit : null;
}
