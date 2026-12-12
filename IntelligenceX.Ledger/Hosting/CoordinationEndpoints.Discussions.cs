using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Hosting;

internal static partial class CoordinationEndpoints {
    private static void MapDiscussions(WebApplication app, CoordinationStore store, Storage.LedgerStore? sessionReads) {
        app.MapPost(Prefix + "/discussions", async (DiscussionCommand command, HttpContext http, CancellationToken ct) => {
            var caller = Caller(http);
            var budget = command is { Action: "start", TaskId: { } task, Peer: { } peer } && caller.MachineId is { } machine
                ? CoordinationEngine.DiscussionBudget(task, new(machine, command.SenderProvider, command.SenderSessionId), peer) : null;
            var result = await store.DiscussionAsync(command.Id, engine => engine.Discuss(command, caller), DateTimeOffset.UtcNow, ct, budget);
            if (store.DiscussionAnswer is { } answer) {
                for (int i = 0; i < result.Items.Length; i++) {
                    var item = result.Items[i];
                    if (item.State == "needs-owner")
                        result.Items[i] = item with { OwnerAnswer = await answer(item.Id, item.Revision, ct) };
                }
            }
            if (sessionReads != null)
                await ReadAccounting.TryRecordAsync(t => sessionReads.RecordHandoffReadAsync(command.Action, result, caller, DateTimeOffset.UtcNow, t), ct);
            return Results.Ok(result);
        });
    }
}
