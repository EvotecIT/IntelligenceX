using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Hosting;

internal static partial class CoordinationEndpoints {
    private static bool ResultVisible(CoordinationResultOutbox result, CoordinationWork work, CoordinationPrincipal caller) =>
        Visible(work, caller) || caller.Role == "host" && result.ReturnTo.MachineId == caller.MachineId;

    private static InboxPickupPage InboxPickups(CoordinationState state, CoordinationPrincipal caller, Guid session, long? before) {
        CoordinationValidation.Require(caller.Role == "host", "inbox-pickup-role-denied");
        // Preserve the strict persisted outbox schema across writer rollback. Legacy attempts have no offset.
        static long? Offset(string attempt) => attempt.Length == 53 && long.TryParse(attempt.AsSpan(37),
            System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var start) &&
            start >= 0 ? start : null;
        bool ToSession(CoordinationReturnBinding? to) => to is { Provider: "claude" } && to.MachineId == caller.MachineId &&
            CoordinationSessions.Same("claude", to.SessionId, session.ToString("D"));
        var results = state.ResultOutbox.Values.Where(r => r is { State: "sending" or "uncertain", ConsumedAtUtc: null,
                AttemptId: not null } && r.AttemptId.StartsWith("hook-", StringComparison.Ordinal) && r.DeliveryHost == caller.Id && ToSession(r.ReturnTo))
            .Select(r => new InboxPickup(r.RequestId, r.Generation, 0, r.AttemptId!, Offset(r.AttemptId!),
                state.Work[r.RequestId].Order));
        var questions = state.Questions.Values.Where(q => q.Delivery is { Stage: "sending" or "uncertain" } receipt &&
                receipt.AttemptId.StartsWith("hook-", StringComparison.Ordinal) && receipt.Host == caller.Id &&
                state.Work.TryGetValue(q.RequestId, out var work) && (work.Generation == q.Generation ||
                    q.Kind == "notice" && q.Generation < work.Generation) && ToSession(work.Request.ReturnTo))
            .Select(q => new InboxPickup(q.RequestId, q.Generation, q.Number, q.Delivery!.AttemptId,
                Offset(q.Delivery.AttemptId), q.Order));
        var page = results.Concat(questions).Where(p => before is null || p.Order < before)
            .OrderByDescending(p => p.Order).Take(33).ToArray();
        return new(page.Take(32).ToArray(), page.Length > 32 ? page[31].Order : null);
    }

