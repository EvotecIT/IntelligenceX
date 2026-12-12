using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

internal sealed record DiscussionRecord(DiscussionView View, string FirstKey, string? SecondKey,
    Dictionary<string, string> Receipts, DiscussionView[] History, string? MessageId = null);

public sealed partial class CoordinationEngine {
    private const int PassiveRoundLimit = 12;

    internal static string DiscussionBudget(string task, DiscussionParty a, DiscussionParty b) =>
        "budget-" + Fingerprint(new { task, participants = new[] { Fingerprint(a), Fingerprint(b) }.Order(StringComparer.Ordinal).ToArray() });

    internal static string NoticeId(string id, int round) => "peer-" + Fingerprint(new { Id = id, Round = round });

    private bool MayNotify(DiscussionView view) => state.Policy.Enabled && view.State == "open" &&
        view.Notify && view.PriorExchanges + view.Round <= Math.Min(ExchangeLimit, view.ExchangeLimit) &&
        CurrentDiscussionTask(view);

    private bool CurrentDiscussionTask(DiscussionView view) => view.TaskId == null ||
        (SharedDiscussionTask(view.TaskId, view.Project, view.Initiator, view.Peer) &&
         ControlRevision(state.Goals[view.TaskId]) == view.TaskRevision);

    private bool NoticeAllowed(CoordinationWake wake) =>
        !CoordinationThreadMessageOrigin.IsDiscussionNotice(wake.Id) ||
        state.Discussions.Values.Any(d => d.MessageId == wake.Id && MayNotify(d.View));

    private const int InboxLimit = 12;
    private static string Fingerprint<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static bool ValidParty(DiscussionParty? p) => p != null && Id(p.Machine) &&
        p.Provider is "codex" or "claude" && Guid.TryParseExact(p.SessionId, "D", out var id) &&
        id != Guid.Empty && id.ToString("D") == p.SessionId;

