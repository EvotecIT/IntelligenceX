using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    // After an earlier result, timeout and access notices still retire on close.
    private const string RearmedNotice = "ci-rearmed-notice";

    private bool CiAuthorized(CoordinationWake wake) => wake.Repo is not { } repo || configuredPrincipals is null ||
        WatchAuthorized(wake.Owner, wake.MachineId, repo);

    // Take the evidence for a claim that could still come back unsent. Only the writer
    // transaction after the GitHub read can decide whether it is safe to retire.
    internal CoordinationWake[] CiCandidates() => state.Wakes.Values.Where(w =>
        w.Repo is not null && w.Pr is not null && (w.State is "waiting" or "due" || UnconfirmedCodexWake(w) && !PickupExpired(w)) &&
        CiAuthorized(w)).ToArray();

    private static bool Unsent(CoordinationWake wake) =>
        wake.State is "waiting" or "due" && wake.Delivery is null or { Stage: "held" };

    private static bool SameCiTarget(CoordinationWake wake, string owner, string machine, string provider, string session, string repo, int pr) =>
        wake.Owner == owner && wake.MachineId == machine && wake.Provider == provider && wake.MatchesSession(session) &&
        wake.Pr == pr && string.Equals(wake.Repo, repo, StringComparison.OrdinalIgnoreCase);

    // Recheck the claim and the exact due event inside the writer transaction. The host can have
    // claimed the input, or the session can have replaced it, while GitHub was being read.
    internal void ObserveCiWakes(string repo, int pr, PullRequestReadiness read, string? outcome, DateTimeOffset cutoff,
        IReadOnlyDictionary<long, string> heads, IReadOnlyDictionary<string, DateTimeOffset>? rearmed = null) {
        var closed = read.State is "merged" or "closed";
        var head = read is { State: "open", RecheckedAfterObservedHead: true, ChecksHeadSha: null }
            ? read.HeadSha : null;
        foreach (var wake in state.Wakes.Values.Where(w => Unsent(w) && w.Pr == pr && w.CreatedAtUtc <= cutoff &&
                     string.Equals(w.Repo, repo, StringComparison.OrdinalIgnoreCase) && CiAuthorized(w)).ToArray()) {
            if (wake.DueAtUtc > cutoff) continue;
            // A rearmed wait has already fired once. Only a first close is a notification.
            if (closed && (heads.ContainsKey(wake.Order) ||
                rearmed is not null && rearmed.TryGetValue(wake.Id, out var first) && wake.DueAtUtc == first)) {
                Close(wake with { Outcome = outcome }, "cancelled", "service");
                continue;
            }
            if (wake.State == "due") {
                if (head is null || !heads.TryGetValue(wake.Order, out var previous) || previous == RearmedNotice) continue;
                // A confirmed rerun can invalidate a result even when the commit did not change.
                // An unavailable or inconclusive check read leaves the existing result alone.
                if (string.Equals(previous, head, StringComparison.OrdinalIgnoreCase) &&
                    !(read.Checks == "pending" && read.PendingCheckCount > 0)) {
                    // A retry can pass without a push. Refresh the reason, never the pickup window.
                    if (outcome is not null && outcome != wake.Outcome)
                        MakeDue(wake, outcome, head);
                    continue;
                }
                // The subscription follows the PR. Keep the original deadline and wait for the new
                // head rather than discarding the only follow-up after somebody else pushes.
                state.Wakes[wake.Id] = wake with { State = "waiting", Outcome = null };
                Note(wake.Id, "wake-rearmed", "service", 0, head);
            }
            if (wake.ExpiresAtUtc <= now) ExpireCiWake(state.Wakes[wake.Id]);
            else if (outcome is not null) MakeDue(state.Wakes[wake.Id], outcome, head);
        }
    }
}
