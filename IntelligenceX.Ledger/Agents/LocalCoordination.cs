using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Agents;

/// <summary>A coordination store for this machine alone, which the agent serves on loopback so that sessions here keep
/// asking each other for work while the Ledger can't be reached. It runs the same engine and endpoints as the Ledger, with
/// the last policy the Ledger gave this host, narrowed to this machine, or, before the Ledger has ever answered, a built-in
/// bootstrap policy that covers only asks between this machine's sessions. A second agent instance works its feeds with the
/// usual helper and delivery code. Requests it finishes are imported into the Ledger under their own ids once it answers.
/// Its two principals (this host and this machine's sessions) exist only here and grant nothing on the Ledger.</summary>
internal sealed class LocalCoordination : IAsyncDisposable {
    internal const string ClientFileName = "local-client.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly CoordinationPrincipal Operator = new("local-operator", "operator", "", []);

    private readonly WebApplication _app;
    private readonly CoordinationStore _store;
    private readonly CoordinationArtifactStore _artifacts;
    private readonly CoordinationImageStore _images;
    private readonly string _folder;

    private readonly string _clientFile;
    private readonly Snapshot _scopes;
    private int _disposed;

    private LocalCoordination(WebApplication app, CoordinationStore store, string folder, string clientFile, Snapshot snapshot,
        string endpoint, string hostToken) {
        _app = app;
        _scopes = snapshot;
        _clientFile = clientFile;
        _store = store;
        _folder = folder;
        _artifacts = new CoordinationArtifactStore(Path.Combine(folder, "coordination-results"));
        _images = new CoordinationImageStore(Path.Combine(folder, "coordination-images"));
        Endpoint = endpoint;
        HostToken = hostToken;
    }

    internal string Endpoint { get; }
    internal string HostToken { get; }

    internal static async Task<bool> HasPendingCodexArchiveWorkAsync(AgentSettings settings, Guid threadId, CancellationToken token) =>
        (await CodexArchiveGuardAsync(settings, threadId, token).ConfigureAwait(false)).Pending;

    /// <summary>The local store's archive guard for a Codex chat, or an empty one when this machine has no local store.</summary>
    internal static async Task<CodexArchiveGuard> CodexArchiveGuardAsync(AgentSettings settings, Guid threadId, CancellationToken token) {
        using var ledger = await OpenExistingHostAsync(settings, token).ConfigureAwait(false);
        return ledger is null ? new(false) : await ledger.CodexArchiveGuardAsync(threadId, token).ConfigureAwait(false);
    }

    /// <summary>Open the existing loopback host without enrolling, starting or falling back to another writer.</summary>
    internal static async Task<LedgerReadClient?> OpenExistingHostAsync(AgentSettings settings, CancellationToken token) {
        var folder = Folder(settings);
        var folderState = ArchiveCleanupStore.PathState(folder);
        if (folderState == "absent") return null;
        if (folderState != "directory-present") throw new IOException("Local coordination folder is unavailable.");
        // A stopped or disabled loopback store can still contain previously accepted work.
        string principalJson;
        try {
            principalJson = await File.ReadAllTextAsync(Path.Combine(folder, "principals.json"), token).ConfigureAwait(false);
        } catch (FileNotFoundException) {
            try { File.GetAttributes(Path.Combine(folder, "coordination.sqlite")); }
            catch (FileNotFoundException) { return null; }
            throw new IOException("Local coordination principals are unavailable.");
        }
        if (settings.LocalCoordinationPort <= 0 ||
            JsonSerializer.Deserialize<LocalTokens>(principalJson, Json) is not { Host.Length: >= 32 } credentials)
            throw new IOException("Local coordination is unavailable.");
        return LedgerReadClient.ForCoordination(new CoordinationClientSettings(
            $"http://127.0.0.1:{settings.LocalCoordinationPort}/", credentials.Host));
    }

    internal static string Folder(AgentSettings settings) => Path.Combine(settings.StateDirectory, "local-coordination");
    private static string PolicyFile(AgentSettings settings) => Path.Combine(Folder(settings), "policy.json");
    private static string BootstrapClosedFile(AgentSettings settings) => Path.Combine(Folder(settings), "bootstrap-closed");

