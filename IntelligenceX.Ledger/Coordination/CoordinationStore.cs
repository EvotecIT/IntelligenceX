using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DBAClientX;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Single-writer durable coordination journal and projection, committed before acknowledgement.</summary>
public sealed partial class CoordinationStore(string path, CoordinationPolicy initialPolicy,
    CoordinationPrincipal[]? configuredPrincipals = null) : IDisposable {
    private readonly SQLite _database = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private FileStream? _writerLease;
    private DateTimeOffset _nextDiscussionSweep;
    // A verified, offline restore has no target credentials yet. Preserve subscriptions for
    // the destination writer to check before offering any delivery.
    internal bool StagingRestore { get; init; }
    internal string? LocalAskMachine { get; init; }
    internal IReadOnlyDictionary<string, string>? LocalRepositoryAliases { get; init; }
    internal Context.ProjectContextService? ProjectContext { get; init; }

    /// <summary>Called with the requests a command moved to the archive table, after it commits and before the next
    /// command starts.</summary>
    internal Action<IReadOnlyList<CoordinationArchiveEntry>>? Archived { get; set; }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver {
            Modifiers = { OmitQuestionPickupFromLegacyProjections, OmitRepositoryOwnersFromLegacyPolicy }
        }
    };

    public async Task InitializeAsync(CancellationToken token = default) {
        CoordinationValidation.Policy(initialPolicy);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _writerLease = new FileStream(path + ".writer.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await using var db = await _database.OpenSessionAsync(path, token);
        await db.ExecuteNonQueryAsync("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS coordination_state(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_changes(sequence INTEGER PRIMARY KEY, request TEXT NOT NULL,
              stage TEXT NOT NULL, principal TEXT NOT NULL, recorded TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS coordination_changes_request ON coordination_changes(request,sequence);
            CREATE TABLE IF NOT EXISTS coordination_archive(request TEXT PRIMARY KEY, finished TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS coordination_archive_finished ON coordination_archive(finished);
            CREATE INDEX IF NOT EXISTS coordination_archive_binding ON coordination_archive(
              json_extract(json,'$.binding.provider'), replace(lower(json_extract(json,'$.binding.sessionId')),'-',''),
              json_extract(json,'$.binding.machineId'));
            CREATE TABLE IF NOT EXISTS coordination_ask_titles(request TEXT PRIMARY KEY,title TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_thread_messages(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_discussions(
              id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_retired_discussions(id TEXT PRIMARY KEY NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_pr_watches(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_pr_reviews(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_question_pickups(
              request TEXT NOT NULL, number INTEGER NOT NULL, attempt TEXT NOT NULL, json TEXT NOT NULL,
              PRIMARY KEY(request,number));
            CREATE TABLE IF NOT EXISTS coordination_repository_owners(
              id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_branch_repository_identities(
              id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_problem_history(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS coordination_problems(id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS project_watch_cycles(
              prefix TEXT PRIMARY KEY, cycle INTEGER NOT NULL, settled INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS project_watches(
              id TEXT PRIMARY KEY, ordinal INTEGER NOT NULL, project TEXT NOT NULL, name TEXT, after INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS project_entries(
              revision INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, name TEXT NOT NULL,
              author TEXT NOT NULL, observed TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(project,name));
            CREATE INDEX IF NOT EXISTS project_feed ON project_entries(project,revision);
            CREATE TABLE IF NOT EXISTS project_receipts(
              project TEXT NOT NULL, principal TEXT NOT NULL, consumer TEXT NOT NULL, revision INTEGER NOT NULL,
              updated INTEGER NOT NULL DEFAULT (unixepoch()), PRIMARY KEY(project,principal,consumer));
            CREATE TABLE IF NOT EXISTS coordination_model_catalogs(machine TEXT PRIMARY KEY, json TEXT NOT NULL);
            """, cancellationToken: token);
        await db.RunInTransactionAsync(async (tx, ct) => {
            var inserted = await tx.ExecuteNonQueryAsync("INSERT OR IGNORE INTO coordination_state(id,json) VALUES(1,@json)",
                new Dictionary<string, object?> { ["json"] = JsonSerializer.Serialize(new CoordinationState {
                    Policy = initialPolicy, ResultDeliveryAttempts = []
                }, Json) }, ct);
            if (inserted > 0) await SaveRepositoryOwnersAsync(tx, initialPolicy, ct);
            return inserted;
        }, token);
        await LoadModelCatalogsAsync(token);
        await ExecuteAsync((engine, _) => { engine.ValidateRequesterPrincipals(); return true; }, DateTimeOffset.UtcNow, token);
    }

    public Task<T> ExecuteAsync<T>(Func<CoordinationEngine, CoordinationState, T> command, DateTimeOffset now,
        CancellationToken token = default) => ExecuteAsync(null, (engine, state, _) => command(engine, state), now, token);

    internal Task<T> PrWatchAsync<T>(Func<CoordinationEngine, T> command, DateTimeOffset now, CancellationToken token) =>
        ExecuteAsync(null, (engine, _, _) => command(engine), now, token, null, includePrWatches: true);

    /// <summary>Runs a command that creates request <paramref name="requestId"/>, with that id's archive entry read in the
    /// same transaction, so an id archived meanwhile can't be taken again.</summary>
    public Task<T> ExecuteAsync<T>(string? requestId, Func<CoordinationEngine, CoordinationState, CoordinationArchiveEntry?, T> command,
        DateTimeOffset now, CancellationToken token = default) =>
        ExecuteAsync(requestId, command, now, token, null);

    internal Task<CoordinationWork> SubmitAsync(CoordinationRequest request, CoordinationPrincipal caller, bool preview,
        DateTimeOffset now, CancellationToken token) =>
        ExecuteAsync(request?.Id, (engine, state, archived) => {
            if (!preview) return engine.Submit(request!, caller, archived);
            var copy = JsonSerializer.Deserialize<CoordinationState>(JsonSerializer.Serialize(state, Json), Json)!;
            copy.Policy.AllowedRepositoryOwners = state.Policy.AllowedRepositoryOwners.ToArray();
            copy.BranchRepositoryIdentities = new(state.BranchRepositoryIdentities, StringComparer.Ordinal);
            return new CoordinationEngine(copy, now, configuredPrincipals) {
                ArchivedDependencies = engine.ArchivedDependencies, RepositoryAliases = engine.RepositoryAliases,
                ExplicitRepositoryProjects = engine.ExplicitRepositoryProjects,
                RepositoryCatalogAvailable = engine.RepositoryCatalogAvailable, ModelCatalogs = engine.ModelCatalogs
            }
                .Submit(request!, caller, archived);
        }, now, token, null, request?.Dependencies);

    internal Task<CoordinationThreadMessageStatus> ThreadMessageAsync(string id,
        Func<CoordinationEngine, bool, CoordinationThreadMessageStatus> command, DateTimeOffset now, CancellationToken token) =>
        ExecuteAsync(null, (engine, _, _) => command(engine, engine.ThreadMessageIdRetired), now, token, null, messageId: id);

    /// <summary>The display title an ask was submitted with, if any.</summary>
    internal async Task<string?> AskTitleAsync(string requestId, CancellationToken token = default) {
        await using var db = await _database.OpenSessionAsync(path, token);
        return await db.ExecuteScalarAsync("SELECT title FROM coordination_ask_titles WHERE request=@request",
            new Dictionary<string, object?> { ["request"] = requestId }, cancellationToken: token) as string;
    }

    /// <summary>Records a request a machine finished in its local store, with its title. <paramref name="write"/> stores its
    /// result files once the import is accepted and before it commits, so a refused import writes nothing.</summary>
    internal Task<CoordinationAcknowledgement> ImportAsync(CoordinationArchiveEntry entry, string? title, CoordinationPrincipal caller,
        Action write, DateTimeOffset now, CancellationToken token) {
        var trimmed = title?.Trim();
        CoordinationValidation.Require(title is null || trimmed is { Length: > 0 and <= 120 } && !trimmed.Any(char.IsControl), "invalid-display-title");
        return ExecuteAsync(entry.RequestId, (engine, _, archived) => {
            var acknowledgement = engine.Import(entry, caller, archived);
            if (archived is null) write();
            return acknowledgement;
        }, now, token, trimmed);
    }

    internal Task<CoordinationWork> AskAsync(CoordinationAsk ask, CoordinationPrincipal caller, DateTimeOffset now, CancellationToken token,
        string? previousResult = null, bool recoverOnly = false) {
        var title = AskTitle(ask);
        return ExecuteAsync(ask?.Id, (engine, state, archived) => {
            CoordinationValidation.Require(!recoverOnly || state.Work.ContainsKey(ask!.Id) || archived?.RequestId == ask!.Id,
                "shared-claude-job-inbox");
            return engine.Ask(ask!, caller, archived, previousResult);
        }, now, token, title,
            checkLegacyImport: ask?.MachineId is null);
    }

    private static string? AskTitle(CoordinationAsk? ask) {
        var title = ask?.DisplayTitle?.Trim();
        CoordinationValidation.Require(ask?.DisplayTitle is null || title is { Length: > 0 and <= 120 } &&
            !title.Any(char.IsControl), "invalid-display-title");
        return title;
    }

    /// <summary>Runs the ask's admission on a copy of the state, without housekeeping, so nothing is written.
    /// <paramref name="imageExists"/> checks a new ask's image ids as the ask endpoint does.</summary>
    internal async Task<CoordinationAskPreview> PreviewAskAsync(CoordinationAsk ask, CoordinationPrincipal caller, DateTimeOffset now,
        CancellationToken token, string? previousResult = null, Func<string, bool>? imageExists = null) {
        // The title is checked as the ask would check it, and against the saved one when the id is already recorded.
        var title = AskTitle(ask);
        return await ExecuteAsync(ask?.Id, (engine, state, archived) => {
            CoordinationValidation.Require(state.Work.ContainsKey(ask!.Id) || archived is not null || ask.Images is null ||
                imageExists is null || ask.Images.All(imageExists), "ask-image-unknown");
            var copy = JsonSerializer.Deserialize<CoordinationState>(JsonSerializer.Serialize(state, Json), Json)!;
            copy.Policy.AllowedRepositoryOwners = state.Policy.AllowedRepositoryOwners.ToArray();
            copy.BranchRepositoryIdentities = new(state.BranchRepositoryIdentities, StringComparer.Ordinal);
            var preview = new CoordinationEngine(copy, now, configuredPrincipals) {
                ArchivedDependencies = engine.ArchivedDependencies, RepositoryAliases = engine.RepositoryAliases,
                ExplicitRepositoryProjects = engine.ExplicitRepositoryProjects, RepositoryCatalogAvailable = engine.RepositoryCatalogAvailable,
                LocalAskMachine = engine.LocalAskMachine, ArchivedImportMachine = engine.ArchivedImportMachine, ModelCatalogs = engine.ModelCatalogs
            };
            var work = preview.Ask(ask!, caller, archived, previousResult);
            // An id the Ledger already holds returns that ask as it was recorded.
            return (preview.LastAskPreview ?? new CoordinationAskPreview(work.Request.RequiredProvider ?? work.Provider ?? "unknown", "recorded",
                work.Request.Capability, work.Request.MachineId ?? work.Machine, work.Request.Helper?.Model, "recorded",
                work.Request.Helper?.Effort, "recorded")) with { Blocker = work.Blocker };
        }, now, token, title, checkLegacyImport: ask?.MachineId is null, preview: true);
    }

    private async Task<T> ExecuteAsync<T>(string? requestId, Func<CoordinationEngine, CoordinationState, CoordinationArchiveEntry?, T> command,
        DateTimeOffset now, CancellationToken token, string? askTitle, string[]? dependencyIds = null, string? messageId = null,
        bool checkLegacyImport = false, bool includePrWatches = false, string? discussionId = null, string? discussionBudget = null,
        bool preview = false, WatchRegistration? projectWatch = null, bool checkProjectWatches = false) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        var aliases = ProjectContext is null ? null : await ProjectContext.RepositoryAliasesAsync(token);
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            List<CoordinationArchiveEntry>? archived = null;
            var sweep = !preview && discussionId == null && now >= _nextDiscussionSweep;
            var committed = await db.RunInTransactionAsync(async (tx, ct) => {
                var (state, value, migrateOwners, discussions) = await ReadProjectionAsync(tx, ct);
                var policyRevision = state.Policy.Revision;
                var branchIdentitiesJson = await tx.ExecuteScalarAsync("SELECT json FROM coordination_branch_repository_identities WHERE id=1",
                    cancellationToken: ct) as string ?? "{}";
                state.BranchRepositoryIdentities = JsonSerializer.Deserialize<Dictionary<string, string>>(branchIdentitiesJson, Json)!;
                var problemsJson = await tx.ExecuteScalarAsync("SELECT json FROM coordination_problems WHERE id=1",
                    cancellationToken: ct) as string ?? "{}";
                state.Problems = JsonSerializer.Deserialize<Dictionary<string, LedgerProblem>>(problemsJson, Json)!;
                var historyJson = await tx.ExecuteScalarAsync("SELECT json FROM coordination_problem_history WHERE id=1",
                    cancellationToken: ct) as string ?? "{}";
                state.ProblemHistory = JsonSerializer.Deserialize<Dictionary<string, ProblemHistory>>(historyJson, Json)!;
                await LoadQuestionPickupsAsync(tx, state, ct);
                var messageState = await tx.ExecuteScalarAsync("SELECT json FROM coordination_thread_messages WHERE id=1",
                    cancellationToken: ct) as string ?? "{}";
                state.ThreadMessages = JsonSerializer.Deserialize<Dictionary<string, CoordinationWake>>(messageState, Json)!;
                var watchState = includePrWatches ? await tx.ExecuteScalarAsync("SELECT json FROM coordination_pr_watches WHERE id=1",
                    cancellationToken: ct) as string ?? "{}" : null;
                if (watchState is not null)
                    state.PrWatches = JsonSerializer.Deserialize<Dictionary<string, PrWatchEntry>>(watchState, Json)!;
                const string readReviewState = "SELECT json FROM coordination_pr_reviews WHERE id=1";
                string? reviewState = null;
                if (includePrWatches) {
                    reviewState = await tx.ExecuteScalarAsync(readReviewState, cancellationToken: ct) as string ?? "{}";
                    state.PrReviews = JsonSerializer.Deserialize<Dictionary<string, PrWatchReview>>(reviewState, Json)!;
                    var archivedIds = state.PrReviews.Values.Where(review => !state.Work.ContainsKey(review.RequestId))
                        .Select(review => review.RequestId).ToArray();
                    if (archivedIds.Length != 0) {
                        var storedReviewRows = await tx.QueryAsListAsync("""
                            SELECT request,json_extract(json,'$.work.state'),json_extract(json,'$.work.resultRef'),
                              CASE WHEN json_extract(json,'$.work.request.readOnly') = 1
                                THEN json_extract(json,'$.work.request.checkpoint.pullRequest') END,
                              json_extract(json,'$.work.request.checkpoint.nextActionRef'),
                              json_extract(json,'$.work.request.checkpoint.project')
                            FROM coordination_archive
                            WHERE request IN (SELECT value FROM json_each(@reviews))
                            """, row => (Id: row.GetString(0), State: row.GetString(1),
                                Result: row.IsDBNull(2) ? null : row.GetString(2),
                                Url: row.IsDBNull(3) ? null : row.GetString(3),
                                Reference: row.IsDBNull(4) ? null : row.GetString(4),
                                Project: row.IsDBNull(5) ? null : row.GetString(5)),
                            new Dictionary<string, object?> { ["reviews"] = JsonSerializer.Serialize(archivedIds) }, cancellationToken: ct);
                        foreach (var archivedReview in storedReviewRows) {
                            if (!state.PrReviews.TryGetValue(archivedReview.Id, out var review)) continue;
                            if (archivedReview.Reference == WatchedReviewSource.Reference(review.BaseCommit) && archivedReview.Url is { } url) {
                                state.ArchivedPrReviewTargets[archivedReview.Id] = url;
                                if (archivedReview.Project is { } project) state.ArchivedPrReviewProjects[archivedReview.Id] = project;
                            }
                            if (review.State is not ("succeeded" or "failed" or "cancelled"))
                                state.PrReviews[archivedReview.Id] = review with { State = archivedReview.State, ResultRef = archivedReview.Result };
                        }
                    }
                }
                // Earlier versions stored the approver but only the append-only journal dated that decision.
                foreach (var (id, retirement) in state.Retirements) {
                    if (retirement.CompletedAtUtc != null || retirement.ApprovedAtUtc != null ||
                        !retirement.Evidence.TryGetValue(CoordinationRetirement.RemovalRequested, out var owner)) continue;
                    if (await tx.ExecuteScalarAsync("""
                        SELECT json FROM coordination_changes WHERE request=@id AND stage='retirement-removal-requested'
                        ORDER BY sequence DESC LIMIT 1
                        """, new Dictionary<string, object?> { ["id"] = id }, cancellationToken: ct) is string approval &&
                        JsonSerializer.Deserialize<CoordinationChange>(approval, Json) is { } change &&
                        change.RequestId == id && change.Generation == retirement.Binding.Generation &&
                        change.Principal == owner && change.EvidenceRef == owner)
                        state.Retirements[id] = retirement with { ApprovedAtUtc = change.AtUtc };
                }
                if (state.ResultDeliveryAttempts is null) {
                    // Legacy projections retain only the latest attempt. The journal retains every send identity.
                    var sends = await tx.QueryAsListAsync("SELECT json FROM coordination_changes WHERE stage='result-sending' ORDER BY sequence",
                        r => JsonSerializer.Deserialize<CoordinationChange>(r.GetString(0), Json)!, cancellationToken: ct);
                    var sendsByResult = sends.ToLookup(c => (c.RequestId, c.Generation));
                    state.ResultDeliveryAttempts = [];
                    foreach (var outbox in state.ResultOutbox.Values) {
                        var ids = sendsByResult[(outbox.RequestId, outbox.Generation)]
                            .Select(c => c.EvidenceRef).OfType<string>().ToHashSet(StringComparer.Ordinal);
                        if (outbox.AttemptId is { } latest) ids.Add(latest);
                        state.ResultDeliveryAttempts[outbox.RequestId] = new(outbox.Generation, ids);
                    }
                }
                CoordinationArchiveEntry? archivedEntry = null;
                if (requestId is not null && await tx.ExecuteScalarAsync("SELECT json FROM coordination_archive WHERE request=@request",
                    new Dictionary<string, object?> { ["request"] = requestId }, cancellationToken: ct) is string archivedJson) {
                    archivedEntry = JsonSerializer.Deserialize<CoordinationArchiveEntry>(archivedJson, Json);
                    if (archivedEntry is not null)
                        archivedEntry = (await LoadArchivedPickupsAsync(tx, [archivedEntry], ct))[0];
                }
                string? importedMachine = null;
                if (checkLegacyImport && archivedEntry?.Work is { Request.MachineId: not null } archivedWork &&
                    archivedWork.Stages?.ContainsKey(CoordinationEngine.LocalSelectorPreserved) != true &&
                    await tx.ExecuteScalarAsync("SELECT json FROM coordination_changes WHERE request=@request AND stage='imported' LIMIT 1",
                        new Dictionary<string, object?> { ["request"] = requestId }, cancellationToken: ct) is string importedJson &&
                    JsonSerializer.Deserialize<CoordinationChange>(importedJson, Json)?.EvidenceRef is { } source &&
                    source.StartsWith("local:", StringComparison.Ordinal))
                    importedMachine = source["local:".Length..];
                var archivedDependencies = new Dictionary<string, CoordinationWork>(StringComparer.Ordinal);
                foreach (var id in (dependencyIds ?? []).Take(64).Distinct(StringComparer.Ordinal)
                    .Where(id => CoordinationValidation.Id(id) && !state.Work.ContainsKey(id))) {
                    if (await tx.ExecuteScalarAsync("SELECT json FROM coordination_archive WHERE request=@request",
                        new Dictionary<string, object?> { ["request"] = id }, cancellationToken: ct) is string dependencyJson &&
                        JsonSerializer.Deserialize<CoordinationArchiveEntry>(dependencyJson, Json) is { } dependency)
                        archivedDependencies.Add(id, dependency.Work);
                }
                var messageRetired = CoordinationValidation.Id(messageId) && !state.ThreadMessages.ContainsKey(messageId!) &&
                    await tx.ExecuteScalarAsync("SELECT 1 FROM coordination_changes WHERE request=@request AND stage='thread-message-accepted' LIMIT 1",
                        new Dictionary<string, object?> { ["request"] = messageId }, cancellationToken: ct) is not null;
                var engine = new CoordinationEngine(state, now, configuredPrincipals) {
                    ExchangeLimit = DiscussionExchangeLimit,
                    PriorExchanges = discussionBudget == null ? 0 : Convert.ToInt32(await tx.ExecuteScalarAsync(
                        "SELECT COUNT(*) FROM coordination_changes WHERE request=@budget AND stage='discussion-notice'",
                        new Dictionary<string, object?> { ["budget"] = discussionBudget }, ct), System.Globalization.CultureInfo.InvariantCulture),
                    DiscussionIdRetired = discussionId is not null &&
                        await tx.ExecuteScalarAsync("SELECT 1 FROM coordination_retired_discussions WHERE id=@id",
                            new Dictionary<string, object?> { ["id"] = discussionId }, ct) is not null,
                    ArchivedDependencies = archivedDependencies, LocalAskMachine = LocalAskMachine, ArchivedImportMachine = importedMachine,
                    ThreadMessageIdRetired = messageRetired, RepositoryAliases = aliases?.Aliases ?? LocalRepositoryAliases,
                    ExplicitRepositoryProjects = aliases?.ExplicitRepositoryProjects,
                    RepositoryCatalogAvailable = aliases?.CatalogAvailable ?? (LocalAskMachine is null),
                    ModelCatalogs = ModelCatalogs(now)
                };
                if (!preview && !StagingRestore && (checkProjectWatches || state.PendingProjectWatches is not null))
                    await CheckProjectWatchesAsync(tx, state, engine, checkProjectWatches, ct);
                if (sweep && discussions != "{}") engine.SweepDiscussions();
                // A preview runs on its own copy and leaves the live state, and so every row written from it, unchanged.
                if (!preview) engine.PreserveBranchRepositoryIdentities();
                var alreadyRequested = requestId is not null && (archivedEntry is not null || state.Work.ContainsKey(requestId));
                if (projectWatch is not null && !state.Wakes.ContainsKey(projectWatch.Id))
                    await CheckWatchCycleAsync(tx, projectWatch, ct);
                var result = command(engine, state, archivedEntry);
                if (projectWatch is not null && result is CoordinationWake { State: "waiting" } watch) {
                    await SaveProjectWatchAsync(tx, watch, projectWatch.Watch, ct);
                    (state.PendingProjectWatches ??= []).TryAdd(watch.Id, new());
                }
                if (state.PendingProjectWatches is { } pendingWatches) {
                    foreach (var id in pendingWatches.Keys.ToArray()) {
                        if (state.Wakes.TryGetValue(id, out var item) && item.State is not ("delivered" or "cancelled" or "refused"))
                            continue;
                        await RecordWatchCycleAsync(tx, id, settled: item is not null, ct);
                        // Retire authorization and the compatibility marker in the same transaction. An
                        // ordinary wake may reuse this id as soon as the old wake passes retention.
                        await tx.ExecuteNonQueryAsync("DELETE FROM project_watches WHERE id=@id",
                            new Dictionary<string, object?> { ["id"] = id }, ct);
                        pendingWatches.Remove(id);
                    }
                    if (pendingWatches.Count == 0) state.PendingProjectWatches = null;
                }

                if (askTitle is not null) {
                    var args = new Dictionary<string, object?> { ["request"] = requestId, ["title"] = askTitle };
                    if (alreadyRequested) {
                        var existing = await tx.ExecuteScalarAsync("SELECT title FROM coordination_ask_titles WHERE request=@request",
                            new Dictionary<string, object?> { ["request"] = requestId }, ct);
                        CoordinationValidation.Require(existing as string == askTitle, "request-id-conflict");
                    } else if (!preview) await tx.ExecuteNonQueryAsync("INSERT INTO coordination_ask_titles(request,title) VALUES(@request,@title)", args, ct);
                }
                var updated = JsonSerializer.Serialize(state, Json);
                if (updated != value && !preview) await tx.ExecuteNonQueryAsync("UPDATE coordination_state SET json=@json WHERE id=1",
                    new Dictionary<string, object?> { ["json"] = updated }, ct);
                if (migrateOwners || state.Policy.Revision != policyRevision) await SaveRepositoryOwnersAsync(tx, state.Policy, ct);
                var branchIdentities = JsonSerializer.Serialize(state.BranchRepositoryIdentities, Json);
                if (branchIdentities != branchIdentitiesJson)
                    await tx.ExecuteNonQueryAsync("""
                        INSERT INTO coordination_branch_repository_identities(id,json) VALUES(1,@json)
                        ON CONFLICT(id) DO UPDATE SET json=excluded.json
                        """, new Dictionary<string, object?> { ["json"] = branchIdentities }, ct);
                var problems = JsonSerializer.Serialize(state.Problems, Json);
                if (problems != problemsJson)
                    await tx.ExecuteNonQueryAsync("""
                        INSERT INTO coordination_problems(id,json) VALUES(1,@json)
                        ON CONFLICT(id) DO UPDATE SET json=excluded.json
                        """, new Dictionary<string, object?> { ["json"] = problems }, ct);
                var history = JsonSerializer.Serialize(state.ProblemHistory, Json);
                if (history != historyJson) await tx.ExecuteNonQueryAsync(
                    "INSERT OR REPLACE INTO coordination_problem_history(id,json) VALUES(1,@json)",
                    new Dictionary<string, object?> { ["json"] = history }, ct);
                var updatedMessages = JsonSerializer.Serialize(state.ThreadMessages, Json);
                if (updatedMessages != messageState) await tx.ExecuteNonQueryAsync(
                    "INSERT OR REPLACE INTO coordination_thread_messages(id,json) VALUES(1,@json)",
                    new Dictionary<string, object?> { ["json"] = updatedMessages }, ct);
                if (state.DiscussionProjection.IsValueCreated)
                    await SaveDiscussionsAsync(tx, state, discussions, ct);
                if (watchState is not null && JsonSerializer.Serialize(state.PrWatches, Json) is { } updatedWatches && updatedWatches != watchState)
                    await tx.ExecuteNonQueryAsync("INSERT OR REPLACE INTO coordination_pr_watches(id,json) VALUES(1,@json)",
                        new Dictionary<string, object?> { ["json"] = updatedWatches }, ct);
                var archivedReviews = engine.Archived.Where(entry => WatchedReviewSource.BaseCommit(entry.Work.Request) is not null).ToArray();
                if (archivedReviews.Length > 0 && reviewState is null) {
                    reviewState = await tx.ExecuteScalarAsync(readReviewState, cancellationToken: ct) as string ?? "{}";
                    state.PrReviews = JsonSerializer.Deserialize<Dictionary<string, PrWatchReview>>(reviewState, Json)!;
                }
                foreach (var entry in archivedReviews)
                    if (state.PrReviews.TryGetValue(entry.RequestId, out var review))
                        state.PrReviews[entry.RequestId] = review with { State = entry.Work.State, ResultRef = entry.Work.ResultRef };
                if (reviewState is not null && JsonSerializer.Serialize(state.PrReviews, Json) is { } updatedReviews && updatedReviews != reviewState)
                    await tx.ExecuteNonQueryAsync("INSERT OR REPLACE INTO coordination_pr_reviews(id,json) VALUES(1,@json)",
                        new Dictionary<string, object?> { ["json"] = updatedReviews }, ct);
                foreach (var entry in engine.Archived) await tx.ExecuteNonQueryAsync(
                    "INSERT OR REPLACE INTO coordination_archive(request,finished,json) VALUES(@request,@finished,@json)",
                    new Dictionary<string, object?> { ["request"] = entry.RequestId, ["finished"] = entry.FinishedAtUtc.UtcDateTime.ToString("O"),
                        ["json"] = JsonSerializer.Serialize(entry, Json) }, ct);
                await SaveQuestionPickupsAsync(tx, engine.QuestionPickupChanges.Values, ct);
                await SaveQuestionPickupsAsync(tx, engine.Archived.SelectMany(entry => entry.Questions)
                    .Where(question => question.Pickup is not null), ct);
                foreach (var change in engine.Changes) await tx.ExecuteNonQueryAsync("""
                    INSERT INTO coordination_changes(sequence,request,stage,principal,recorded,json)
                    VALUES(@sequence,@request,@stage,@principal,@recorded,@json)
                    """, new Dictionary<string, object?> {
                        ["sequence"] = change.Sequence, ["request"] = change.RequestId, ["stage"] = change.Stage,
                        ["principal"] = change.Principal, ["recorded"] = change.AtUtc.ToString("O"),
                        ["json"] = JsonSerializer.Serialize(change, Json)
                    }, ct);
                archived = engine.Archived;
                return result;
            }, token);
            if (sweep) _nextDiscussionSweep = now.AddMinutes(5);
            if (archived is { Count: > 0 }) Archived?.Invoke(archived);
            return committed;
        } finally { _gate.Release(); }
    }

    /// <summary>Read recent inventory and aggregate blocked work without exposing task details.</summary>
    internal async Task<Dictionary<string, (ScratchSummary? Scratch, string? ClaudeApp, QueueImpact[]? Blocked)>> ReadObservationsAsync(DateTimeOffset now, CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("""
            SELECT host.value, json_extract(state.json, '$.policy.grantSeconds')
            FROM coordination_state state
            JOIN json_each(state.json, '$.hosts') host
            JOIN json_each(state.json, '$.policy.machines') enrolled ON json_extract(enrolled.value, '$.id') = host.key
            WHERE state.id=1
            """, row => (Host: JsonSerializer.Deserialize<CoordinationHost>(row.GetString(0), Json)!,
                GrantSeconds: row.GetInt32(1)), cancellationToken: token);
        var blocked = await db.QueryAsListAsync("""
            SELECT json_extract(item.value, '$.blocker.machine'), json_extract(item.value, '$.blocker.provider'),
                json_extract(item.value, '$.requestedAtUtc'), json_extract(item.value, '$.blocker.recovery')
            FROM coordination_state state JOIN json_each(state.json, '$.work') item
            WHERE state.id=1 AND json_extract(item.value, '$.state')='queued'
                AND json_extract(item.value, '$.blocker.needsAction')=1
                AND json_extract(item.value, '$.blocker.provider') IN ('codex','claude')
                AND json_extract(item.value, '$.blocker.machine') IS NOT NULL
            ORDER BY json_extract(item.value, '$.order')
            """, row => (Machine: row.GetString(0), Provider: row.GetString(1),
                At: DateTimeOffset.Parse(row.GetString(2), System.Globalization.CultureInfo.InvariantCulture),
                Recovery: row.GetString(3)), cancellationToken: token);
        var impacts = blocked.GroupBy(b => b.Machine).ToDictionary(group => group.Key, group =>
            group.GroupBy(b => b.Provider).Select(g => new QueueImpact(g.Key, g.Count(), g.Min(b => b.At), g.First().Recovery)).ToArray());
        var samples = new Dictionary<string, (ScratchSummary?, string?, QueueImpact[]?)>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (CoordinationEngine.AgentStatus(row.Host, row.GrantSeconds, now) is { State: "healthy" } status)
                samples[row.Host.MachineId] = (status.Scratch, row.Host.ClaudeApp, impacts.GetValueOrDefault(row.Host.MachineId));
        return samples;
    }

    internal async Task<MachineAgentStatus> ReadAgentStatusAsync(string machine, DateTimeOffset now, CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("""
            SELECT host.value, json_extract(state.json, '$.policy.grantSeconds')
            FROM coordination_state state
            JOIN json_each(state.json, '$.policy.machines') enrolled ON json_extract(enrolled.value, '$.id') = @machine
            LEFT JOIN json_each(state.json, '$.hosts') host ON host.key = @machine
            WHERE state.id=1
            """, row => (Host: row.IsDBNull(0) ? null : JsonSerializer.Deserialize<CoordinationHost>(row.GetString(0), Json),
                GrantSeconds: row.GetInt32(1)), new Dictionary<string, object?> { ["machine"] = machine }, cancellationToken: token);
        if (rows.Count == 0) return CoordinationEngine.AgentStatus(null, null, now);
        var host = rows[0].Host;
        if (host is not null && _pulses.GetValueOrDefault(machine).DriveWarning == host.ObservedAtUtc)
            host = host with { DriveNotResponding = true };
        return CoordinationEngine.AgentStatus(host, rows[0].GrantSeconds, now);
    }

    /// <summary>Reads the committed projection without waiting for a command in progress.</summary>
    public async Task<T> ReadAsync<T>(Func<CoordinationState, T> read, CancellationToken token = default) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        await using var db = await _database.OpenSessionAsync(path, token);
        return read(await ReadStateAsync(db, token));
    }

    internal async Task<CodexArchiveGuard> CodexArchiveGuardAsync(CoordinationPrincipal caller, Guid threadId, CancellationToken token) {
        if (_writerLease is null) throw new InvalidOperationException("Coordination store has not initialized.");
        await using var db = await _database.OpenSessionAsync(path, token);
        // The separate pickup table can change independently of the legacy JSON projections.
        return await db.RunInTransactionAsync(SQLiteTransactionMode.Deferred,
            (tx, ct) => ReadArchiveGuardAsync(tx, caller, threadId, ct), token);
    }

    private static async Task<CodexArchiveGuard> ReadArchiveGuardAsync(SQLiteAsyncSession db, CoordinationPrincipal caller,
        Guid threadId, CancellationToken token) {
        var projections = await db.QueryAsListAsync("""
            SELECT json,
                COALESCE((SELECT json FROM coordination_thread_messages WHERE id=1), '{}'),
                COALESCE((SELECT json FROM coordination_pr_watches WHERE id=1), '{}'),
                COALESCE((SELECT json FROM coordination_discussions WHERE id=1), '{}')
            FROM coordination_state WHERE id=1
            """, row => (State: row.GetString(0), Messages: row.GetString(1), Watches: row.GetString(2), Discussions: row.GetString(3)), cancellationToken: token);
        var snapshot = projections.Single();
        var state = JsonSerializer.Deserialize<CoordinationState>(snapshot.State, Json)
            ?? throw new InvalidDataException("Coordination projection is unavailable.");
        state.ThreadMessages = JsonSerializer.Deserialize<Dictionary<string, CoordinationWake>>(snapshot.Messages, Json)
            ?? throw new InvalidDataException("Thread message projection is unavailable.");
        state.PrWatches = JsonSerializer.Deserialize<Dictionary<string, PrWatchEntry>>(snapshot.Watches, Json)
            ?? throw new InvalidDataException("PR watch projection is unavailable.");
        state.DiscussionProjection = new(() => ReadDiscussions(snapshot.Discussions));
        // The journal is append-only. Bound the evidence to the same committed projection read above.
        var requests = state.Questions.Values.Where(q => q.Kind == "notice" && q.Pickup?.TurnId == null &&
            q.Delivery?.Stage == "uncertain" && state.Work.TryGetValue(q.RequestId, out var work) &&
            work.Request.ReturnTo is { Provider: "codex" } recipient && recipient.MachineId == caller.MachineId &&
            Guid.TryParse(recipient.SessionId, out var session) && session == threadId)
            .Select(q => q.RequestId).Distinct(StringComparer.Ordinal).ToArray();
        if (requests.Length == 0) return CoordinationEngine.CodexArchiveGuardFor(state, caller, threadId);
        await LoadQuestionPickupsAsync(db, state, token, requests);
        var receipts = await db.QueryAsListAsync("""
            SELECT json FROM coordination_changes
            WHERE request IN (SELECT value FROM json_each(@requests)) AND stage='question-uncertain' AND sequence<=@sequence
            """, row => JsonSerializer.Deserialize<CoordinationChange>(row.GetString(0), Json)!,
            new Dictionary<string, object?> { ["requests"] = JsonSerializer.Serialize(requests, Json), ["sequence"] = state.Sequence },
            cancellationToken: token);
        return CoordinationEngine.CodexArchiveGuardFor(state, caller, threadId, receipts.ToLookup(c => c.RequestId));
    }

    private async Task<CoordinationState> ReadStateAsync(SQLiteAsyncSession db, CancellationToken token) =>
        (await ReadProjectionAsync(db, token)).State;

    /// <summary>One archived request, or null.</summary>
    public async Task<CoordinationArchiveEntry?> ArchivedAsync(string requestId, CancellationToken token = default) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var value = await db.ExecuteScalarAsync("SELECT json FROM coordination_archive WHERE request=@request",
            new Dictionary<string, object?> { ["request"] = requestId }, cancellationToken: token);
        if (value is not string json || JsonSerializer.Deserialize<CoordinationArchiveEntry>(json, Json) is not { } entry)
            return null;
        return (await LoadArchivedPickupsAsync(db, [entry], token))[0];
    }

    /// <summary>The most entries <see cref="ArchivedSinceAsync"/> returns at once.</summary>
    internal const int ArchivePageSize = 10000;

    /// <summary>Archived requests that finished at or after a time, oldest first, at most <see cref="ArchivePageSize"/>.</summary>
    public Task<CoordinationArchiveEntry[]> ArchivedSinceAsync(DateTimeOffset since, CancellationToken token = default) =>
        ArchivePageAsync(since, "", token);

    internal async Task<CoordinationArchiveEntry[]> ArchivePageAsync(DateTimeOffset since, string afterId, CancellationToken token) {
        await using var db = await _database.OpenSessionAsync(path, token);
        var rows = await db.QueryAsListAsync("SELECT json FROM coordination_archive WHERE (finished,request) > (@since,@after) ORDER BY finished,request LIMIT 10000",
            r => JsonSerializer.Deserialize<CoordinationArchiveEntry>(r.GetString(0), Json)!,
            new Dictionary<string, object?> { ["since"] = since.UtcDateTime.ToString("O"), ["after"] = afterId }, cancellationToken: token);
        return await LoadArchivedPickupsAsync(db, rows, token);
    }

    internal sealed record WorkAsk(SessionAskStep Step, string HelperMachine, string RequesterMachine, string? Title,
        bool ResultPublished, DateTimeOffset? QuestionAtUtc = null, DateTimeOffset? ResumedAtUtc = null) {
        internal bool Finished => ResultPublished || Step.State is "succeeded" or "failed" or "cancelled" ||
            Step.Stages.ContainsKey("terminal");
    }

    /// <summary>Reads live and archived bindings for the requested native identities. The archive index also finds
    /// helpers whose first lineage edge came from the native reporter before the binding was recorded.</summary>
    internal async Task<WorkAsk[]> WorkAsksAsync(HashSet<(string Machine, string Provider, Guid Session)> active,
        HashSet<(string Machine, string Provider, Guid Session)> candidates, CancellationToken token) {
        if (active.Count == 0 && candidates.Count == 0) return [];
        await using var db = await _database.OpenSessionAsync(path, token);
        return await db.RunInTransactionAsync(SQLiteTransactionMode.Deferred, async (tx, ct) => {
            var state = await ReadStateAsync(tx, ct);
            var live = state.Bindings.Values.Where(binding => Guid.TryParse(binding.SessionId, out var session) &&
                (active.Contains((binding.MachineId, binding.Provider, session)) || candidates.Contains((binding.MachineId, binding.Provider, session))) &&
                state.Work.TryGetValue(binding.RequestId, out var work) && !work.Request.ReuseSession && work.Request.ReturnTo is not null).ToArray();
            var display = await tx.QueryAsListAsync("""
                SELECT requested.value,titles.title,(
                    SELECT recorded FROM coordination_changes
                    WHERE request=requested.value AND stage='question-resumed' ORDER BY sequence DESC LIMIT 1)
                FROM json_each(@requests) requested
                LEFT JOIN coordination_ask_titles titles ON titles.request=requested.value
                """, row => (Request: row.GetString(0), Title: row.IsDBNull(1) ? null : row.GetString(1),
                    Resumed: row.IsDBNull(2) ? (DateTimeOffset?)null :
                        DateTimeOffset.Parse(row.GetString(2), System.Globalization.CultureInfo.InvariantCulture)),
                new Dictionary<string, object?> { ["requests"] = JsonSerializer.Serialize(live.Select(binding => binding.RequestId)) },
                cancellationToken: ct);
            var byRequest = display.ToDictionary(row => row.Request, StringComparer.Ordinal);
            var questions = state.Questions.Values.Where(question => question.Kind == "question" && question.State != "resumed")
                .ToLookup(question => (question.RequestId, question.Generation));
            var archived = candidates.Count == 0 ? [] : await ReadArchivedWorkAsksAsync(tx, candidates, ct);
            return live.Select(binding => {
                var work = state.Work[binding.RequestId];
                var requester = work.Request.ReturnTo!;
                var details = byRequest[work.Request.Id];
                return new WorkAsk(new(work.Request.Id, requester.Provider, requester.SessionId, binding.Provider, binding.SessionId,
                    work.State, work.RequestedAtUtc, work.Stages ?? []), binding.MachineId, requester.MachineId,
                    details.Title, state.ResultOutbox.ContainsKey(work.Request.Id),
                    questions[(binding.RequestId, binding.Generation)].MaxBy(question => question.Number)?.AskedAtUtc, details.Resumed);
            }).Concat(archived).ToArray();
        }, token);
    }

    private static Task<IReadOnlyList<WorkAsk>> ReadArchivedWorkAsksAsync(SQLiteAsyncSession db,
        HashSet<(string Machine, string Provider, Guid Session)> sessions, CancellationToken token) =>
        db.QueryAsListAsync("""
            SELECT archive.request,
                json_extract(archive.json,'$.work.request.returnTo.provider'),
                json_extract(archive.json,'$.work.request.returnTo.sessionId'),
                json_extract(archive.json,'$.binding.provider'), json_extract(archive.json,'$.binding.sessionId'),
                json_extract(archive.json,'$.work.state'), json_extract(archive.json,'$.work.requestedAtUtc'),
                json_extract(archive.json,'$.work.stages'), json_extract(archive.json,'$.binding.machineId'),
                json_extract(archive.json,'$.work.request.returnTo.machineId'), titles.title,
                json_type(archive.json,'$.result')='object'
            FROM json_each(@sessions) session
            JOIN coordination_archive archive ON
                json_extract(archive.json,'$.binding.provider')=json_extract(session.value,'$.provider') AND
                replace(lower(json_extract(archive.json,'$.binding.sessionId')),'-','')=json_extract(session.value,'$.native') AND
                json_extract(archive.json,'$.binding.machineId')=json_extract(session.value,'$.machine')
            LEFT JOIN coordination_ask_titles titles ON titles.request=archive.request
            WHERE json_type(archive.json,'$.work.request.returnTo')='object' AND
                json_extract(archive.json,'$.work.request.reuseSession') IS NOT 1
            """, row => new WorkAsk(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
                row.GetString(5), DateTimeOffset.Parse(row.GetString(6), System.Globalization.CultureInfo.InvariantCulture),
                row.IsDBNull(7) ? [] : JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(row.GetString(7), Json)!),
                row.GetString(8), row.GetString(9), row.IsDBNull(10) ? null : row.GetString(10), !row.IsDBNull(11) && row.GetBoolean(11)),
            new Dictionary<string, object?> { ["sessions"] = JsonSerializer.Serialize(sessions.Select(session =>
                new { machine = session.Machine, provider = session.Provider, native = session.Session.ToString("N") })) },
            cancellationToken: token);

    public async Task<CoordinationChange[]> ChangesAsync(long after, int limit, CancellationToken token = default) {
        await _gate.WaitAsync(token);
        try {
            await using var db = await _database.OpenSessionAsync(path, token);
            var rows = await db.QueryAsListAsync("SELECT json FROM coordination_changes WHERE sequence>@after ORDER BY sequence LIMIT @limit",
                r => JsonSerializer.Deserialize<CoordinationChange>(r.GetString(0), Json)!,
                new Dictionary<string, object?> { ["after"] = after, ["limit"] = Math.Clamp(limit, 1, 100) }, cancellationToken: token);
            return rows.ToArray();
        } finally { _gate.Release(); }
    }

    public void Dispose() { _database.Dispose(); _writerLease?.Dispose(); _gate.Dispose(); }
}
