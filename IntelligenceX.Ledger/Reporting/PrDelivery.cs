using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal sealed record PrCandidate(int Number, string Head, string Base, string State, string? Merged,
    string Title, string Body, string Updated, bool Draft);

internal interface IPrDeliveryHost {
    Task VerifyLeaseAsync();
    Task VerifyOwnerAsync();
    Task<string?> RemoteHeadAsync();
    Task<PrCandidate?> LookupAsync(int? number);
    Task PushAsync(Action sending);
    Task PublishAsync(int? number, Action sending);
    Task<PullRequestReadiness> ReadAsync(int number);
    Task SubscribeAsync(PrSubscription subscription, int number, string id);
    Task<string?> DiscussionAsync(int number);
    Task PreflightAsync(PrCandidate target);
    Task MergeAsync(PrCandidate target);
    Task<PrProgress> CleanupAsync(PrProgress state, Action<PrProgress> save);
}

// Each irreversible send has a write-ahead receipt. Only positive external evidence clears it.
internal sealed class PrDelivery(PrDeliveryPlan plan, PrProgress state, IPrDeliveryHost host, Action<PrProgress> save,
    TimeProvider? clock = null) {
    private PrProgress _state = state;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    private PrProgress Store(PrProgress next) {
        // A foreground inspection can advance the receipt but cannot authorize a stale queue entry.
        if (_state.QueueStopped) next = next with { QueueStopped = true };
        save(next);
        return _state = next;
    }

    // Terminal results and intermediate write-ahead intents can share the same state
    // name. Record the distinction in the same atomic write as the result.
    private PrProgress Result(PrProgress result) => Store(result with { QueueStopped = !result.CanWait });
    private PrProgress Hold(string reason) => Result(_state with { State = reason, GreenSince = null, Snapshot = null });

    private async Task SendAsync(string operation, Func<Action, Task> send) {
        if (_state.Pending is not null) throw new PrHold("send-unconfirmed");
        await host.VerifyOwnerAsync();
        await send(() => Store(_state with { State = "reconcile-" + operation, Pending = operation }));
    }

    private bool TextMatches(PrCandidate candidate) => candidate.Title == plan.Title &&
        candidate.Body.ReplaceLineEndings().TrimEnd() == plan.Body.ReplaceLineEndings().TrimEnd();

    internal async Task<PrProgress> StepAsync(bool background = false, Action? active = null) {
        if (background && _state.QueueStopped)
            return _state.CanWait ? _state with { State = "explicit-enqueue-required" } : _state;
        try {
            active?.Invoke();
            return await AdvanceAsync();
        } catch (PrHold hold) when (background) {
            return Hold(hold.Message);
        }
    }

    private async Task<PrProgress> AdvanceAsync() {
        if (_state.State == "complete") return _state;
        plan.Validate();
        if (_state.MergeCommit is not null) return await FinishAsync();
        if (plan.CleanupFrom is not null) throw new PrHold("cleanup-receipt-required");
        var number = _state.Number ?? plan.ExistingPr;
        var pr = await host.LookupAsync(number);
        if (pr is null && number.HasValue) return Hold("pr-unavailable");
        if (number.HasValue && pr?.Number != number) return Hold("pr-identity-changed");
        if (pr?.State == "merged") {
            if (_state.Number != pr.Number || pr.Head != plan.Head || string.IsNullOrEmpty(pr.Merged))
                return Hold("merged-candidate-mismatch");
            Store(_state with { MergeCommit = pr.Merged, Pending = null, State = "merged" });
            return await FinishAsync();
        }
        await host.VerifyOwnerAsync();
        if (pr is not null && (pr.State != "open" || pr.Draft || pr.Base != plan.BaseCommit))
            return Hold("closed-draft-or-base-changed");
        if (pr is not null && number is null && _state.Pending != "create")
            return Hold("supply-existing-pr");
        var remote = await host.RemoteHeadAsync();
        if (remote != plan.Head) {
            if (_state.Pending is not null) return Hold("reconcile-" + _state.Pending);
            if (_state.Number is not null || remote != plan.PreviousHead || pr is not null && pr.Head != remote)
                return Hold("remote-head-changed");
            await SendAsync("push", host.PushAsync);
            if (await host.RemoteHeadAsync() != plan.Head) return Hold("reconcile-push");
        }
        if (_state.Pending == "push") Store(_state with { Pending = null, State = "pushed" });
        if (pr is not null && pr.Head != plan.Head) {
            pr = await host.LookupAsync(pr.Number);
            if (pr is null || pr.State != "open" || pr.Draft || pr.Base != plan.BaseCommit) return Hold("candidate-changed");
        }
        if (pr is not null && pr.Head != plan.Head) return Hold("pr-head-changed");
        if (pr is null || !TextMatches(pr)) {
            if (_state.Pending is not null) return Hold("reconcile-" + _state.Pending);
            if (_state.Number is not null || pr is not null && plan.ExistingPr != pr.Number)
                return Hold("description-changed");
            await SendAsync(pr is null ? "create" : "update", sending => host.PublishAsync(pr?.Number, sending));
            pr = await host.LookupAsync(number);
        }
        if (pr is null || pr.State != "open" || pr.Draft || pr.Head != plan.Head || pr.Base != plan.BaseCommit ||
            number.HasValue && number != pr.Number || !TextMatches(pr))
            return Hold("publication-unconfirmed");
        if (_state.Pending == "merge") return Hold("reconcile-merge");
        Store(_state with { Number = pr.Number, Pending = null, State = "published" });
        if (plan.Subscription is { } subscription && _state.Watch is null) {
            var id = "delivery-" + _state.Digest;
            await host.SubscribeAsync(subscription, pr.Number, id);
            Store(_state with { Watch = id });
        }
        var read = await host.ReadAsync(pr.Number);
        if (read.Pr != pr.Number || !string.Equals(read.Repo, plan.Repo, StringComparison.OrdinalIgnoreCase) ||
            read.State != "open" || read.HeadSha != plan.Head || read.BaseSha != plan.BaseCommit ||
            !read.RecheckedAfterObservedHead || read.ChecksHeadSha is not null ||
            read.CheckedAtUtc > Now.AddSeconds(5) || Now - read.CheckedAtUtc > TimeSpan.FromSeconds(75))
            return Hold("waiting");
        if (read.Checks == "failing" || read.UnresolvedThreads != 0 || read.Mergeable == "conflicting" ||
            read.Reasons.Contains("changes-requested")) return Hold("agent-required");
        if (read.Verdict != "ready" || read.CheckCount <= 0 || read.Checks != "green" || read.Mergeable != "mergeable" ||
            read.MergeState != "clean" || read.Draft != false || read.ReviewerPending || read.Reasons.Length != 0 ||
            read.PendingCheckCount != 0 || read.FailingCheckCount != 0) return Hold("waiting");
        if (plan.Merge is null) return Hold("ready");
        if (read.HeadRepository is null || !read.HeadRepository.Equals(plan.Repo, StringComparison.OrdinalIgnoreCase) ||
            read.HeadBranch != plan.Branch || read.BaseBranch != plan.Base || read.Truncated)
            return Hold("incomplete-merge-evidence");

        var discussion = await host.DiscussionAsync(pr.Number);
        if (discussion != plan.Merge.Discussion)
            return Result(_state with { State = "discussion-changed", Discussion = discussion, GreenSince = null, Snapshot = null });
        var snapshot = LedgerScope.Id(pr.Updated, read.CheckCount.ToString(), read.ReviewDecision ?? "");
        if (_state.GreenSince is not { } since || snapshot != _state.Snapshot)
            return Store(_state with { GreenSince = Now, Snapshot = snapshot, State = "settling" });
        if (read.CheckedAtUtc < since.AddSeconds(plan.Merge.SettlementSeconds))
            return Store(_state with { State = "settling" });
        await host.VerifyOwnerAsync();
        await host.PreflightAsync(pr);
        await host.VerifyLeaseAsync();
        Store(_state with { State = "reconcile-merge", Pending = "merge" });
        try {
            await host.MergeAsync(pr);
        } catch (PrHold error) when (error.Message is "merge-cancelled-before-send" or "preflight-expired" or "plan-expired-paused-or-changed") {
            // These local refusals happen before starting gh. An unknown transport outcome retains its intent.
            return Store(_state with { State = "waiting", Pending = null, Snapshot = null, GreenSince = null });
        }
        var verified = await host.LookupAsync(pr.Number);
        if (verified is not { State: "merged", Merged.Length: > 0 } || verified.Head != plan.Head || verified.Number != pr.Number)
            return Hold("reconcile-merge");
        Store(_state with { State = "merged", MergeCommit = verified.Merged, Pending = null });
        return await FinishAsync();
    }

    private async Task<PrProgress> FinishAsync() {
        if (plan.Cleanup is null) return _state;
        if (_state.ResourceKey is null) Store(_state with { ResourceKey = plan.ResourceKey });
        return Result(await host.CleanupAsync(_state, value => Store(value)));
    }
}
