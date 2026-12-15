using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

internal sealed record PrWatchEntry(CoordinationPrWatchRequest Request, string Owner, string Machine, CoordinationPrWatch View,
    PrWatchObservation? Previous = null, DateTimeOffset? ClosedAtUtc = null, PrWatchNotice[]? Pending = null,
    string? OwnerNotificationId = null, string? MergeReviewRef = null, PrWatchObservation? PendingBaseline = null);

internal sealed record PrWatchObservation(DateTimeOffset CheckedAtUtc, string Head, string Base, bool Ready, bool Conflicting,
    string[] UnresolvedThreads, string State, string[]? Versions = null, string? Failure = null, bool ChangesRequested = false,
    string[]? Holding = null);

internal sealed record PrWatchNotice(PrWatchObservation Observation, string[] Events, PullRequestOwner? BaseOwner);

public sealed partial class CoordinationEngine {
    private static readonly string[] PrWatchEvents = ["ready", "conflicting", "review-thread", "base-changed", "closed", "checks-failing"];
    private static readonly string[] NotifyEvents = ["ready", "conflicting", "review-thread", "base-changed", "closed"];
    /// <summary>A merge watch merges by itself, so it wakes its owner only for what needs the owner.</summary>
    private static readonly string[] MergeEvents = ["checks-failing", "conflicting", "review-thread", "closed"];

