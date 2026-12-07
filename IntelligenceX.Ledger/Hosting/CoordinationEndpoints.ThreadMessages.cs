using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Hosting;

internal static partial class CoordinationEndpoints {
    private static void MapThreadMessages(WebApplication app, CoordinationStore store, Context.ProjectContextService? projects) {
        app.MapGet(Prefix + "/messages", async (long? afterOrder, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => engine.ThreadMessagesToDeliver(Caller(http), Math.Max(0, afterOrder ?? 0)),
                DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/messages", async (CoordinationThreadMessageRequest command, HttpContext http, CancellationToken ct) => {
            if (command.Project?.Contains('/') == true)
                command = command with { Project = await ResolveProjectAsync(command.Project, Caller(http), projects, ct) };
            return Results.Ok(await store.ThreadMessageAsync(command.Id, (engine, retired) =>
                engine.SendThreadMessage(command, Caller(http), retired), DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(Prefix + "/messages/{id}", async (string id, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => {
                engine.ApplyWakes();
                return engine.ThreadMessageStatus(id, Caller(http));
            }, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/messages/{id}/reply", async (string id, CoordinationThreadMessageReply command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ThreadMessageAsync(command.Id, (engine, retired) =>
                engine.ReplyToThreadMessage(id, command, Caller(http), retired), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/messages/{id}/delivery", async (string id, CoordinationWakeDeliveryCommand command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.RecordThreadMessageDelivery(id, command, Caller(http)), DateTimeOffset.UtcNow, ct)));
    }
}