    /// <summary>The policy and projects the Ledger last gave this host, or the built-in bootstrap policy
    /// (<see cref="Bootstrap"/> true), which is never cached.</summary>
    internal sealed record Snapshot(CoordinationPolicy Policy, string[] Projects, Dictionary<string, string>? RepositoryAliases = null,
        Dictionary<string, string>? ExplicitRepositoryProjects = null) {
        internal bool Bootstrap { get; init; }
    }

    /// <summary>What the store runs on: the Ledger's cached policy once there is one, and the bootstrap policy only while the
    /// Ledger has never answered this host. A cache file that can't be read gives nothing, never the bootstrap policy.</summary>
    internal static Snapshot? Current(AgentSettings settings) =>
        File.Exists(PolicyFile(settings)) ? Cached(settings) : File.Exists(BootstrapClosedFile(settings)) ? null : Bootstrap(settings);

    /// <summary>Ends the bootstrap policy for good: the Ledger answered this host without a policy to cache (it refused the
    /// host, or is too old to send one), so the store waits for a cached policy instead.</summary>
    internal static void CloseBootstrap(AgentSettings settings) {
        if (File.Exists(BootstrapClosedFile(settings))) return;
        Directory.CreateDirectory(Folder(settings));
        LocalFiles.WriteAtomic(BootstrapClosedFile(settings), "");
    }

    /// <summary>The policy for a machine whose agent has never had an answer from the Ledger: Codex and Claude helpers on
    /// this machine, two agent slots between them, in the repositories checked out under the reporter's repository roots.
    /// No other machine, no build, test or benchmark capacity, and the principals carry only those projects. Null when no
    /// checkout is found. It is never written to the cache, so the Ledger's first policy replaces it.</summary>
    internal static Snapshot? Bootstrap(AgentSettings settings) {
        var (projects, aliases) = CheckedOutProjects(settings.RepositoryRoots ?? ReporterRoots(settings.ReporterConfig));
        if (projects.Length == 0 || settings.Capabilities.Length == 0) return null;
        var machine = new MachineCapacity(settings.MachineId, AgentSlots: 2, BuildSlots: 0, CpuUnits: 1, MemoryMiB: 1,
            settings.Capabilities, AllowedCreateProviders: ["codex", "claude"]);
        return new Snapshot(new CoordinationPolicy(1, [machine]), projects, aliases) { Bootstrap = true };
    }