    internal CoordinationPrWatch WatchPullRequest(CoordinationPrWatchRequest request, CoordinationPrincipal caller) {
        // A client may ask for a merge only where the writer is configured to merge; the endpoint checks that.
        Require((request?.NotifyOwnerOnBaseChange == true ? caller.Role == "operator" :
                request?.Action == "merge" ? caller.Role is "operator" or "client" : caller.Role == "client") &&
            Id(caller.MachineId) && caller.RequesterId is null, "pr-watch-role-denied");
        Require(request is not null && Id(request.Id) && request.Id.Length <= 100 && request.Id is not ("." or ".." or "review") &&
            ProjectId(request.Project) && request.Repo is not null && RepoName.IsMatch(request.Repo) && request.Number > 0 &&
            (request.Action == "merge" ? CommitSha(request.ExpectedHead) : request.Action is "notify" or "review" or "attention" or "observe" && request.ExpectedHead is null) &&
            (request.Action is not ("observe" or "attention") || request.Events is null && !request.NotifyOwnerOnBaseChange) &&
            (!request.NotifyOwnerOnBaseChange || request.Action != "review") &&
            request.SessionProvider is "codex" or "claude" && Id(request.SessionId) &&
            (request.SessionAddress is null || request.SessionAddress.Length is > 0 and <= 300 && !request.SessionAddress.Any(char.IsControl)) &&
            (request.Events is null || request.Events is { Length: > 0 } && request.Events.Length <= PrWatchEvents.Length && request.Events.All(PrWatchEvents.Contains)), "invalid-pr-watch");
        Require(caller.Role == "operator" || caller.AllowsProject(request.Project), "project-not-authorized");
        request = request with {
            Repo = request.Repo.ToLowerInvariant(),
            ExpectedHead = request.ExpectedHead?.ToLowerInvariant(),
            SessionId = CoordinationSessions.Native(request.SessionProvider, request.SessionId),
            Events = request.Action == "observe" ? [] : request.Action == "attention" ?
                ["checks-failing", "conflicting", "review-thread", "changes-requested"] : (request.Events ?? (state.PrWatches.TryGetValue(request.Id, out var stored) ? stored.Request.Events : null) ??
                    (request.Action == "merge" ? MergeEvents : NotifyEvents)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
        };
        if (state.PrWatches.TryGetValue(request.Id, out var existing)) {
            var sameProject = caller.ProjectKey(existing.Request.Project) == caller.ProjectKey(request.Project) ||
                request.Project == request.Repo && caller.HasExplicitRepositoryMapping(request.Repo, existing.Request.Project);
            Require(existing.Owner == caller.Id && existing.Machine == caller.MachineId && sameProject &&
                Same(existing.Request with { Project = request.Project,
                    SessionId = CoordinationSessions.Native(existing.Request.SessionProvider, existing.Request.SessionId) }, request),
                "pr-watch-id-conflict");
            return existing.View;
        }
        // A session's new merge request for a pull request replaces its older ones. Those wait for a head that is gone, so
        // all they could still do is wake the session. One already sending its merge is left to finish.
        if (request.Action == "merge")
            foreach (var older in state.PrWatches.Values.Where(entry => entry.Owner == caller.Id && entry.View.State == "watching" &&
                entry.Request.Action == "merge" && entry.View.Merge?.State is not ("sending" or "uncertain") &&
                entry.View.Number == request.Number && entry.View.Repo.Equals(request.Repo, StringComparison.OrdinalIgnoreCase) &&
                entry.Request.SessionProvider == request.SessionProvider &&
                CoordinationWake.SameSession(request.SessionProvider, entry.Request.SessionId, request.SessionId) &&
                (caller.Role == "operator" || caller.AllowsProject(entry.Request.Project))).ToArray())
                PullRequestWatchStatus(older.View.Id, caller, cancel: true);
        var watching = state.PrWatches.Values.Where(entry => entry.Owner == caller.Id && entry.View.State == "watching").ToArray();
        Require(watching.Length < MaximumClientWakes && watching.Count(entry =>
            entry.Request.SessionProvider == request.SessionProvider &&
            CoordinationWake.SameSession(request.SessionProvider, entry.Request.SessionId, request.SessionId)) <
            state.Policy.Ask.MaximumWakes, "pr-watch-limit-reached");
        var view = new CoordinationPrWatch(request.Id, request.Repo, request.Number, "watching", now, request.Events) {
            Action = request.Action, Merge = request.ExpectedHead is { } head ? new("waiting", head) : null
        };
        state.PrWatches.Add(request.Id, new(request, caller.Id, caller.MachineId!, view));
        Note(request.Id, "pr-watch-created", caller.Id, 0);
        return view;
    }

    internal CoordinationPrWatch PullRequestWatchStatus(string id, CoordinationPrincipal caller, bool cancel = false) {
        Require(state.PrWatches.TryGetValue(id, out var entry) &&
            (caller.Role == "operator" || entry.Owner == caller.Id && caller.AllowsProject(entry.Request.Project)), "pr-watch-not-found");
        if (!cancel || entry.View.State == "cancelled")
            return entry.View.Review is { } review ? entry.View with { Review = ReviewOutcome(review) } : entry.View;
        Require(entry.View.Merge?.State != "sending", "pr-merge-already-started");
        if (entry.View.NotificationId is { } notificationId && state.Wakes.TryGetValue(notificationId, out var notification) &&
            notification.State == "due" && notification.Delivery is null or { Stage: "held" })
            Close(notification, "cancelled", caller.Id);
        if (state.Wakes.TryGetValue(UnreadableNotice(id), out var unreadable) && unreadable.State == "due" && unreadable.Delivery is null or { Stage: "held" })
            Close(unreadable!, "cancelled", caller.Id);
        if (entry.OwnerNotificationId is { } copyId && state.ThreadMessages.TryGetValue(copyId, out var copy) &&
            copy.State == "due" && copy.Delivery is null or { Stage: "held" })
            Close(copy, "cancelled", caller.Id);
        var view = entry.View with { State = "cancelled" };
        state.PrWatches[id] = entry with { View = view, ClosedAtUtc = now, Pending = null };
        Note(id, "pr-watch-cancelled", caller.Id, 0);
        return view;
    }

    internal (string Repo, int Pr)[] WatchedPullRequestTransitions() {
        var retain = TimeSpan.FromDays(state.Policy.RetainFinishedDays);
        // Keep merge registrations as tombstones. A retry of an old authorization cannot rearm it after retention.
        foreach (var id in state.PrWatches.Where(pair => pair.Value.Request.Action != "merge" &&
            pair.Value.ClosedAtUtc is { } at && now - at > retain).Select(pair => pair.Key).ToArray())
            state.PrWatches.Remove(id);
        foreach (var work in state.Work.Values.Where(work => state.PrReviews.ContainsKey(work.Request.Id)))
            state.PrReviews[work.Request.Id] = ReviewOutcome(state.PrReviews[work.Request.Id]);
        foreach (var entry in state.PrWatches.Values.Where(entry => entry.Request.Action != "attention" && entry.Pending is { Length: > 0 }).ToArray())
            DispatchPrNotice(entry);
        return state.PrWatches.Values.Where(entry => entry.View.State == "watching")
            .Select(entry => (entry.View.Repo, entry.View.Number)).Distinct().ToArray();
    }

    private static string UnreadableNotice(string watch) => "pr-unreadable-" + LedgerScope.Id(watch)[..32];

    internal bool HasPullRequestWatch(string id) => state.PrWatches.ContainsKey(id);

    /// <summary>Tells each session once that its watch sees nothing. The watch stays, and carries on when access is back.</summary>
    internal int PullRequestNotReadable(string repo, int number, string outcome) {
        var told = 0;
        foreach (var entry in state.PrWatches.Values.Where(entry => entry.View.State == "watching" && entry.Request.Action != "observe" &&
            entry.View.Number == number && entry.View.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)).ToArray()) {
            var id = UnreadableNotice(entry.View.Id);
            var pr = entry.Request;
            if (state.Wakes.ContainsKey(id) || !WithinWakeLimit(entry.Owner, pr.SessionProvider, pr.SessionId)) continue;
            state.Wakes.Add(id, new(id, entry.Owner, entry.Machine, pr.SessionProvider, pr.SessionId, pr.SessionAddress,
                "Pull request watch " + entry.View.Id + " reports nothing until the Ledger can read the repository again.",
                null, null, now, now, now.AddHours(state.Policy.Ask.WakeExpiryHours), "due", outcome, Order: state.Sequence + 1));
            Note(id, "wake-due", entry.Owner, 0);
            told++;
        }
        return told;
    }

