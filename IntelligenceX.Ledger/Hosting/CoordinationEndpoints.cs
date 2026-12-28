using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Thin authenticated commands; all lifecycle decisions belong to the shared engine.</summary>
internal static partial class CoordinationEndpoints {
    private const string Prefix = "/api/coordination/v1";
    internal static CoordinationConfiguration Load(string path, LedgerSettings settings) {
        if (new FileInfo(path).Length > CoordinationConfiguration.MaximumConfigurationBytes)
            throw new InvalidDataException("Coordination configuration exceeds its bound.");
        var config = JsonSerializer.Deserialize<CoordinationConfiguration>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web) {
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Missing coordination configuration.");
        CoordinationValidation.Policy(config.InitialPolicy);
        if (config.DiscussionExchangeLimit is < 0 or > 12)
            throw new InvalidDataException("discussionExchangeLimit must be between 0 and 12.");
        if (config.Principals is not { Length: > 0 and <= CoordinationConfiguration.MaximumPrincipals } || config.Principals.Any(p =>
            !CoordinationValidation.Id(p.Id) || p.Role is not ("client" or "host" or "operator") || p.Token is null || p.Token.Length < 32 ||
            p.Token.Any(char.IsWhiteSpace) || p.Token == settings.ReadToken || p.Token == settings.WriteToken || p.Token == settings.OwnerToken || p.Token == settings.TopicToken ||
            p.Token == settings.ContextToken || settings.ContextSources.ContainsValue(p.Token) ||
            p.Projects is null || !p.Projects.All(CoordinationValidation.ProjectId) ||
            p.AllowRequesterEnrollment && (p.Role != "host" || p.Projects.Length == 0) ||
            // The live policy can add machines after first start; the engine checks a host's machine against it on each heartbeat.
            p.Role == "host" && !CoordinationValidation.Id(p.MachineId)) ||
            config.Principals.Select(p => p.Id).Distinct().Count() != config.Principals.Length ||
            config.Principals.Select(p => p.Token).Distinct().Count() != config.Principals.Length)
            throw new InvalidDataException("Invalid scoped coordination principals.");
        return config;
    }

    internal static CoordinationPrincipal Caller(HttpContext context) => (CoordinationPrincipal)context.Items[typeof(CoordinationPrincipal)]!;
    internal static bool OwnsRoute(PathString path) => new[] { "/updates", "/goals", "/requests", "/hosts", "/workers", "/requesters", "/policy", "/summary", "/changes", "/results", "/inbox-pickups", "/retirements", "/ask", "/questions", "/usage", "/lease-approvals", "/wakes", "/pr-watches", "/messages", "/discussions", "/images", "/imports", "/problems", "/models" }
        .Any(suffix => path.StartsWithSegments(Prefix + suffix));

    internal static async Task<bool> AuthenticateAsync(HttpContext context, string bearer, CoordinationConfiguration config,
        CoordinationStore store, Context.ProjectContextService? catalog = null) {
        var configured = config.Principals.FirstOrDefault(p => LedgerRuntime.TokenEquals(bearer, p.Token));
        // Projects the operator added live join a configured principal's own list, so a new repository needs no restart.
        // Enrolled requesters keep exactly the sources they enrolled. The list is read from committed state, without the
        // writer gate, so polling and heartbeats add no writer contention.
        var principal = configured is null
            ? await store.ExecuteAsync((engine, _) => engine.AuthenticateRequester(bearer), DateTimeOffset.UtcNow, context.RequestAborted)
            : configured.WithProjectPolicy(await store.ReadAsync(state => state.Policy, context.RequestAborted));
        if (principal is null) return false;
        if (catalog is not null) {
            var aliases = await catalog.RepositoryAliasesAsync(context.RequestAborted);
            principal = principal with {
                RepositoryAliases = aliases.Aliases, RepositoryCatalogAvailable = aliases.CatalogAvailable,
                ExplicitRepositoryProjects = aliases.ExplicitRepositoryProjects
            };
        }
        context.Items[typeof(CoordinationPrincipal)] = principal;
        return true;
    }

    private static bool Visible(CoordinationWork work, CoordinationPrincipal p) => p.Role switch {
        "operator" => true,
        "host" => work.Machine == p.MachineId,
        _ => work.Requester == p.Id && (p.RequesterId is not null || p.AllowsProject(work.Request.Checkpoint.Project))
    };

