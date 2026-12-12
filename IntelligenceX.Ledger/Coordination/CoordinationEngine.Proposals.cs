using IntelligenceX.Ledger.Contracts;
using static IntelligenceX.Ledger.Coordination.CoordinationValidation;

namespace IntelligenceX.Ledger.Coordination;

public sealed partial class CoordinationEngine {
    private DiscussionRecord OpenDiscussion(DiscussionCommand cmd, DiscussionParty sender, CoordinationPrincipal caller, string key) {
        Require(!DiscussionIdRetired, "discussion-id-retired");
        Require(cmd.Project != null && ProjectId(cmd.Project) && caller.AllowsProject(cmd.Project), "project-not-authorized");
        var project = caller.ProjectKeyForSubmission(cmd.Project);
        Require(cmd.Revision == null && cmd.Evidence == null && ShortText(cmd.Topic, 120) &&
            cmd.Topic == cmd.Topic!.Trim(), "invalid-discussion-topic");
        CheckTerms(cmd.Terms);
        Require(cmd.Peer is { } peer && ValidParty(peer) && peer != sender && MessageMachineEnabled(peer.Machine),
            "invalid-discussion-peer");
        Require(state.Discussions.Count < 512, "discussion-limit");
        if (cmd.TaskId != null) {
            Require(Id(cmd.TaskId) && SharedDiscussionTask(cmd.TaskId, project, sender, cmd.Peer!), "discussion-shared-task-required");
            Require(!state.Discussions.Values.Any(r => r.View.TaskId == cmd.TaskId &&
                r.View.State is "open" or "agreed" or "needs-owner" && Participant(r.View, sender) &&
                Participant(r.View, cmd.Peer!)), "discussion-task-active");
        }
        var notify = cmd.Notify || cmd.TaskId != null;
        Require(!notify || PriorExchanges < ExchangeLimit, "discussion-exchange-limit");
        Require(!state.Discussions.Values.Any(r => r.View.State is "open" or "agreed" or "needs-owner" &&
            caller.ProjectKey(r.View.Project) == caller.ProjectKey(project) &&
            string.Equals(r.View.Topic, cmd.Topic, StringComparison.OrdinalIgnoreCase) &&
            Participant(r.View, sender) && Participant(r.View, cmd.Peer!)), "discussion-already-active");
        var expires = now.AddHours(state.Policy.Ask.WakeExpiryHours);
        var view = new DiscussionView(cmd.Id, project, cmd.Topic!, sender, cmd.Peer!, cmd.Terms!, "", 1, 0,
            true, false, "open", now, expires, notify, TaskId: cmd.TaskId,
            ExchangeLimit: notify ? ExchangeLimit : 0, PriorExchanges: PriorExchanges,
            TaskRevision: cmd.TaskId == null ? 0 : ControlRevision(state.Goals[cmd.TaskId]));
        return new(Version(view), key, null, [], []);
    }

    // Hash the full decision snapshot, not delivery attempts. Retrying or observing a notification cannot change a vote.
    private static DiscussionView Version(DiscussionView view) =>
        view with { Revision = Fingerprint(view with { Revision = "", Delivery = null, OwnerAnswer = null }) };

    private DiscussionRecord Respond(DiscussionCommand cmd, DiscussionRecord record, DiscussionParty sender, string key) {
        var v = record.View;
        Require(cmd.Revision == v.Revision, "discussion-revision-conflict");
        Require(cmd.TaskId == null && cmd.Peer == null && cmd.Project == null && cmd.Topic == null && !cmd.Notify &&
            (cmd.Action == "counter" || cmd.Terms == null) && (cmd.Action == "complete" || cmd.Evidence == null),
            "invalid-discussion-response");
        var first = v.Initiator == sender;
        var actor = first ? 0 : 1;
        DiscussionView next;
        if (cmd.Action == "complete") {
            Require(v.State == "agreed" && ShortText(cmd.Evidence, 400) &&
                (first ? v.InitiatorEvidence : v.PeerEvidence) == null, "discussion-evidence-required");
            next = first ? v with { InitiatorEvidence = cmd.Evidence } : v with { PeerEvidence = cmd.Evidence };
            if (next.InitiatorEvidence != null && next.PeerEvidence != null) next = next with { State = "completed" };
        } else if (cmd.Action == "cancel" && v.State is "open" or "needs-owner" or "agreed") {
            next = v with { State = "cancelled" };
        } else {
            Require(v.State == "open", "discussion-closed");
            if (cmd.Action == "escalate") next = v with { State = "needs-owner" };
            else if (cmd.Action == "decline") next = v with { State = "declined" };
            else {
                Require(CurrentDiscussionTask(v), "discussion-task-inactive");
                Require(actor != v.Author, "discussion-awaiting-peer");
                if (cmd.Action == "accept") {
                    next = v with { InitiatorAccepted = true, PeerAccepted = true, State = "agreed" };
                } else {
                    Require(cmd.Action == "counter", "invalid-discussion-action");
                    CheckTerms(cmd.Terms);
                    Require(cmd.Terms != v.Terms, "discussion-unchanged");
                    var limit = v.Notify ? Math.Min(ExchangeLimit, v.ExchangeLimit) - v.PriorExchanges : PassiveRoundLimit;
                    next = v.Round >= limit ? v with { State = "needs-owner" } :
                        v with { Round = v.Round + 1, Author = actor, Terms = cmd.Terms!, InitiatorAccepted = first, PeerAccepted = !first };
                }
            }
        }
        return record with {
            View = Version(next with { UpdatedAtUtc = now }),
            SecondKey = first ? record.SecondKey : key,
            History = [.. record.History, v], MessageId = null,
            Receipts = new(record.Receipts, StringComparer.Ordinal)
        };
    }
}