    internal bool NeedsBaseOwner(PullRequestReadiness read) => read.State == "open" && read.BaseSha is { } next &&
        state.PrWatches.Values.Any(entry => entry.Request.NotifyOwnerOnBaseChange && entry.View.State == "watching" &&
            entry.View.Number == read.Pr && entry.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase) &&
            entry.View.Events.Contains("base-changed") && entry.Previous is { } previous && previous.Base != next);

    internal int ObservePullRequest(PullRequestReadiness read, DateTimeOffset startedAtUtc, PullRequestOwner? baseOwner = null) {
        if (!CommitSha(read.HeadSha) || !CommitSha(read.BaseSha) ||
            !read.RecheckedAfterObservedHead || read.Reasons.Contains("base-changed-during-read") ||
            read.UnresolvedThreadIds.Length != read.UnresolvedThreads || read.State is not ("open" or "closed" or "merged")) return 0;
        var head = read.HeadSha!;
        var @base = read.BaseSha!;
        var ready = WatchReady(read);
        var conflicting = read.State == "open" && (read.Mergeable == "conflicting" || read.MergeState == "dirty");
        var next = new PrWatchObservation(read.CheckedAtUtc, head, @base, ready, conflicting, read.UnresolvedThreadIds, read.State,
            read.Feedback.Select(item => item.Version).ToArray(),
            read.Checks == "failing" ? read.FailureVersion ?? LedgerScope.Id(read.FailingChecks.Order(StringComparer.Ordinal).ToArray()) : null,
            read.Reasons.Contains("changes-requested"),
            read.UnresolvedThreadIds.Where(id => read.Feedback.FirstOrDefault(item => item.Id == id) is not { } item ||
                !ReviewSeverity.Settleable(item)).ToArray());
        var identities = state.PrWatches.Values.Where(entry => entry.View.State == "watching" &&
            entry.View.Repo.Equals(read.Repo, StringComparison.OrdinalIgnoreCase) && entry.View.Number == read.Pr &&
            entry.View.CreatedAtUtc <= (startedAtUtc < read.CheckedAtUtc ? startedAtUtc : read.CheckedAtUtc)).ToArray();
        var notices = 0;
        foreach (var entry in identities) {
            var previous = entry.Previous;
            if (previous is not null && previous.CheckedAtUtc >= next.CheckedAtUtc) continue;
            var monitor = entry.Request.Action is "observe" or "attention";
            var changes = (monitor ? AttentionChanges(previous, next) : ChangesFor(previous, next)).ToArray();
            var events = changes.Intersect(entry.View.Events, StringComparer.Ordinal).ToArray();
            // A merge watch settles minor comments itself, so only a comment that holds the merge wakes its owner, including
            // a minor one that was edited or answered since.
            if (entry.Request.Action == "merge" && entry.View.Events.Contains("review-thread")) {
                var holds = next.Holding!.Except(previous?.Holding ?? previous?.UnresolvedThreads ?? [], StringComparer.Ordinal).Any();
                events = events.Where(name => name != "review-thread").Concat(holds ? ["review-thread"] : []).ToArray();
            }
            var view = entry.View with { ObservedAtUtc = next.CheckedAtUtc, HeadCommit = head, BaseCommit = @base,
                State = next.State == "open" ? "watching" : "finished" };
            if (monitor) {
                var decision = next.State != "open" ? next.State :
                    next.Failure is not null || conflicting || next.ChangesRequested || read.UnresolvedThreads > 0
                        ? "agent-required" : ready ? "ready" : "waiting";
                view = view with { Decision = new(decision, read.Reasons, read.FailingChecks, read.UnresolvedThreads,
                    (view.Decision?.Observations ?? 0) + 1,
                    (view.Decision?.ActionableBatches ?? 0) + (changes.Length > 0 ? 1 : 0), view.Decision?.Notifications ?? 0) };
            }
            var (review, reviewHold) = ObserveReview(entry, read, ready, head, @base);
            if (entry.Request.Action == "review") view = view with { Review = review, ReviewHold = reviewHold };
            if (view.Merge is { } merge) view = view with { Merge = ObservedMerge(merge, read) };
            var pending = entry.Pending ?? [];
            // A merge watch whose head is gone can't merge, so it reports only that the pull request closed, including from
            // notices it queued before the push.
            if (entry.Request.Action == "merge" && entry.Request.ExpectedHead != head) {
                events = events.Where(name => name == "closed").ToArray();
                pending = pending.Where(notice => notice.Events.Contains("closed"))
                    .Select(notice => notice with { Events = ["closed"] }).ToArray();
            }
            PrWatchObservation? pendingBaseline = null;
            // Merge notices still waiting behind an in-flight delivery. Never replay a cleared blocker.
            if (entry.Request.Action == "attention") {
                // Recompute against the last dispatched snapshot, including the exact thread identities.
                var baseline = pending.Length == 0 ? previous : entry.PendingBaseline;
                events = AttentionChanges(baseline, next).ToArray();
                pendingBaseline = events.Length == 0 ? null : baseline;
                pending = [];
            }
            if (events.Length != 0) {
                if (pending.Length >= 32) {
                    var combined = pending[^1].Events.Concat(events).Append("additional-changes").Distinct(StringComparer.Ordinal).ToArray();
                    pending = [.. pending[..^1], new(next, combined, baseOwner)];
                } else {
                    pending = [.. pending, new(next, events, baseOwner)];
                }
            }
            var updated = entry with { View = view, Previous = next, PendingBaseline = pendingBaseline, ClosedAtUtc = view.State == "finished" ? now : null, Pending = pending };
            state.PrWatches[view.Id] = updated;
            if (DispatchPrNotice(updated)) notices++;
        }
        return notices;
    }

    private static IEnumerable<string> AttentionChanges(PrWatchObservation? prior, PrWatchObservation current) {
        if (current.State != "open") yield break;
        if (current.Failure is not null && (prior?.Failure != current.Failure || prior.Head != current.Head))
            yield return "checks-failing";
        if (current.Conflicting && (prior?.Conflicting != true || prior.Head != current.Head)) yield return "conflicting";
        if (current.ChangesRequested && prior?.ChangesRequested != true) yield return "changes-requested";
        if (current.UnresolvedThreads.Except(prior?.UnresolvedThreads ?? []).Any() ||
            (current.Versions ?? []).Except(prior?.Versions ?? []).Any()) yield return "review-thread";
    }

    private static IEnumerable<string> ChangesFor(PrWatchObservation? prior, PrWatchObservation current) {
        if (current.State != "open") { yield return "closed"; yield break; }
        if (current.Ready && (prior?.Ready != true || prior.Head != current.Head || prior.Base != current.Base)) yield return "ready";
        if (current.Conflicting && (prior?.Conflicting != true || prior.Head != current.Head)) yield return "conflicting";
        if (prior is not null && current.Base != prior.Base) yield return "base-changed";
        if (prior is not null && current.UnresolvedThreads.Except(prior.UnresolvedThreads, StringComparer.Ordinal).Any()) yield return "review-thread";
        if (current.Failure is not null && (prior?.Failure != current.Failure || prior.Head != current.Head)) yield return "checks-failing";
    }

    private bool DispatchPrNotice(PrWatchEntry entry) {
        if (entry.Pending is not { Length: > 0 } pending ||
            entry.View.NotificationId is { } id && state.Wakes.TryGetValue(id, out var wake) && !WakeClosed(wake) ||
            entry.OwnerNotificationId is { } copy && state.ThreadMessages.TryGetValue(copy, out var message) && !WakeClosed(message) ||
            !WithinWakeLimit(entry.Owner, entry.Request.SessionProvider, entry.Request.SessionId)) return false;
        var notice = pending[0];
        var pr = entry.Request;
        var observation = notice.Observation;
        var wakeId = "pr-note-" + Guid.NewGuid().ToString("N");
        var outcome = pr.Repo + "#" + pr.Number + " · " + string.Join(", ", notice.Events) +
            " · head " + observation.Head[..12] + " · base " + observation.Base[..12] +
            (entry.View.Merge?.FollowUps is { Length: > 0 } followUps
                ? " · " + followUps.Length + " minor review comments were left for later; pr_watch_status lists them" : "");
        state.Wakes.Add(wakeId, new(wakeId, entry.Owner, entry.Machine, pr.SessionProvider, pr.SessionId, pr.SessionAddress,
            pr.Action == "attention" ? "Read pr_ready and pr_feedback for current evidence. This notice grants no merge or publication authority." :
            "Read pr_ready for the current candidate if action is needed. This notice grants no merge or publication authority.",
            null, null, now, now, now.AddHours(state.Policy.Ask.WakeExpiryHours), "due", outcome, Order: state.Sequence + 1));
        Note(wakeId, "wake-due", entry.Owner, 0);
        state.PrWatches[entry.View.Id] = entry with { View = entry.View with { NotificationId = wakeId,
            Decision = entry.View.Decision is { } d ? d with { Notifications = d.Notifications + 1 } : null }, Pending = pending[1..], PendingBaseline = null,
            OwnerNotificationId = QueueBaseOwner(entry, notice) };
        return true;
    }

    private string? QueueBaseOwner(PrWatchEntry entry, PrWatchNotice notice) {
        var pr = entry.Request;
        if (!pr.NotifyOwnerOnBaseChange || !notice.Events.Contains("base-changed") ||
            now - notice.Observation.CheckedAtUtc > TimeSpan.FromMinutes(2) ||
            notice.BaseOwner is not { SessionId: not null, Provider: "codex" } owner || !MessageMachineEnabled(owner.Machine) ||
            owner.SessionId == pr.SessionId && owner.Machine == entry.Machine && owner.Provider == pr.SessionProvider ||
            !Guid.TryParse(owner.SessionId, out var thread)) return null;
        var id = "pr-base-" + LedgerScope.Id(pr.Repo, pr.Number.ToString(), notice.Observation.Base, owner.Machine, owner.Provider, owner.SessionId);
        if (state.ThreadMessages.ContainsKey(id)) return null;
        var origin = new CoordinationThreadMessageOrigin(pr.Project, entry.Machine, pr.SessionProvider, pr.SessionId, "queue");
        var prompt = "Base moved for " + pr.Repo + "#" + pr.Number + " to " + notice.Observation.Base +
            ". If your task authorizes branch updates, reconcile the new base and recheck the resulting head.";
        state.ThreadMessages.Add(id, new(id, entry.Owner, owner.Machine, owner.Provider, thread.ToString("D"), null, prompt,
            null, null, now, now, now.AddHours(state.Policy.Ask.WakeExpiryHours), "due", Order: state.Sequence + 1) { Message = origin });
        Note(id, "thread-message-accepted", entry.Owner, 0);
        return id;
    }
}