    private static bool ShortText(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    private static void CheckTerms(DiscussionTerms? terms) {
        Require(terms != null && ShortText(terms.Proposal, 1200) && ShortText(terms.InitiatorTask, 480) &&
            ShortText(terms.PeerTask, 480) && (terms.Dependency == null || ShortText(terms.Dependency, 320)) &&
            (terms.Source == null || ShortText(terms.Source, 240)), "invalid-discussion-terms");
    }

    private static bool Participant(DiscussionView v, DiscussionParty sender) => v.Initiator == sender || v.Peer == sender;

    private static bool Bound(DiscussionRecord record, DiscussionParty sender, string key) =>
        record.View.Initiator == sender ? record.FirstKey == key :
        record.View.Peer == sender && (record.SecondKey == null ? record.FirstKey != key : record.SecondKey == key);

    internal DiscussionResult Discuss(DiscussionCommand cmd, CoordinationPrincipal caller) {
        Require(caller.Role == "client" && caller.RequesterId == null && Id(caller.MachineId), "discussion-role-denied");
        var sender = new DiscussionParty(caller.MachineId!, cmd.SenderProvider, cmd.SenderSessionId);
        Require(ValidParty(sender) && (cmd.SentAtUtc - now).Duration() <= TimeSpan.FromMinutes(3) &&
            cmd.Proof != null && cmd.Proof.Verify(cmd), "discussion-session-required");
        Require(LocalAskMachine == null && configuredPrincipals?.Any(host => host.Role == "host" &&
            host.MachineId == sender.Machine && cmd.Proof.AttestedBy(host.Token, cmd)) == true, "discussion-attestation-required");
        var key = cmd.Proof.PublicKey;
        Require(cmd.After == null || cmd.Action == "inbox" && Id(cmd.After), "invalid-discussion-cursor");
        Require(cmd.Action == "inbox" && cmd.Id == "" || Id(cmd.Id) && cmd.Id.Length <= 80 && cmd.Id is not ("." or ".."),
            "invalid-discussion-id");
        var existed = state.Discussions.ContainsKey(cmd.Id);
        SweepDiscussions();
        Require(!existed || state.Discussions.ContainsKey(cmd.Id), "discussion-id-retired");
        Require(!state.Discussions.Values.Any(r =>
            r.FirstKey == key && sender != r.View.Initiator || r.SecondKey == key && sender != r.View.Peer ||
            r.View.Initiator == sender && r.FirstKey != key ||
            r.View.Peer == sender && r.SecondKey != null && r.SecondKey != key), "discussion-key-conflict");
        if (cmd.Action == "inbox") {
            var inbox = state.Discussions.Values.Where(r => Bound(r, sender, key) && caller.AllowsProject(r.View.Project) &&
                string.CompareOrdinal(r.View.Id, cmd.After) > 0 && r.View.State is "open" or "agreed" or "needs-owner")
                .OrderBy(r => r.View.Id, StringComparer.Ordinal).Take(InboxLimit + 1).ToArray();
            var items = inbox.Take(InboxLimit).Select(r => CurrentDiscussion(Pin(r, sender, key))).ToArray();
            return new(items, inbox.Length > InboxLimit, inbox.Length > InboxLimit ? items[^1].Id : null);
        }
        state.Discussions.TryGetValue(cmd.Id, out var record);
        if (record != null) {
            Require(Bound(record, sender, key) && caller.AllowsProject(record.View.Project), "discussion-not-found");
            if (cmd.Action == "read") return new([CurrentDiscussion(Pin(record, sender, key))]);
        } else Require(cmd.Action == "start", "discussion-not-found");
        Require(cmd.OperationId != null && Id(cmd.OperationId) && cmd.OperationId.Length <= 100, "invalid-discussion-operation");
        var intent = Fingerprint(new { sender, command = cmd with { Proof = null, SentAtUtc = default } });
        if (record != null && record.Receipts.TryGetValue(cmd.OperationId, out var previous)) {
            Require(intent == previous, "discussion-operation-conflict");
            return new([CurrentDiscussion(record)]);
        }
        if (cmd.Action is not ("cancel" or "decline")) {
            Require(state.Policy.Enabled && MessageMachineEnabled(sender.Machine), "discussion-paused");
        }
        var updated = record == null ? OpenDiscussion(cmd, sender, caller, key) : Respond(cmd, record, sender, key);
        var view = updated.View;
        updated.Receipts.Add(cmd.OperationId, intent);
        if (record != null) WithdrawNotice(record);
        if (view.Notify && view.State == "open") {
            Require(MayNotify(view), "discussion-notification-held");
            if (view.TaskId != null)
                Note(DiscussionBudget(view.TaskId, view.Initiator, view.Peer), "discussion-notice", caller.Id, view.Round);
            var recipient = view.Author == 0 ? view.Peer : view.Initiator;
            var notice = NoticeId(view.Id, view.Round);
            var sent = SendThreadMessage(new(notice, view.Project, recipient.Machine, recipient.Provider, recipient.SessionId,
                $"Discussion {view.Id} revision {view.Round}. Read ix_ask.session_handoff for this ID before responding. No new authority.",
                "queue", sender.Provider, sender.SessionId), caller, false, discussion: true);
            Require(sent.State == "accepted", "discussion-notification-unavailable");
            state.ThreadMessages[notice] = state.ThreadMessages[notice] with { ExpiresAtUtc = view.ExpiresAtUtc };
            updated = updated with { MessageId = notice };
        }
        state.Discussions[cmd.Id] = updated;
        Note(cmd.Id, "discussion-" + cmd.Action, caller.Id, view.Round, view.Revision);
        return new([CurrentDiscussion(updated)]);
    }

    private DiscussionRecord Pin(DiscussionRecord record, DiscussionParty sender, string key) {
        if (record.View.Peer == sender && record.SecondKey == null)
            state.Discussions[record.View.Id] = record = record with { SecondKey = key };
        return record;
    }

    private DiscussionView CurrentDiscussion(DiscussionRecord r) =>
        r.View with { Delivery = r.MessageId != null && state.ThreadMessages.TryGetValue(r.MessageId, out var m)
            ? ThreadMessageView(m).State : null };

    private void WithdrawNotice(DiscussionRecord r) {
        if (r.MessageId != null && state.ThreadMessages.TryGetValue(r.MessageId, out var m) &&
            m.State == "due" && m.Delivery is null or { Stage: "held" })
            Close(m with { Outcome = "discussion-superseded" }, "cancelled", "service");
    }

    internal void SweepDiscussions() {
        var cutoff = now.AddDays(-state.Policy.RetainFinishedDays);
        foreach (var (id, r) in state.Discussions.ToArray()) {
            var v = r.View;
            if (v.State is "open" or "needs-owner") {
                if (v.ExpiresAtUtc <= now) {
                    WithdrawNotice(r);
                    state.Discussions[id] = r with { View = Version(v with { State = "expired", UpdatedAtUtc = now }), History = [.. r.History, v], MessageId = null };
                    Note(id, "discussion-expired", "service", v.Round);
                }
            } else if (v.State != "agreed" && v.UpdatedAtUtc < cutoff) state.Discussions.Remove(id);
        }
    }
}