    /// <summary>The project identities (the origin repository and its unambiguous local alias) of the Git checkouts
    /// directly under the roots. Reads each checkout's .git/config; a checkout without an origin is left out.</summary>
    private static (string[] Projects, Dictionary<string, string> Aliases) CheckedOutProjects(IEnumerable<string> roots) {
        var projects = new SortedSet<string>(StringComparer.Ordinal);
        var truncated = false;
        foreach (var root in roots.Where(Directory.Exists)) {
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(root).ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children) {
                if (projects.Count >= 400) {
                    truncated = true;
                    break;
                }
                var config = Path.Combine(child, ".git", "config");
                try { if (File.Exists(config) && OriginName(File.ReadAllLines(config)) is { } name) projects.Add(name); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        var aliases = truncated ? new Dictionary<string, string>(StringComparer.Ordinal)
            : projects.Where(project => CoordinationProjects.RepositoryOwner(project) is not null)
                .GroupBy(project => project[(project.IndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                .ToDictionary(group => CoordinationProjects.ProjectKey(group.First()), group => group.Key, StringComparer.Ordinal);
        // Keep the qualified origins and legacy bare enrollment. The mapping proves a checkout match only during bootstrap.
        return (projects.Select(CoordinationProjects.ProjectKey).Concat(aliases.Values).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray(), aliases);
    }

    /// <summary>The reporter's <c>repositoryRoots</c>, the folders it scans for checkouts. Empty when it has none.</summary>
    private static string[] ReporterRoots(string reporterConfig) {
        try {
            return File.Exists(reporterConfig) && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(reporterConfig))?["repositoryRoots"]
                is System.Text.Json.Nodes.JsonArray roots
                ? roots.Select(root => root?.GetValueKind() == JsonValueKind.String ? root.GetValue<string>() : null).OfType<string>().ToArray() : [];
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static string? OriginName(string[] lines) {
        var origin = false;
        foreach (var raw in lines) {
            var line = raw.Trim();
            if (line.StartsWith('[')) { origin = line.Replace(" ", "", StringComparison.Ordinal) == "[remote\"origin\"]"; continue; }
            if (!origin || !line.StartsWith("url", StringComparison.Ordinal) || line.IndexOf('=') is not (var equals and > 0) ||
                line[..equals].Trim() != "url") continue;
            var url = line[(equals + 1)..].Trim();
            // Git allows a quoted value.
            if (url.Length >= 2 && url[0] == '"' && url[^1] == '"') url = url[1..^1];
            if (CoordinationProjects.GitHubOrigin(url) is { } repository) return repository;
            url = url.TrimEnd('/');
            if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) url = url[..^4];
            var name = url.Split('/', ':', '\\').Last();
            return DeclarationValidation.Identifier(name) ? name : null;
        }
        return null;
    }

    internal static Snapshot? Cached(AgentSettings settings) {
        try { return File.Exists(PolicyFile(settings)) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(PolicyFile(settings)), Json) : null; }
        catch (JsonException) { return null; }
    }

    internal static async Task CachePolicyAsync(AgentSettings settings, LedgerReadClient ledger, CoordinationAcknowledgement ack,
        CancellationToken token) {
        if (ack.PolicyRevision is not { } revision) {
            // An answer from a Ledger too old to send a policy still ends bootstrap.
            CloseBootstrap(settings);
            return;
        }
        if (ack.Projects is not { } projects) return;
        var cached = Cached(settings);
        var sameGrants = cached is not null && cached.Policy.Revision == revision && cached.Projects.SequenceEqual(projects) &&
            SameAliases(cached.ExplicitRepositoryProjects, ack.ExplicitRepositoryProjects);
        if (sameGrants && (ack.RepositoryAliases is null || SameAliases(cached!.RepositoryAliases, ack.RepositoryAliases))) return;

        var policy = await ledger.HostPolicyAsync(token).ConfigureAwait(false);
        // Apply projects and aliases together with the policy revision that authorized them.
        if (policy.Revision != revision) return;
        // A missing catalog is not a revocation. Keep only the previously verified mappings the new grants still cover.
        var aliases = ack.RepositoryAliases ?? cached?.RepositoryAliases?.Where(pair =>
                (projects.Contains(pair.Value, StringComparer.Ordinal) ||
                    CoordinationProjects.RepositoryOwner(pair.Key) is { } owner &&
                    policy.AllowedRepositoryOwners.Contains(owner, StringComparer.OrdinalIgnoreCase)) &&
                (ack.ExplicitRepositoryProjects?.GetValueOrDefault(pair.Key) is not { } configured || configured == pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Cache(settings, policy, projects, aliases, ack.ExplicitRepositoryProjects);
    }

    internal static void Cache(AgentSettings settings, CoordinationPolicy policy, string[] projects,
        Dictionary<string, string>? aliases = null, Dictionary<string, string>? explicitRepositoryProjects = null) {
        Directory.CreateDirectory(Folder(settings));
        LocalFiles.WriteAtomic(PolicyFile(settings), JsonSerializer.Serialize(new Snapshot(policy, projects, aliases, explicitRepositoryProjects), Json));
    }

    private static bool SameAliases(IReadOnlyDictionary<string, string>? first, IReadOnlyDictionary<string, string>? second) =>
        (first?.Count ?? 0) == (second?.Count ?? 0) &&
        (first is null || first.All(pair => second?.GetValueOrDefault(pair.Key) == pair.Value));

    /// <summary>The Ledger's policy for this machine only: nothing is admitted elsewhere, and a finished request leaves the
    /// live state after <see cref="AgentSettings.LocalFinishedRetention"/> (or the Ledger's own retention, when shorter), so
    /// it can be imported.</summary>
    internal static CoordinationPolicy LocalPolicy(CoordinationPolicy policy, AgentSettings settings, long revision) {
        var local = policy with { Revision = revision, Machines = policy.Machines.Where(m => m.Id == settings.MachineId).ToArray() };
        local.RetainFinishedDays = Math.Min(policy.RetainFinishedDays, settings.LocalFinishedRetention.TotalDays);
        return local;
    }

    /// <summary>Opens the store and serves it on loopback. Null while there is no policy for this machine: the cached one
    /// leaves it out, or nothing is cached and no checkout is found for the bootstrap policy.</summary>
    internal static async Task<LocalCoordination?> StartAsync(AgentSettings settings, CancellationToken token) {
        if (settings.LocalCoordinationPort <= 0 || Current(settings) is not { } snapshot ||
            !snapshot.Policy.Machines.Any(m => m.Id == settings.MachineId)) return null;
        // A store left from an earlier run that the Ledger no longer allows stays closed; its file keeps its ids local.
        var folder = Folder(settings);
        Directory.CreateDirectory(folder);
        var tokens = Tokens(Path.Combine(folder, "principals.json"));
        // Only the writer's mappings canonicalize stored identities. A local checkout must retain its qualified origin.
        var canonicalAliases = snapshot.Bootstrap ? null : snapshot.RepositoryAliases;
        var principals = new[] {
            new CoordinationPrincipal(settings.MachineId + "-host", "host", tokens.Host, snapshot.Projects, settings.MachineId) {
                RepositoryAliases = canonicalAliases, ExplicitRepositoryProjects = snapshot.ExplicitRepositoryProjects
            },
            new CoordinationPrincipal(settings.MachineId + "-sessions", "client", tokens.Sessions, snapshot.Projects, settings.MachineId) {
                RepositoryAliases = canonicalAliases, ExplicitRepositoryProjects = snapshot.ExplicitRepositoryProjects
            }
        };
        var store = new CoordinationStore(Path.Combine(folder, "coordination.sqlite"), LocalPolicy(snapshot.Policy, settings, 1), principals) {
            LocalAskMachine = settings.MachineId, LocalRepositoryAliases = canonicalAliases
        };
        WebApplication? app = null;
        try {
            return await ServeAsync(settings, snapshot, folder, tokens, principals, store, started => app = started, token).ConfigureAwait(false);
        } catch {
            // Nothing owns the store or the listener until it is returned: release both, so a later start can take them.
            if (app is not null) await app.DisposeAsync().ConfigureAwait(false);
            store.Dispose();
            throw;
        }
    }

    private static async Task<LocalCoordination> ServeAsync(AgentSettings settings, Snapshot snapshot, string folder, LocalTokens tokens,
        CoordinationPrincipal[] principals, CoordinationStore store, Action<WebApplication> built, CancellationToken token) {
        await store.InitializeAsync(token).ConfigureAwait(false);
        await ApplyPolicyAsync(store, snapshot.Policy, settings, token).ConfigureAwait(false);
        var configuration = new CoordinationConfiguration { Principals = principals, InitialPolicy = LocalPolicy(snapshot.Policy, settings, 1) };
        var builder = Program.CreateWebBuilder();
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(options => {
            options.SerializerOptions.UnmappedMemberHandling = LedgerJson.Options.UnmappedMemberHandling;
            options.SerializerOptions.MaxDepth = LedgerJson.Options.MaxDepth;
        });
        builder.WebHost.ConfigureKestrel(server => {
            server.Limits.MaxRequestBodySize = 1024 * 1024;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            server.Listen(IPAddress.Loopback, settings.LocalCoordinationPort);
        });
        var app = builder.Build();
        built(app);
        app.Use(async (context, next) => {
            context.Response.Headers.CacheControl = "no-store";
            var header = context.Request.Headers.Authorization.ToString();
            var bearer = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
            if ((!CoordinationEndpoints.OwnsRoute(context.Request.Path) && context.Request.Path != "/api/coordination/v1/scratch") ||
                !await CoordinationEndpoints.AuthenticateAsync(context, bearer, configuration, store).ConfigureAwait(false)) {
                context.Response.StatusCode = 401;
                return;
            }
            try { await next(context).ConfigureAwait(false); }
            catch (CoordinationConflictException error) {
                context.Response.StatusCode = 409;
                await context.Response.WriteAsJsonAsync(new { error = error.Message }).ConfigureAwait(false);
            } catch (Exception error) when (error is JsonException or ArgumentException or BadHttpRequestException) {
                context.Response.StatusCode = 400;
            }
        });
        CoordinationEndpoints.Map(app, store, folder, bootstrapCheckoutAliases: snapshot.Bootstrap ? snapshot.RepositoryAliases : null);
        var scratch = new ScratchCleanupStore(settings);
        app.MapPost("/api/coordination/v1/scratch", (ScratchCommand command, HttpContext http) =>
            scratch.Execute(command, CoordinationEndpoints.Caller(http), http.RequestAborted));
        app.MapPost("/api/coordination/v1/discussions/attest", (DiscussionCommand command, HttpContext http) =>
            AttestDiscussion(settings, CoordinationEndpoints.Caller(http), command));
        await app.StartAsync(token).ConfigureAwait(false);
        var endpoint = "http://127.0.0.1:" + settings.LocalCoordinationPort.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/";
        // The sessions' client file sits beside the Ledger's, where the ask tools look for it.
        var clientFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.CoordinationConfig))!, ClientFileName);
        LocalFiles.WriteAtomic(clientFile, JsonSerializer.Serialize(new CoordinationClientSettings(endpoint, tokens.Sessions) {
            MachineId = settings.MachineId
        }, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(clientFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new LocalCoordination(app, store, folder, clientFile, snapshot, endpoint, tokens.Host);
    }

    /// <summary>True when the store must restart to match its policy: the host has other projects than the store's
    /// principals were created with (those scopes are fixed for the life of the store), or the policy no longer has this
    /// machine, in which case the store doesn't start again. So does having no policy at all: a cache file that can't be
    /// read, or a bootstrap policy whose checkouts are gone or that the Ledger ended. Changing authorized mappings or
    /// replacing bootstrap checkout evidence also requires a restart.</summary>
    internal bool Stale(AgentSettings settings) => Current(settings) is not { } snapshot || Differs(snapshot, settings);

    // This route is exclusive to the authenticated loopback listener. The host credential never goes to MCP.
    private static IResult AttestDiscussion(AgentSettings settings, CoordinationPrincipal caller, DiscussionCommand command) {
        if (caller.Role != "client" || caller.RequesterId != null || caller.MachineId != settings.MachineId ||
            command.SenderProvider is not ("codex" or "claude") ||
            !Guid.TryParseExact(command.SenderSessionId, "D", out var session) || session == Guid.Empty ||
            command.SenderSessionId != session.ToString("D") || (command.SentAtUtc - DateTimeOffset.UtcNow).Duration() > TimeSpan.FromMinutes(3) ||
            command.Proof is not { Attestation: null } proof || !proof.Verify(command) ||
            !DiscussionKeyStore.Matches(DiscussionKeyStore.DirectoryFor(settings.CoordinationConfig), command.SenderProvider,
                session, proof.PublicKey))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        try {
            var host = CoordinationClientSettings.Load(settings.CoordinationConfig);
            if (host.MachineId is not null && host.MachineId != settings.MachineId)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(proof.Attest(host.Token, command));
        } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private bool Differs(Snapshot snapshot, AgentSettings settings) => !snapshot.Policy.Machines.Any(m => m.Id == settings.MachineId) ||
        !snapshot.Projects.Order(StringComparer.Ordinal).SequenceEqual(_scopes.Projects.Order(StringComparer.Ordinal), StringComparer.Ordinal) ||
        !SameAliases(_scopes.RepositoryAliases, snapshot.RepositoryAliases) ||
        !SameAliases(_scopes.ExplicitRepositoryProjects, snapshot.ExplicitRepositoryProjects) ||
        (_scopes.RepositoryAliases?.Count > 0 && snapshot.Bootstrap != _scopes.Bootstrap);

    /// <summary>Brings the local policy up to the current one when it changed. A policy that needs a restart (other projects,
    /// or no entry for this machine) isn't applied here, so the principals never keep wider scopes than the policy; the
    /// next <see cref="Stale"/> check restarts the store.</summary>
    internal Task RefreshPolicyAsync(AgentSettings settings, CancellationToken token) =>
        Current(settings) is { } snapshot && !Differs(snapshot, settings) ? ApplyPolicyAsync(_store, snapshot.Policy, settings, token) : Task.CompletedTask;

    private static Task ApplyPolicyAsync(CoordinationStore store, CoordinationPolicy cached, AgentSettings settings, CancellationToken token) =>
        store.ExecuteAsync((engine, state) => {
            var wanted = LocalPolicy(cached, settings, state.Policy.Revision);
            // A policy without this machine can't be applied (a policy needs a machine); the agent stops the store instead.
            if (JsonSerializer.Serialize(wanted, Json) == JsonSerializer.Serialize(state.Policy, Json) ||
                !wanted.Machines.Any(m => m.Id == settings.MachineId)) return false;
            engine.ReplacePolicy(LocalPolicy(cached, settings, state.Policy.Revision + 1), Operator, state.Policy.Revision);
            return true;
        }, DateTimeOffset.UtcNow, token);

    private sealed record LocalTokens(string Host, string Sessions);

    private static LocalTokens Tokens(string file) {
        if (File.Exists(file) && JsonSerializer.Deserialize<LocalTokens>(File.ReadAllText(file), Json) is { Host.Length: >= 32, Sessions.Length: >= 32 } stored)
            return stored;
        var created = new LocalTokens(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        LocalFiles.WriteAtomic(file, JsonSerializer.Serialize(created, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return created;
    }

    private string ExportedFile => Path.Combine(_folder, "exported.json");
    private string PickupExportedFile => Path.Combine(_folder, "pickup-exported.json");

    private Dictionary<string, string> Exported() => File.Exists(ExportedFile)
        ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ExportedFile), Json) ?? new(StringComparer.Ordinal)
        : new(StringComparer.Ordinal);

    private HashSet<string> PickupExported() => File.Exists(PickupExportedFile)
        ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(PickupExportedFile), Json) ?? []
        : [];

    private static bool HasPickup(CoordinationArchiveEntry entry) => entry.Questions.Any(question => question.Pickup is not null);

    /// <summary>Outcomes after which the Ledger holds the id itself, so its record answers for it.</summary>
    private static bool Transferred(string outcome) => outcome is "imported" or "import-conflict";

    /// <summary>True while the store holds a request the Ledger doesn't: live work, or archived and not imported.</summary>
    private async Task<bool> HoldsUnsentAsync() {
        if (await _store.ReadAsync(state => state.Work.Count).ConfigureAwait(false) > 0) return true;
        var done = Exported();
        var pickups = PickupExported();
        return (await ArchiveAsync(CancellationToken.None).ConfigureAwait(false))
            .Any(entry => !done.TryGetValue(entry.RequestId, out var outcome) || !Transferred(outcome) ||
                HasPickup(entry) && !pickups.Contains(entry.RequestId));
    }

    /// <summary>The whole local archive, oldest first. The store reads at most 10,000 entries at a time.</summary>
    private async Task<List<CoordinationArchiveEntry>> ArchiveAsync(CancellationToken token) {
        var all = new List<CoordinationArchiveEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var since = DateTimeOffset.MinValue;
        while (true) {
            var page = await _store.ArchivedSinceAsync(since, token).ConfigureAwait(false);
            all.AddRange(page.Where(entry => seen.Add(entry.RequestId)));
            if (page.Length < CoordinationStore.ArchivePageSize || page[^1].FinishedAtUtc == since) return all;
            since = page[^1].FinishedAtUtc;
        }
    }

    /// <summary>Imports every finished local request into the Ledger, oldest first, with the images it names and its title. An
    /// imported, conflicting or oversized id is remembered so it is sent once; one the Ledger didn't take stays in the local
    /// archive for someone to look at, and keeps the local route. Stops at the first
    /// transport failure, since the Ledger is still unreachable.</summary>
    internal async Task<int> ExportAsync(LedgerReadClient ledger, CancellationToken token) {
        var done = Exported();
        var pickups = PickupExported();
        var imported = 0;
        foreach (var entry in await ArchiveAsync(token).ConfigureAwait(false)) {
            var hasPickup = HasPickup(entry);
            if (done.TryGetValue(entry.RequestId, out var previous) &&
                (!hasPickup || !Transferred(previous) || pickups.Contains(entry.RequestId))) continue;
            var content = entry.Work.ResultRef is { } resultRef ? _artifacts.ReadResult(resultRef)?.Content : null;
            // The images the ask and its result name go first, under the same content ids, so the Ledger's copy reads whole.
            // Until they are there, the request isn't recorded and the next pass tries it again.
            if (!await UploadImagesAsync(ledger, entry, content, token).ConfigureAwait(false)) continue;
            string outcome;
            try {
                await ledger.ImportAsync(new CoordinationImport(JsonSerializer.SerializeToElement(entry, Json), content) {
                    Title = await _store.AskTitleAsync(entry.RequestId, token).ConfigureAwait(false)
                }, token).ConfigureAwait(false);
                outcome = "imported";
                imported++;
            } catch (CoordinationCommandRejectedException error) {
                if (error.ErrorCode == "invalid-import" && hasPickup) {
                    try {
                        await ledger.CodexQuestionsAwaitingPickupAsync(token: token).ConfigureAwait(false);
                    } catch (HttpRequestException unsupported) when (unsupported.StatusCode == System.Net.HttpStatusCode.NotFound) {
                        // Keep this archive for a writer that can preserve its evidence.
                        continue;
                    }
                }
                outcome = error.ErrorCode;
                AgentService.Log("local-import-rejected", entry.RequestId + " " + error.ErrorCode);
            } catch (InvalidDataException) {
                // Larger than the Ledger takes: it stays in the local archive, and the entries after it still go.
                outcome = "too-large";
                AgentService.Log("local-import-rejected", entry.RequestId + " too-large");
            }
            done[entry.RequestId] = outcome;
            LocalFiles.WriteAtomic(ExportedFile, JsonSerializer.Serialize(done, Json));
            if (hasPickup) {
                pickups.Add(entry.RequestId);
                LocalFiles.WriteAtomic(PickupExportedFile, JsonSerializer.Serialize(pickups, Json));
            }
        }
        return imported;
    }

    /// <summary>Uploads the images a request names. False while the Ledger's image store is full, which clears as old
    /// images expire. An image the Ledger never takes (an unsupported or oversized file) is logged and left out, so the
    /// request itself is still imported, with that reference unresolved.</summary>
    private async Task<bool> UploadImagesAsync(LedgerReadClient ledger, CoordinationArchiveEntry entry, string? content, CancellationToken token) {
        foreach (var id in (entry.Work.Request.Helper?.Images ?? []).Concat(CoordinationImage.References(content)).Distinct(StringComparer.Ordinal)) {
            if (_images.Find(id) is not { } image) continue;
            try { await ledger.UploadImageAsync(await File.ReadAllBytesAsync(image.Path, token).ConfigureAwait(false), token).ConfigureAwait(false); }
            catch (CoordinationCommandRejectedException error) when (error.ErrorCode == "image-store-capacity") {
                AgentService.Log("local-import-deferred", entry.RequestId + " image-store-capacity");
                return false;
            } catch (Exception error) when (error is CoordinationCommandRejectedException or InvalidDataException) {
                AgentService.Log("local-image-skipped", entry.RequestId + " " + id);
            }
        }
        return true;
    }

    /// <summary>Stops serving. The sessions' client file is removed only when the Ledger has every request this store
    /// held, so their tools stop looking here. While any request is still here (or after a crash) the file stays, and a
    /// retry or request call for a local id is reported unreachable rather than sent to the Ledger.</summary>
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _app.StopAsync().ConfigureAwait(false);
        try { if (!await HoldsUnsentAsync().ConfigureAwait(false)) File.Delete(_clientFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        await _app.DisposeAsync().ConfigureAwait(false);
        _store.Dispose();
    }
}