    private static void MapLifecycle(WebApplication app, CoordinationStore store, Func<SessionLink, CancellationToken, Task>? bound) {
        app.MapPost(Prefix + "/requests/{id}/reroute", async (string id, ProviderReroute command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.Reroute(id, command, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/cancel", async (string id, CoordinationCancellation command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.Cancel(id, command, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/binding", async (string id, CoordinationSessionBinding binding,
            HttpContext http, CancellationToken ct) => {
            CoordinationValidation.Require(id == binding.RequestId, "binding-request-conflict");
            var (result, link) = await store.ExecuteAsync((engine, state) => {
                var value = engine.BindSession(binding, Caller(http));
                return (value, state.Work.TryGetValue(value.RequestId, out var work) ? SessionLineageSource.Link(work, value) : null);
            }, DateTimeOffset.UtcNow, ct);
            // The asking session started this helper. Recording it here keeps the link after the request is archived. The
            // binding is already committed, so neither a client that disconnects nor a failed write may undo or repeat it;
            // the service's periodic backfill records any link this write missed while the request is still readable.
            if (link is not null && bound is not null)
                try { await bound(link, CancellationToken.None); } catch (Exception error) when (error is not OperationCanceledException) { }
            return Results.Ok(result);
        });
        app.MapGet(Prefix + "/inbox-pickups/{session:guid}", async (Guid session, long? before, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ReadAsync(state => InboxPickups(state, Caller(http), session, before), ct)));
        app.MapGet(Prefix + "/results", async (long? afterOrder, string? provider, string? sessionId, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, state) => {
                var caller = Caller(http);
                var filtered = provider is not null || sessionId is not null;
                CoordinationValidation.Require(!filtered || caller.Role == "host" && provider is "codex" or "claude" &&
                    CoordinationValidation.Id(sessionId), "invalid-delivery-recipient");
                var page = state.ResultOutbox.Values.Where(result =>
                    state.Work.TryGetValue(result.RequestId, out var work) && ResultVisible(result, work, caller) &&
                    (caller.Role != "host" || engine.DeliveryAllowed(work)) && work.Order > Math.Max(0, afterOrder ?? 0) && result.ConsumedAtUtc is null && result.State != CoordinationEngine.Unverified &&
                    (!filtered || result.ReturnTo.MachineId == caller.MachineId && result.ReturnTo.Provider == provider &&
                        CoordinationSessions.Same(provider!, result.ReturnTo.SessionId, sessionId) && result.State is "intent" or "held"))
                    .OrderBy(result => state.Work[result.RequestId].Order).Take(17).ToArray();
                return new CoordinationResultPage(page.Take(16).ToArray(), page.Length > 16 ? state.Work[page[15].RequestId].Order : null);
            }, DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/requests/{id}/result", async (string id, HttpContext http, CancellationToken ct) =>
            await store.ExecuteAsync((_, state) => state.ResultOutbox.TryGetValue(id, out var result) &&
                state.Work.TryGetValue(id, out var work) && ResultVisible(result, work, Caller(http))
                ? Results.Ok(result) : Results.NotFound(), DateTimeOffset.UtcNow, ct));
        app.MapPost(Prefix + "/requests/{id}/result/begin", async (string id, CoordinationDeliveryIntent command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.BeginResultDelivery(id, command.Generation, command.AttemptId, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/result/receipts", async (string id, CoordinationDeliveryCommand command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.RecordResultDelivery(id, command.Generation, command.Receipt, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/result/close-unverified", async (string id, UnverifiedDisposition command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.CloseUnverified(id, command, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/result/close-paused-unverified", async (string id, PausedDisposition command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.ClosePausedUnverified(id, command, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/result/consume", async (string id, CoordinationConsumption command,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((engine, _) =>
                engine.ConsumeResult(id, command.Generation, command.ResultRef, command.Candidate, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/retirements", async (long? afterOrder, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, state) => {
                var page = state.Retirements.Values.Where(job => job.CompletedAtUtc is null &&
                    state.Work.TryGetValue(job.Binding.RequestId, out var work) && work.Order > Math.Max(0, afterOrder ?? 0) && Visible(work, Caller(http)))
                    .OrderBy(job => state.Work[job.Binding.RequestId].Order).Take(17).ToArray();
                var items = new List<CoordinationRetirement>();
                var holds = new List<CoordinationRetirementHold>();
                foreach (var job in page.Take(16)) {
                    try {
                        engine.RequireTemporaryWorker(job.Binding);
                        items.Add(job);
                    } catch (CoordinationConflictException error) when (error.Message == "binding-worker-not-temporary") {
                        holds.Add(new(job.Binding.RequestId, error.Message));
                    }
                }
                return new CoordinationRetirementPage(items.ToArray(), page.Length > 16 ? state.Work[page[15].Binding.RequestId].Order : null) {
                    Holds = holds.ToArray()
                };
            }, DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/requests/{id}/retirement", async (string id, HttpContext http, CancellationToken ct) =>
            await store.ExecuteAsync((engine, state) => {
                if (!state.Retirements.TryGetValue(id, out var job) ||
                    !state.Work.TryGetValue(id, out var work) || !Visible(work, Caller(http))) return Results.NotFound();
                engine.RequireTemporaryWorker(job.Binding);
                return Results.Ok(job);
            }, DateTimeOffset.UtcNow, ct));
        app.MapPost(Prefix + "/requests/{id}/retirement", async (string id, CoordinationRetirementReceipt receipt,
            HttpContext http, CancellationToken ct) => {
            CoordinationValidation.Require(id == receipt.Binding.RequestId, "retirement-request-conflict");
            return Results.Ok(await store.ExecuteAsync((engine, _) => engine.Retire(receipt, Caller(http)), DateTimeOffset.UtcNow, ct));
        });
        app.MapPost(Prefix + "/requests/{id}/workspace/remove", async (string id, CoordinationWorkspaceRemoval removal,
            HttpContext http, CancellationToken ct) => {
            CoordinationValidation.Require(removal.DiscardContent, "removal-not-confirmed");
            return Results.Ok(await store.ExecuteAsync((engine, _) => engine.RequestWorkspaceRemoval(id, Caller(http), removal.ReviewedRevision), DateTimeOffset.UtcNow, ct));
        });
    }
}
