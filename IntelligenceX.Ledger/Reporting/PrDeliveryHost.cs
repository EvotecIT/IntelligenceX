using System.Text.Json;
using IntelligenceX.Ledger.Agents;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Reporting;

internal sealed partial class PrDeliveryHost(PrDeliveryPlan plan, LedgerReadClient ledger, AgentSettings settings,
    Action active) : IPrDeliveryHost {
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);
    private DateTimeOffset _preflightAt;
    private string RepoApi => "repos/" + plan.Repo;
    private string Remote => "https://github.com/" + plan.Repo + ".git";
    private PrBranch Branch => new(plan.Root, Remote, plan.Reference, plan.Head);

    private async Task<string> Git(params string[] args) =>
        (await ReporterWorkspaceCache.GitAsync(plan.Root, args, default, Timeout, nonInteractive: true)
            ?? throw new PrHold("git-" + args[0] + "-unconfirmed")).TrimEnd();

    private async Task<JsonElement> Api(string route, params string[] args) {
        var output = await ReporterWorkspaceCache.RunBoundedAsync("gh", plan.Root,
            ["api", "--hostname", "github.com", RepoApi + route, .. args], default, Timeout, true);
        if (string.IsNullOrWhiteSpace(output)) throw new PrHold("github-operation-unconfirmed");
        using var json = JsonDocument.Parse(output);
        return json.RootElement.Clone();
    }

    private DateTimeOffset _leaseExpiry;

    internal TimeSpan NextDelay(DateTimeOffset now) => WatchDelay(_leaseExpiry, now);

    internal static TimeSpan WatchDelay(DateTimeOffset expiry, DateTimeOffset now) =>
        TimeSpan.FromSeconds(Math.Clamp((expiry - now).TotalSeconds / 2, 1, 65));

    public async Task VerifyLeaseAsync() {
        active();
        var leases = await ledger.WhoAsync(plan.LeaseKey);
        if (leases.Leases is not [var lease] || lease.Key != plan.LeaseKey || lease.Holder != plan.Holder ||
            lease.Machine != settings.MachineId || lease.LeaseId != plan.LeaseId || lease.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new PrHold("branch-lease-unavailable");
        _leaseExpiry = lease.ExpiresAtUtc;
        if (_leaseExpiry < DateTimeOffset.UtcNow.AddMinutes(3)) {
            var reply = await ledger.RenewLeaseAsync(new(plan.LeaseKey, plan.LeaseId, 0));
            if (!reply.Ok || reply.Lease is not { } renewed || renewed.LeaseId != plan.LeaseId ||
                renewed.ExpiresAtUtc <= DateTimeOffset.UtcNow) throw new PrHold("branch-lease-renewal-failed");
            _leaseExpiry = renewed.ExpiresAtUtc;
        }
    }

    private async Task CheckRepositoryAsync() {
        if (!ArchiveCheckout.SamePath(await Git("rev-parse", "--show-toplevel"), plan.Root) ||
            !string.Equals(await Git("remote", "get-url", "--push", "--all", "origin"), Remote, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(await Git("remote", "get-url", "--all", "origin"), Remote, StringComparison.OrdinalIgnoreCase))
            throw new PrHold("repository-mismatch");
        await Git("check-ref-format", plan.Reference);
        await Git("check-ref-format", "refs/heads/" + plan.Base);
    }

    public async Task VerifyOwnerAsync() {
        await VerifyLeaseAsync();
        await CheckRepositoryAsync();
        if (await Git("rev-parse", "--verify", plan.Reference + "^{commit}") != plan.Head)
            throw new PrHold("local-branch-changed");
        if (await RemoteTipAsync(plan.Base) != plan.BaseCommit)
            throw new PrHold("base-changed");
    }

    private async Task<string?> RemoteTipAsync(string branch) {
        var reference = "refs/heads/" + branch;
        var line = await Git("ls-remote", "--refs", Remote, reference);
        if (line.Length == 0) return null;
        if (line.Length != 41 + reference.Length || !line.EndsWith("\t" + reference, StringComparison.Ordinal))
            throw new PrHold("remote-ref-ambiguous");
        return line[..40];
    }

    public Task<string?> RemoteHeadAsync() => RemoteTipAsync(plan.Branch);

    public async Task PushAsync(Action sending) {
        if ((await Api("")).GetProperty("default_branch").GetString() == plan.Branch)
            throw new PrHold("default-branch-protected");
        await VerifyLeaseAsync();
        active();
        sending();
        await Branch.PushAsync(plan.PreviousHead);
    }

    public async Task<PrCandidate?> LookupAsync(int? number) {
        JsonElement row;
        if (number.HasValue) row = await Api("/pulls/" + number);
        else {
            var rows = await Api("/pulls", "-X", "GET", "-f", "state=open", "-f",
                "head=" + plan.Repo.Split('/')[0] + ":" + plan.Branch);
            if (rows.GetArrayLength() == 0) return null;
            if (rows.GetArrayLength() != 1) throw new PrHold("ambiguous-pr");
            row = await Api("/pulls/" + rows[0].GetProperty("number").GetInt32());
        }
        // The PR's recorded base SHA can lag a moving branch. Keep historical evidence for closed PRs.
        var liveBase = row.GetProperty("state").GetString() == "open" ? await RemoteTipAsync(plan.Base) : null;
        return ParseCandidate(plan, number, row, liveBase);
    }

    internal static PrCandidate ParseCandidate(PrDeliveryPlan plan, int? number, JsonElement row, string? liveBase) {
        var head = row.GetProperty("head");
        var target = row.GetProperty("base");
        var id = row.GetProperty("number").GetInt32();
        if (number.HasValue && id != number || head.GetProperty("ref").GetString() != plan.Branch ||
            target.GetProperty("ref").GetString() != plan.Base ||
            !plan.Repo.Equals(head.GetProperty("repo").GetProperty("full_name").GetString(), StringComparison.OrdinalIgnoreCase) ||
            !plan.Repo.Equals(target.GetProperty("repo").GetProperty("full_name").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new PrHold("pr-identity-changed");
        var merged = row.GetProperty("merged").GetBoolean();
        var baseCommit = row.GetProperty("state").GetString() == "open"
            ? liveBase ?? throw new PrHold("base-unavailable")
            : target.GetProperty("sha").GetString()!;
        return new(id, head.GetProperty("sha").GetString()!, baseCommit,
            merged ? "merged" : row.GetProperty("state").GetString()!,
            merged ? row.GetProperty("merge_commit_sha").GetString() : null, row.GetProperty("title").GetString()!,
            row.GetProperty("body").GetString() ?? "", row.GetProperty("updated_at").GetString()!, row.GetProperty("draft").GetBoolean());
    }

    public async Task PublishAsync(int? number, Action sending) {
        if (await RemoteHeadAsync() != plan.Head) throw new PrHold("remote-head-changed");
        var prior = await LookupAsync(number);
        if (number.HasValue ? prior is not { State: "open", Draft: false } || prior.Head != plan.Head ||
            prior.Base != plan.BaseCommit : prior is not null) throw new PrHold("publication-target-changed");
        await VerifyLeaseAsync();
        active();
        string[] fields = ["-f", "title=" + plan.Title, "-f", "body=" + plan.Body];
        sending();
        if (number.HasValue)
            await Api("/pulls/" + number, ["-X", "PATCH", .. fields]);
        else
            await Api("/pulls", ["-X", "POST", "-f", "head=" + plan.Branch, "-f", "base=" + plan.Base, .. fields]);
    }

    public Task<PullRequestReadiness> ReadAsync(int number) => ledger.PullRequestReadinessAsync(plan.Repo, number);

    public async Task SubscribeAsync(PrSubscription subscription, int number, string id) {
        using var session = LedgerReadClient.ForCoordination(CoordinationClientSettings.Load(subscription.ClientConfig));
        await VerifyLeaseAsync();
        active();
        var watch = await session.WatchPullRequestAsync(new(id, subscription.Project, plan.Repo, number, subscription.Provider,
            subscription.Session, subscription.Address, Action: "attention"));
        if (watch.Id != id || watch.State != "watching") throw new PrHold("watch-inactive");
    }

    // Inline resolution is checked separately by readiness. Review summaries and issue comments
    // require an acknowledgement tied to the exact discussion, even when GitHub is green.
    public async Task<string?> DiscussionAsync(int number) {
        var hashes = new List<string>();
        foreach (var route in new[] { $"/issues/{number}/comments", $"/pulls/{number}/reviews" }) {
            const int pageSize = 5;
            for (var index = 1; ; index++) {
                active();
                if (index > 1000) throw new PrHold("discussion-too-large");
                var page = await Api($"{route}?per_page={pageSize}&page={index}");
                foreach (var row in page.EnumerateArray()) {
                    var body = row.GetProperty("body").GetString();
                    if (string.IsNullOrWhiteSpace(body)) continue;
                    hashes.Add(LedgerScope.Id(route, row.GetProperty("id").GetRawText(), body));
                }
                if (page.GetArrayLength() < pageSize) break;
            }
        }
        return hashes.Count == 0 ? null : LedgerScope.Id(hashes.Order(StringComparer.Ordinal).ToArray());
    }

    public async Task PreflightAsync(PrCandidate target) {
        // This direct route cannot satisfy a merge queue or attest custom rulesets.
        var rules = await Api("/rules/branches/" + Uri.EscapeDataString(plan.Base));
        if (rules.GetArrayLength() != 0) throw new PrHold("ruleset-review-required");
        if (await DiscussionAsync(target.Number) != plan.Merge!.Discussion) throw new PrHold("discussion-changed");
        var final = await ledger.FreshReadinessAsync(plan.Repo, target.Number);
        if (final.HeadSha != plan.Head || final.BaseSha != plan.BaseCommit || !final.RecheckedAfterObservedHead ||
            final.Pr != target.Number || !plan.Repo.Equals(final.Repo, StringComparison.OrdinalIgnoreCase) ||
            !plan.Repo.Equals(final.HeadRepository, StringComparison.OrdinalIgnoreCase) || final.HeadBranch != plan.Branch ||
            final.BaseBranch != plan.Base || final.PendingCheckCount != 0 || final.FailingCheckCount != 0 ||
            final.State != "open" || final.Draft != false || final.ChecksHeadSha is not null || final.Truncated ||
            final.Verdict != "ready" || final.Checks != "green" || final.CheckCount == 0 || final.MergeState != "clean" ||
            final.Mergeable != "mergeable" || final.ReviewerPending || final.UnresolvedThreads != 0 || final.Reasons.Length != 0 ||
            await LookupAsync(target.Number) != target ||
            final.CheckedAtUtc > DateTimeOffset.UtcNow.AddSeconds(5) || DateTimeOffset.UtcNow - final.CheckedAtUtc > TimeSpan.FromSeconds(15))
            throw new PrHold("candidate-changed");
        _preflightAt = final.CheckedAtUtc;
    }

    internal static void CheckMergeActive(Action check) {
        // Only this local check proves cancellation happened before the HTTP request.
        try { check(); }
        catch (OperationCanceledException) { throw new PrHold("merge-cancelled-before-send"); }
    }

    public async Task MergeAsync(PrCandidate target) {
        CheckMergeActive(active);
        if (DateTimeOffset.UtcNow - _preflightAt > TimeSpan.FromSeconds(15)) throw new PrHold("preflight-expired");
        await Api("/pulls/" + target.Number + "/merge", "-X", "PUT", "-f", "sha=" + plan.Head,
            "-f", "merge_method=" + plan.Merge!.Method);
    }
}