    internal static void Map(WebApplication app, CoordinationStore store, string dataDirectory,
        Func<SessionLink, CancellationToken, Task>? bound = null, Func<string, CancellationToken, Task<string?>>? loadHold = null,
        PrWatchMergeExecutor? merges = null, IReadOnlyDictionary<string, string>? bootstrapCheckoutAliases = null,
        Storage.LedgerStore? sessionReads = null, PullRequestReadinessService? readiness = null, LedgerSettings? settings = null) {
        var artifacts = new CoordinationArtifactStore(Path.Combine(dataDirectory, "coordination-results"));
        store.Archived = artifacts.ArchiveEntries;
        MapArtifacts(app, store, artifacts);
        MapRecovery(app, store, artifacts);
        MapLifecycle(app, store, bound);
        var images = new CoordinationImageStore(Path.Combine(dataDirectory, "coordination-images"));
        MapImages(app, images);
        MapAsk(app, store, artifacts, images);
        MapImports(app, store, artifacts);
        MapWakes(app, store, readiness);
        MapPrWatches(app, store, merges, readiness);
        MapThreadMessages(app, store);
        MapDiscussions(app, store, sessionReads);
        app.MapGet(Prefix + "/updates/dashboard", async (string project, HttpContext http, CancellationToken ct,
            bool? diagnose, string? request, long? after) => {
            var now = DateTimeOffset.UtcNow;
            var heartbeats = sessionReads is null ? null : await sessionReads.HeartbeatsAsync(ct);
            string Reporter(string id) {
                if (settings is null || heartbeats is null || !settings.ExpectedReporters.TryGetValue(id, out var expected))
                    return "not-configured";
                return expected.All(r => heartbeats.TryGetValue(r, out var at) && now - at <= settings.Rules.ReporterTimeout)
                    ? "healthy" : expected.Any(heartbeats.ContainsKey) ? "reporter-silent" : "not-enrolled";
            }
            return Results.Ok(await store.DashboardAsync(Caller(http), project, now, Reporter, ct, diagnose == true, request, after ?? 0));
        });
        app.MapPost(Prefix + "/updates/watch", async (ProjectWatch watch, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.WatchProjectAsync(Caller(http), watch, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/updates", async (ProjectUpdate update, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.UpdateProjectAsync(Caller(http), update, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/updates/ack", async (ProjectReceipt receipt, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.AcknowledgeProjectAsync(Caller(http), receipt, ct)));
        app.MapGet(Prefix + "/updates", async (string project, string? consumer, string? key, long? after,
            string? question, string? commit, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ProjectFeedAsync(Caller(http), project, consumer, key, after ?? 0, question, commit,
                DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/requests/checkout-project", (string project, string repository, HttpContext http) => {
            var caller = Caller(http);
            var matches = CoordinationProjects.RepositoryOwner(repository) is not null && caller.AllowsProject(repository) &&
                ((caller.RepositoryAliases ?? bootstrapCheckoutAliases)?.GetValueOrDefault(CoordinationProjects.ProjectKey(repository)) == project ||
                    caller.HasExplicitRepositoryMapping(repository, project));
            return Results.Ok(new CoordinationAcknowledgement(matches));
        });
        app.MapGet(Prefix + "/workers/{provider}/{sessionId}", async (string provider, string sessionId,
            HttpContext http, CancellationToken ct) => Results.Ok(await store.ExecuteAsync((e, _) =>
                e.WorkerStatus(provider, sessionId, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requesters", async (RequesterEnrollment enrollment, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => e.EnrollRequester(enrollment, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/goals", async (CoordinationGoalCommand command, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => e.SetGoal(command.Goal, Caller(http), command.ExpectedRevision), DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/goals/{id}", async (string id, HttpContext http, CancellationToken ct) =>
            await store.ExecuteAsync((_, s) => s.Goals.TryGetValue(id, out var goal) &&
                (goal.Owner == Caller(http).Id || Caller(http).Role == "operator") ? Results.Ok(goal) : Results.NotFound(), DateTimeOffset.UtcNow, ct));
        app.MapPost(Prefix + "/requests", async (CoordinationRequest request, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.SubmitAsync(request, Caller(http), preview: false, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/preview", async (CoordinationRequest request, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.SubmitAsync(request, Caller(http), preview: true, DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/requests", async (long? afterOrder, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, s) => {
                var p = Caller(http);
                var page = s.Work.Values.Where(w => w.Order > Math.Max(0, afterOrder ?? 0) && Visible(w, p) &&
                    (p.Role != "host" || w.State is "admitted" or "submitted" or "started" or "question" or "reconcile"))
                    .OrderBy(w => w.Order);
                return CoordinationWorkPages.Create(page);
            }, DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/requests/review-candidates", async (long? afterOrder, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => engine.ReviewCandidates(Caller(http), afterOrder ?? 0),
                DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/requests/{id}", async (string id, HttpContext http, CancellationToken ct) =>
            await store.ExecuteAsync((e, s) => {
                if (!s.Work.ContainsKey(id)) return null;
                if (!s.Work.TryGetValue(id, out var work) || !Visible(work, Caller(http))) return Results.NotFound();
                if (s.Retirements.TryGetValue(id, out var retirement)) e.RequireTemporaryWorker(retirement.Binding);
                return Results.Ok(new CoordinationRequestView(work, s.Bindings.GetValueOrDefault(id),
                    s.ResultOutbox.GetValueOrDefault(id), retirement) { Questions = e.QuestionsFor(id) });
            }, DateTimeOffset.UtcNow, ct) ??
            // A finished request that moved to the archive still answers, read-only.
            (await store.ArchivedAsync(id, ct) is { } entry && Visible(entry.Work, Caller(http))
                ? Results.Ok(new CoordinationRequestView(entry.Work, entry.Binding, entry.Result, entry.Retirement) {
                    Questions = entry.Questions.Select(question => CoordinationEngine.ProjectQuestionPickup(question, entry.Work)).ToArray()
                })
                : Results.NotFound()));
        app.MapPost(Prefix + "/requests/{id}/receipts/{stage}", async (string id, string stage, ExecutionReceipt receipt, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => {
                var work = e.Receipt(id, stage, receipt, Caller(http));
                if (stage == "terminal") RequireResultContent(work, artifacts);
                return work;
            }, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/requests/{id}/accept", async (string id, CoordinationAcceptance acceptance, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => e.Accept(id, acceptance.ResultRef, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/hosts/model-usage", async (ModelUsageSnapshot snapshot, HttpContext http, CancellationToken ct) => {
            if (Caller(http) is not { Role: "host", MachineId: { } machine }) return Results.StatusCode(403);
            if (!CoordinationStore.ValidUsage(snapshot, DateTimeOffset.UtcNow)) return Results.BadRequest();
            return await store.PublishUsageAsync(machine, snapshot, ct)
                ? Results.Ok(new CoordinationAcknowledgement(true)) : Results.StatusCode(403);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(65536));
        app.MapPost(Prefix + "/hosts/model-catalog", async (MachineModelSnapshot snapshot, HttpContext http, CancellationToken ct) => {
            if (Caller(http) is not { Role: "host", MachineId: { } machine }) return Results.StatusCode(403);
            if (!CoordinationStore.ValidModels(snapshot, DateTimeOffset.UtcNow)) return Results.BadRequest();
            return await store.PublishModelsAsync(machine, snapshot, ct)
                ? Results.Ok(new CoordinationAcknowledgement(true)) : Results.StatusCode(403);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(LedgerJson.MaximumBatchBytes));
        app.MapPost(Prefix + "/hosts", async (CoordinationHost host, HttpContext http, CancellationToken ct) => {
            // The load hold comes from the machine's own reporter, never from the host's observation.
            var hold = loadHold is null || !CoordinationValidation.Id(host?.MachineId) ? null : await loadHold(host!.MachineId, ct);
            var acknowledgement = await store.ExecuteAsync((e, state) => {
                var caller = Caller(http);
                e.ObserveHost(host! with { LoadHold = hold }, caller);
                return new CoordinationAcknowledgement(true, state.Policy.GrantSeconds) {
                    Ask = state.Policy.Ask, RenewsActiveGrants = true, AcceptsScratch = true, AcceptsObservations = true,
                    AcceptsProviderBlocks = true, PolicyRevision = state.Policy.Revision, Projects = caller.Projects,
                    RepositoryAliases = caller.RepositoryCatalogAvailable
                        ? caller.RepositoryAliases?.Where(pair => caller.AllowsProject(pair.Key))
                            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) : null,
                    ExplicitRepositoryProjects = caller.ExplicitRepositoryProjects?
                        .Where(pair => caller.HasExplicitRepositoryMapping(pair.Key, pair.Value))
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                };
            }, DateTimeOffset.UtcNow, ct);
            store.RecordPulse(host!.MachineId, DateTimeOffset.UtcNow, http.Request.Headers["X-Ledger-Version"].FirstOrDefault(),
                http.Request.Headers[ComponentBuild.Header].FirstOrDefault(),
                http.Request.Headers[CoordinationHost.DriveWarningHeader] == "1" ? host.ObservedAtUtc : null);
            return Results.Ok(acknowledgement);
        });
        // The policy narrowed to the calling host's own machine, for the local store it runs while the Ledger can't be reached.
        app.MapGet(Prefix + "/hosts/policy", async (HttpContext http, CancellationToken ct) => {
            var caller = Caller(http);
            CoordinationValidation.Require(caller.Role == "host" && caller.MachineId is not null, "policy-role-denied");
            return Results.Ok(await store.ExecuteAsync((_, s) => s.Policy with { Machines = s.Policy.Machines.Where(m => m.Id == caller.MachineId).ToArray() },
                DateTimeOffset.UtcNow, ct));
        });
        app.MapPost(Prefix + "/workers", async (CoordinationWorker worker, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => { e.ObserveWorker(worker, Caller(http)); return new { acknowledged = true }; }, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/workers/prepare", async (CoordinationWorker worker, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => { e.ObserveWorker(worker, Caller(http), requireUnassigned: true);
                return new CoordinationAcknowledgement(true); }, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/policy", async (CoordinationPolicyCommand command, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((e, _) => { e.ReplacePolicy(command.Policy, Caller(http), command.ExpectedRevision); return command.Policy; }, DateTimeOffset.UtcNow, ct)));
        app.MapPost(Prefix + "/policy/value", async (PolicyValueCommand command, HttpContext http, CancellationToken ct) =>
            Results.Ok(await store.ExecuteAsync((engine, _) => engine.SetPolicyValue(command, Caller(http)), DateTimeOffset.UtcNow, ct)));
        app.MapGet(Prefix + "/policy", async (HttpContext http, CancellationToken ct) => {
            CoordinationValidation.Require(Caller(http).Role == "operator", "policy-role-denied");
            return Results.Ok(await store.ExecuteAsync((_, s) => s.Policy, DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(Prefix + "/summary", async (string? project, HttpContext http, CancellationToken ct) => {
            if (project is not null) project = Caller(http).ProjectKey(project);
            return Results.Ok(await store.ExecuteAsync((e, s) => {
                var p = Caller(http);
                CoordinationValidation.Require(p.Role == "operator" || project is not null &&
                    (p.AllowsProject(project) || p.RequesterId is not null &&
                        s.Work.Values.Any(w => w.Requester == p.Id && p.ProjectKey(w.Request.Checkpoint.Project) == project)), "project-required-or-denied");
                return e.Summary(null, include: work => Visible(work, p) &&
                    (project is null || p.ProjectKey(work.Request.Checkpoint.Project) == project));
            }, DateTimeOffset.UtcNow, ct));
        });
        app.MapGet(Prefix + "/changes", async (long? after, HttpContext http, CancellationToken ct) => {
            var changes = await store.ChangesAsync(Math.Max(after ?? 0, 0), 100, ct);
            var p = Caller(http);
            var visible = await store.ExecuteAsync((_, s) => changes.Where(c => {
                if (p.Role == "operator") return true;
                if (c.Stage == "policy-updated" || c.Stage.StartsWith("discussion-", StringComparison.Ordinal) ||
                    c.Stage.StartsWith("thread-message-", StringComparison.Ordinal) ||
                    c.Stage.StartsWith("wake-", StringComparison.Ordinal)) return false;
                if (c.Stage is "goal-updated" or "goal-paused" or "goal-stopped")
                    return s.Goals.TryGetValue(c.RequestId, out var goal) && goal.Owner == p.Id;
                return s.Work.TryGetValue(c.RequestId, out var w) &&
                    (Visible(w, p) || s.ResultOutbox.TryGetValue(c.RequestId, out var result) && ResultVisible(result, w, p));
            }).ToArray(), DateTimeOffset.UtcNow, ct);
            return Results.Ok(new { nextCursor = changes.LastOrDefault()?.Sequence ?? after ?? 0, changes = visible });
        });
    }

}
