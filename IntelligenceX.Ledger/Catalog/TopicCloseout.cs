using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Catalog;

internal sealed record TopicAcceptance(string Criterion, string Artifact, string Sha256, bool Accepted);
internal sealed record TopicBoard(string ProjectId, string ItemId, string FieldId, string CurrentOptionId, string DoneOptionId,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Local, separately reviewed authority over one issue and optionally one linked project status.</summary>
internal sealed record TopicCloseoutPlan(string TopicId, string Repo, int Number, string IssueId, DateTimeOffset IssueUpdatedAtUtc,
    string Viewer, string Authority, string Reviewer, DateTimeOffset ExpiresAtUtc, TopicAcceptance[] Acceptance, TopicBoard? Board = null) {
    internal static (TopicCloseoutPlan Plan, string Digest) Read(string file) {
        if (new FileInfo(file).Length > 131072) throw new TopicHold("plan-too-large");
        var source = File.ReadAllText(file);
        var plan = JsonSerializer.Deserialize<TopicCloseoutPlan>(source, Options) ?? throw new TopicHold("missing-plan");
        plan.Validate();
        return (plan, LedgerScope.Id(source));
    }

    private static readonly JsonSerializerOptions Options = new(LedgerJson.Options) {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false
    };

    internal void Validate() {
        static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(char.IsControl);
        static bool Id(string? value) => value is { Length: > 0 and <= 200 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=' or '+' or '/');
        if (!OwnerTopics.Repo(Repo) || !OwnerTopics.ValidId(TopicId)
            || Number <= 0 || !Id(IssueId) || IssueUpdatedAtUtc == default || !Text(Viewer) || !Text(Authority) || !Text(Reviewer)
            || ExpiresAtUtc <= IssueUpdatedAtUtc) throw new TopicHold("invalid-topic");
        if (Board is { } b && (!Id(b.ProjectId) || !Id(b.ItemId) || !Id(b.FieldId) || !Id(b.CurrentOptionId) ||
            !Id(b.DoneOptionId) || b.UpdatedAtUtc == default || b.UpdatedAtUtc >= ExpiresAtUtc))
            throw new TopicHold("invalid-board");
        if (Acceptance is not { Length: > 0 and <= 32 } || Acceptance.Any(a => a is not { Accepted: true } ||
            !Text(a.Criterion) || !Text(a.Artifact) || !Path.IsPathFullyQualified(a.Artifact) ||
            a.Sha256 is not { Length: 64 } || !a.Sha256.All(Uri.IsHexDigit)) ||
            Acceptance.DistinctBy(a => a.Criterion, StringComparer.OrdinalIgnoreCase).Count() != Acceptance.Length)
            throw new TopicHold("incomplete-acceptance");
    }

    internal void VerifyEvidence() {
        foreach (var proof in Acceptance) {
            using var stream = File.OpenRead(proof.Artifact);
            if (stream.Length is <= 0 or > 16 * 1024 * 1024 ||
                !Convert.ToHexString(SHA256.HashData(stream)).Equals(proof.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new TopicHold("evidence-mismatch");
        }
    }
}

internal sealed class TopicHold(string reason) : IOException(reason);
internal sealed record TopicTransition(int Count, string? EventId);
internal sealed record TopicCloseProof(DateTimeOffset UpdatedAtUtc, TopicTransition Transition);
internal sealed record TopicSnapshot(bool Completed, DateTimeOffset IssueUpdatedAtUtc, bool BoardDone, string Discussion,
    TopicTransition Transition);
internal sealed record TopicReceipt(string Digest, string TopicId, string State = "queued", string? Pending = null,
    DateTimeOffset? ClosedRevisionUtc = null, DateTimeOffset? BoardVerifiedAtUtc = null, string? Reason = null,
    int Retries = 0, DateTimeOffset? RetryAtUtc = null, string? Discussion = null, DateTimeOffset? CompletedAtUtc = null,
    TopicTransition? ClosedTransition = null);

internal interface ITopicRemote {
    Task<TopicSnapshot> InspectAsync(CancellationToken stop);
    Task<TopicCloseProof?> SendAsync(string action, CancellationToken stop);
}

/// <summary>Every send has a durable intent. Reconcile ambiguous outcomes by reading, never replay a pending write.</summary>
internal sealed class TopicCloseout(TopicCloseoutPlan plan, ITopicRemote remote, Action<TopicReceipt> persist,
    Action active, TimeProvider clock) {
    internal async Task<TopicReceipt> ApplyAsync(TopicReceipt receipt, CancellationToken stop) {
        if (receipt.State == "complete") return receipt;
        void Record(TopicReceipt next) { persist(next); receipt = next; }
        async Task Send(string target, TopicSnapshot expected) {
            if (receipt.Pending is not null) throw new TopicHold("unconfirmed-" + receipt.Pending);
            active();
            var before = receipt;
            Record(receipt with { Pending = target, State = "sending", Reason = null, Discussion = expected.Discussion });
            // Only a local refusal here proves nothing was sent. Once the remote call starts, retain the intent.
            try { active(); }
            catch { Record(before); throw; }
            var proof = await remote.SendAsync(target, stop);
            if (target == "issue") {
                if (proof is null || proof.Transition.Count != expected.Transition.Count + 1 ||
                    string.IsNullOrEmpty(proof.Transition.EventId) || proof.Transition.EventId == expected.Transition.EventId)
                    throw new TopicHold("unconfirmed-issue");
                // Persist the mutation's own close event before the independent readback.
                // A lost response cannot be inferred from a later CLOSED state.
                Record(receipt with { ClosedRevisionUtc = proof.UpdatedAtUtc, ClosedTransition = proof.Transition });
            }
        }
        active();
        var current = await remote.InspectAsync(stop);
        if (!current.Completed) {
            if (receipt.ClosedRevisionUtc.HasValue || current.IssueUpdatedAtUtc != plan.IssueUpdatedAtUtc)
                throw new TopicHold("issue-changed");
            await Send("issue", current);
            current = await remote.InspectAsync(stop);
            if (!current.Completed) throw new TopicHold("unconfirmed-issue");
        }
        if (receipt.Pending is not null && (receipt.ClosedTransition is null || !receipt.ClosedRevisionUtc.HasValue))
            throw new TopicHold("unconfirmed-" + receipt.Pending);
        if (current.IssueUpdatedAtUtc != (receipt.ClosedRevisionUtc ?? plan.IssueUpdatedAtUtc) ||
            receipt.ClosedTransition != null && current.Transition != receipt.ClosedTransition) {
            throw new TopicHold("issue-changed");
        }
        if (receipt.Discussion is not null && receipt.Discussion != current.Discussion)
            throw new TopicHold("discussion-changed");
        // Pin the closed issue revision before the independent board write. A subsequent reopen or edit blocks it.
        Record(receipt with { ClosedRevisionUtc = current.IssueUpdatedAtUtc, ClosedTransition = current.Transition,
            Discussion = current.Discussion, State = "issue-verified",
            Pending = receipt.Pending == "issue" ? null : receipt.Pending, Reason = null });
        if (plan.Board is not null && !current.BoardDone) {
            await Send("board", current);
            current = await remote.InspectAsync(stop);
            if (!current.Completed || current.IssueUpdatedAtUtc != receipt.ClosedRevisionUtc ||
                current.Transition != receipt.ClosedTransition || current.Discussion != receipt.Discussion || !current.BoardDone)
                throw new TopicHold("unconfirmed-board");
        }
        Record(receipt with { State = "complete", Pending = null, CompletedAtUtc = clock.GetUtcNow(),
            BoardVerifiedAtUtc = plan.Board is null ? null : clock.GetUtcNow() });
        return receipt;
    }
}
