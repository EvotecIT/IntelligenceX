using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Hosting;

internal static partial class CoordinationEndpoints {
    private static void MapWakes(WebApplication app, CoordinationStore store, PullRequestReadinessService? readiness) {
        app.MapPost(Prefix + "/wakes", async (CoordinationWakeRequest wake, HttpContext http, CancellationToken ct) => {
            var caller = Caller(http);
            // Said now instead of waiting days for checks nobody can read, and before the new wake replaces an older one.
            // Anything invalid is left to the engine, and a repeated id gets its existing wake.
            if (readiness is not null && caller.Role == "client" && wake is { Id: not null, Repo: { } repo, Pr: > 0 and var pr } &&
                CoordinationProjects.GitHubProject(repo) is not null && !await store.ReadAsync(state => state.Wakes.ContainsKey(wake.Id), ct)) {
                CoordinationValidation.Require(caller.AllowsProject(repo), "project-not-authorized");
                CoordinationValidation.Require(!await readiness.CannotWatchAsync(repo, pr, ct), PullRequestReadinessService.RepositoryNotReadable);
            }
            return Results.Ok(await store.ExecuteAsync((engine, _) => engine.Wake(wake, caller), DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(Prefix + "/wakes", async (long? afterOrder, string? sessionId, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => engine.WakesToDeliver(Caller(http), Math.Max(0, afterOrder ?? 0),
                string.IsNullOrEmpty(sessionId) ? null : sessionId), DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/wakes/codex/archive-guard/{threadId:guid}", async (Guid threadId, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.CodexArchiveGuardAsync(Caller(http), threadId, ct)));
        app.MapGet(Prefix + "/wakes/codex/queued", async (long? afterOrder, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.WakesAwaitingCodexPickupAsync(Caller(http), Math.Max(0, afterOrder ?? 0), ct)));
        app.MapGet(Prefix + "/wakes/claude/queued", async (long? beforeOrder, Guid sessionId, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ReadAsync(state => CoordinationEngine.WakesAwaitingClaudePickup(state, Caller(http),
                beforeOrder, sessionId.ToString("D")), ct)));
        app.MapGet(Prefix + "/wakes/{id}", async (string id, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => engine.WakeStatus(id, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/wakes/{id}/cancel", async (string id, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => engine.CancelWake(id, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/wakes/{id}/delivery", async (string id, CoordinationWakeDeliveryCommand command, HttpContext http,
            long? expectedOrder, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.RecordWakeDelivery(id, command, Caller(http), expectedOrder),
                DateTimeOffset.UtcNow, ct)));
    }

    private static void MapPrWatches(WebApplication app, CoordinationStore store, PrWatchMergeExecutor? merges,
        PullRequestReadinessService? readiness) {
        app.MapPost(Prefix + "/pr-watches", async (CoordinationPrWatchRequest request, HttpContext http, CancellationToken ct) => {
            var caller = Caller(http);
            CoordinationValidation.Require(request.Repo is not null && request.Project is not null, "invalid-pr-watch");
            var project = caller.ProjectKeyForSubmission(request.Repo);
            CoordinationValidation.Require(caller.AllowsProject(request.Repo) || caller.Role == "operator" &&
                (CoordinationProjects.RepositoryOwner(project) is null || caller.HasConfiguredOwner(request.Repo)), "project-not-authorized");
            CoordinationValidation.Require(project == caller.ProjectKey(request.Project) ||
                caller.IsShortNameOf(request.Project, request.Repo) ||
                caller.HasExplicitRepositoryMapping(request.Repo, request.Project), "pr-watch-repository-not-enrolled");
            request = request with { Project = project, Repo = CoordinationProjects.ProjectKey(request.Repo) };
            CoordinationValidation.Require(request.Action != "merge" || merges?.EnabledFor(request.Repo) == true,
                "pr-merge-not-configured");
            // A repeated id gets its existing watch, whatever GitHub says now.
            CoordinationValidation.Require(readiness is null || request.Id is null ||
                await store.PrWatchAsync(engine => engine.HasPullRequestWatch(request.Id), DateTimeOffset.UtcNow, ct) ||
                !await readiness.CannotWatchAsync(request.Repo, request.Number, ct), PullRequestReadinessService.RepositoryNotReadable);
            return Results.Ok(await store.PrWatchAsync(engine => engine.WatchPullRequest(request, Caller(http)), DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(Prefix + "/pr-watches/{id}", async (string id, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.PrWatchAsync(engine => engine.PullRequestWatchStatus(id, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/pr-watches/review", async (string project, string repo, int number, string head, string baseCommit,
            HttpContext http, CancellationToken ct) => {
            var caller = Caller(http);
            var key = caller.ProjectKey(project);
            var mappingUnknown = !caller.RepositoryCatalogAvailable && CoordinationProjects.RepositoryOwner(key) is null &&
                caller.Projects.Contains(key, StringComparer.Ordinal);
            // While the project directory is unavailable, a granted project keeps the key its reviews were stored under.
            if (!mappingUnknown && caller.IsShortNameOf(project, repo)) key = caller.ProjectKey(repo);
            var mappedExplicitly = caller.HasExplicitRepositoryMapping(repo, key);
            CoordinationValidation.Require(key == caller.ProjectKey(repo) || mappedExplicitly || mappingUnknown, "pr-watch-repository-not-enrolled");
            repo = CoordinationProjects.ProjectKey(repo);
            return Results.Ok(new PrWatchReviewLookup(await store.PrWatchAsync(
                engine => engine.PullRequestReviewStatus(mappedExplicitly ? caller.ProjectKey(repo) : key,
                    repo, number, head, baseCommit, caller, mappingUnknown && !mappedExplicitly),
                DateTimeOffset.UtcNow, ct)));
        });
        app.MapPost(Prefix + "/pr-watches/{id}/cancel", async (string id, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.PrWatchAsync(engine => engine.PullRequestWatchStatus(id, Caller(http), cancel: true), DateTimeOffset.UtcNow, ct)));
    }
}

/// <summary>Watches the pull requests that waiting wakes name, with the same cached GitHub read as pr_ready, and makes
/// their wakes due once the checks on the current head have passed or one has failed, or the pull request has closed. No model runs.</summary>
internal sealed class WakeWatcher(CoordinationStore store, PullRequestReadinessService readiness, PrWatchMergeExecutor? merges = null,
    LedgerRuntime? runtime = null) : BackgroundService {
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    /// <summary>Timers and expiry run on their own loop, so slow GitHub reads never hold back a timed wake.</summary>
    internal static readonly TimeSpan TimerInterval = TimeSpan.FromSeconds(15);

    protected override Task ExecuteAsync(CancellationToken stop) => Task.WhenAll(
        LoopAsync(TimerInterval, () => store.ApplyTimersAsync(DateTimeOffset.UtcNow, stop), stop),
        LoopAsync(Interval, () => ChecksAsync(stop), stop));

    private static async Task LoopAsync(TimeSpan interval, Func<Task> pass, CancellationToken stop) {
        while (!stop.IsCancellationRequested) {
            try { await pass().ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException || !stop.IsCancellationRequested) {
                Console.Error.WriteLine("wake-watch-failed " + error.GetType().Name);
            }
            await Task.Delay(interval, stop).ConfigureAwait(false);
        }
    }

    private async Task ChecksAsync(CancellationToken stop) {
        var (watched, heads, rearmed) = await store.CiWatchesAsync(stop).ConfigureAwait(false);
        var transitions = await store.PrWatchAsync(engine => engine.WatchedPullRequestTransitions(), DateTimeOffset.UtcNow, stop)
            .ConfigureAwait(false);
        var subscriptions = transitions.ToHashSet();
        await CheckEachPullRequestAsync(watched.Concat(transitions).Distinct(), async (repo, pr) => {
            // A read covers only wakes that existed before it began: a fresh read is stamped after it collects, and a cached
            // one with when it was made, so the earlier of the two is the cutoff.
            var started = DateTimeOffset.UtcNow;
            var read = await readiness.ReadAsync(repo, pr, stop).ConfigureAwait(false);
            if (subscriptions.Contains((repo, pr))) {
                var copyToOwner = runtime is not null && read.PullRequestUrl is not null &&
                    await store.PrWatchAsync(engine => engine.NeedsBaseOwner(read), DateTimeOffset.UtcNow, stop).ConfigureAwait(false)
                    ? await readiness.ReadExactOwnerAsync(read.PullRequestUrl, runtime, store, stop).ConfigureAwait(false)
                    : null;
                await store.PrWatchAsync(engine => engine.ObservePullRequest(read, started, copyToOwner), DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
                if (merges?.EnabledFor(repo) == true && (read.Verdict == "ready" || ReviewSeverity.OnlyMinorThreadsHold(read)))
                    read = await MergeIfAuthorizedAsync(repo, pr, read, watched.Contains((repo, pr)), stop).ConfigureAwait(false);
            }
            var outcome = Outcome(read);
            if (outcome is not null && subscriptions.Contains((repo, pr)) && read.Reasons.Contains(PullRequestReadinessService.RepositoryNotReadable))
                await store.PrWatchAsync(engine => engine.PullRequestNotReadable(repo, pr, outcome), DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
            if (!watched.Contains((repo, pr)) || outcome is null && heads.Count == 0) return;
            var cutoff = read.CheckedAtUtc < started ? read.CheckedAtUtc : started;
            await store.ExecuteAsync((engine, _) => {
                engine.ObserveCiWakes(repo, pr, read, outcome, cutoff, heads, rearmed);
                return 0;
            }, DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
        }, stop).ConfigureAwait(false);
    }

    internal static async Task CheckEachPullRequestAsync(IEnumerable<(string Repo, int Pr)> pulls,
        Func<string, int, Task> check, CancellationToken stop) {
        foreach (var (repo, pr) in pulls) {
            stop.ThrowIfCancellationRequested();
            try { await check(repo, pr).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException || !stop.IsCancellationRequested) {
                Console.Error.WriteLine($"wake-watch-pr-failed {repo}#{pr} {error.GetType().Name}");
            }
        }
    }

    private async Task<PullRequestReadiness> MergeIfAuthorizedAsync(string repo, int pr, PullRequestReadiness initial,
        bool ciWatch, CancellationToken stop) {
        if (!await store.PrWatchAsync(engine => engine.HasMergeWatch(repo, pr), DateTimeOffset.UtcNow, stop).ConfigureAwait(false)) return initial;
        var started = DateTimeOffset.UtcNow;
        var fresh = await readiness.ReadAsync(repo, pr, stop, forceRefresh: true).ConfigureAwait(false);
        await store.PrWatchAsync(engine => engine.ObservePullRequest(fresh, started), DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
        if (ReviewSeverity.OnlyMinorThreadsHold(fresh)) {
            // Only for the head a merge was asked for; the merge itself waits for a later pass and the quiet period.
            if (fresh.HeadSha is not { } head ||
                !await store.PrWatchAsync(engine => engine.HasMergeWatch(repo, pr, head), DateTimeOffset.UtcNow, stop).ConfigureAwait(false)) return fresh;
            var settled = await merges!.SettleMinorThreadsAsync(fresh, stop).ConfigureAwait(false);
            if (settled.Length == 0) return fresh;
            // The threads are resolved on GitHub now, so record them even when shutdown canceled the run.
            using var record = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await store.PrWatchAsync(engine => engine.NoteFollowUps(repo, pr, head, settled), DateTimeOffset.UtcNow, record.Token).ConfigureAwait(false);
            return fresh;
        }
        var review = await store.PrWatchAsync(engine => engine.ReviewForMerge(fresh), DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
        var approvedReview = await merges!.ApprovedReviewAsync(store, review, stop).ConfigureAwait(false);
        var claim = await store.PrWatchAsync(engine => engine.ClaimPullRequestMerge(fresh, started, approvedReview, merges.Settle), DateTimeOffset.UtcNow, stop)
            .ConfigureAwait(false);
        if (claim is null) return fresh;
        var outcome = await merges.MergeAsync(claim, stop).ConfigureAwait(false);
        // Persist whether the write was sent even when shutdown canceled the GitHub call.
        using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await store.PrWatchAsync(engine => engine.FinishPullRequestMerge(claim, outcome.State, outcome.Commit), DateTimeOffset.UtcNow, settlement.Token)
            .ConfigureAwait(false);
        // Never feed the earlier green read to a CI wake after a merge attempt. A rejection
        // can also mean another writer has already closed the PR or changed the head.
        return await AfterMergeAsync(fresh, outcome, ciWatch, () => readiness.ReadAsync(repo, pr, stop, forceRefresh: true)).ConfigureAwait(false);
    }

    internal static Task<PullRequestReadiness> AfterMergeAsync(PullRequestReadiness fresh, (string State, string? Commit) outcome,
        bool ciWatch, Func<Task<PullRequestReadiness>> refresh) {
        if (outcome.State == "merged") return Task.FromResult(fresh with { State = "merged", MergeCommit = outcome.Commit });
        return ciWatch ? refresh() : Task.FromResult(fresh);
    }

    /// <summary>What a wake reports once there is something to act on, or null while the checks are still running or the
    /// read was incomplete. A head that moved during the read is read again on the next pass. The first failure is reported
    /// without waiting for the rest: a fix can start while they run, and some runs take hours.</summary>
    internal static string? Outcome(PullRequestReadiness read) {
        var name = read.Repo + "#" + read.Pr;
        if (read.Reasons.Contains(PullRequestReadinessService.RepositoryNotReadable))
            return "The Ledger can't read " + read.Repo + " on GitHub, so it can't watch the checks on " + name +
                ". Read them yourself or use a timed wake; the Ledger's GitHub App or user sign-in needs read access to the repository's contents, checks and pull requests.";
        if (read.State is "merged" or "closed") return name + " was " + read.State + ".";
        if (read.State != "open" || read.HeadSha is null || read.ChecksHeadSha is not null || !read.RecheckedAfterObservedHead) return null;
        var head = " on " + read.HeadSha[..Math.Min(7, read.HeadSha.Length)];
        return read.Checks switch {
            // Green with no checks reported means none have started yet on a fresh head, not that they passed.
            "green" when read.CheckCount > 0 => "The checks on " + name + head + " passed.",
            // Check names are text from GitHub that a workflow's author chooses, so the wake leaves them out; the session reads
            // the failures from GitHub itself, as data.
            "failing" when read.PendingCheckCount == 0 => "The checks on " + name + head + " finished with " +
                (read.FailingCheckCount > 0 ? read.FailingCheckCount + " failing" : "a failure") + "; read the failures on GitHub.",
            "failing" => "A check on " + name + head + " failed while " + read.PendingCheckCount + " still run. Read the failure on GitHub " +
                "and start on the fix now. Just before pushing, read the checks again on GitHub itself, since the Ledger's copy can be a minute old, and fix any other failure in the same push; a push " +
                "cancels the rest of the run where the workflow allows that.",
            _ => null
        };
    }
}
