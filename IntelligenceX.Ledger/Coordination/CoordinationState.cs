using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Durable scheduler projection, updated only within the store's command transaction.</summary>
public sealed record CoordinationState {
    public CoordinationPolicy Policy { get; set; } = new(1, []);
    public long Sequence { get; set; }
    public Dictionary<string, CoordinationGoal> Goals { get; init; } = [];
    public Dictionary<string, CoordinationWork> Work { get; init; } = [];
    public Dictionary<string, CoordinationHost> Hosts { get; init; } = [];
    public Dictionary<string, CoordinationWorker> Workers { get; init; } = [];
    /// <summary>Bounded service-owned requester registrations. Contains token digests only.</summary>
    public Dictionary<string, RequesterEnrollment> Requesters { get; init; } = [];
    /// <summary>Superseded requester identities remain readable and cannot resume an older native source.</summary>
    public Dictionary<string, string> RequesterSuccessors { get; init; } = [];
    /// <summary>Immutable native assignments keyed by child request; generation is verified on every command.</summary>
    public Dictionary<string, CoordinationSessionBinding> Bindings { get; init; } = [];
    /// <summary>Terminal result intents and independent return receipts, atomically persisted with work.</summary>
    public Dictionary<string, CoordinationResultOutbox> ResultOutbox { get; init; } = [];
    /// <summary>Used send identities by request and result generation. Null marks a legacy projection
    /// whose complete history must be recovered from the sending journal before commands run.</summary>
    public Dictionary<string, CoordinationResultAttempts>? ResultDeliveryAttempts { get; set; }
    /// <summary>Independent terminal-helper cleanup jobs, retained after worker capacity releases.</summary>
    public Dictionary<string, CoordinationRetirement> Retirements { get; init; } = [];
    /// <summary>Exact negative exclusion receipts, retained independently from native retirement evidence.</summary>
    public Dictionary<string, CoordinationReconciliation> Reconciliations { get; init; } = [];
    /// <summary>Questions and notices keyed by request and number, with both delivery sides.</summary>
    public Dictionary<string, CoordinationQuestion> Questions { get; init; } = [];
    /// <summary>Sessions waiting to be woken once, by wake id. Closed wakes are dropped after the retention period.</summary>
    public Dictionary<string, CoordinationWake> Wakes { get; init; } = [];
    // Legacy writers reject unknown projection fields. Keep them from treating an outstanding
    // project subscription as an ordinary timer without checking access to the project.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ProjectWatchState>? PendingProjectWatches { get; set; }
    public sealed record ProjectWatchState(DateTimeOffset? DeferredSince = null);
    // Stored separately so an older agent or writer can never reinterpret a message as an ordinary wake.
    internal Dictionary<string, CoordinationWake> ThreadMessages { get; set; } = [];
    // Keep discussions outside the strict legacy projection. Most commands never need their contents.
    internal Lazy<Dictionary<string, DiscussionRecord>> DiscussionProjection { get; set; } = new(static () => []);
    internal Dictionary<string, DiscussionRecord> Discussions => DiscussionProjection.Value;
    internal Dictionary<string, PrWatchEntry> PrWatches { get; set; } = [];
    internal Dictionary<string, PrWatchReview> PrReviews { get; set; } = [];
    internal Dictionary<string, string> ArchivedPrReviewTargets { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> ArchivedPrReviewProjects { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> BranchRepositoryIdentities { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Provider, model and tokens spent on behalf of each request.</summary>
    public Dictionary<string, List<CoordinationUsage>> Usage { get; init; } = [];
    /// <summary>Problems reported with the Ledger itself, one entry per distinct problem.</summary>
    /// <summary>Kept in its own table, so a writer rolled back to a version without problem reports can still open the state.</summary>
    internal Dictionary<string, LedgerProblem> Problems { get; set; } = [];
    internal Dictionary<string, ProblemHistory> ProblemHistory { get; set; } = [];
}

/// <summary>All send identities reserved for one immutable result generation.</summary>
public sealed record CoordinationResultAttempts(long Generation, HashSet<string> AttemptIds);

/// <summary>An invalid command conflicts with ownership, revision or its immutable intent.</summary>
public sealed class CoordinationConflictException(string reason) : Exception(reason);

/// <summary>Authenticated local enrollment. Tokens remain outside event and command bodies.</summary>
public sealed record CoordinationPrincipal(string Id, string Role, string Token, string[] Projects,
    string? MachineId = null, string? WorkerId = null, bool AllowRequesterEnrollment = false) {
    /// <summary>Assigned only by service authentication, never by configuration or a command body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? RequesterId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string[] AllowedRepositoryOwners { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyDictionary<string, string>? RepositoryAliases { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyDictionary<string, string>? ExplicitRepositoryProjects { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool RepositoryCatalogAvailable { get; init; } = true;

    internal string ProjectKey(string project) {
        var key = CoordinationProjects.ProjectKey(project);
        return RepositoryAliases?.GetValueOrDefault(key) ?? key;
    }

    internal string ProjectKeyForSubmission(string project) {
        var key = ProjectKey(project);
        // A catalog-only mapping may already own the qualified repository's branch or request identity.
        // Keep explicitly configured mappings usable while the directory is offline.
        CoordinationValidation.Require(RepositoryCatalogAvailable || CoordinationProjects.RepositoryOwner(key) is null ||
            ExplicitRepositoryProjects?.ContainsKey(key) == true,
            "project-directory-unavailable");
        return key;
    }

    internal bool ExplicitlyAllowsProject(string project) => Projects.Any(grant =>
        string.Equals(ProjectKey(grant), ProjectKey(project), StringComparison.Ordinal));

    internal bool HasConfiguredOwner(string? repository) =>
        CoordinationProjects.RepositoryOwner(repository) is { } owner &&
        AllowedRepositoryOwners.Contains(owner, StringComparer.OrdinalIgnoreCase);

    internal bool AllowsRepository(string? repository) => RequesterId is null && HasConfiguredOwner(repository);

    internal bool AllowsProject(string project) => ExplicitlyAllowsProject(project) || AllowsRepository(project) ||
        ExplicitRepositoryProjects?.TryGetValue(CoordinationProjects.ProjectKey(project), out var legacy) == true &&
            Projects.Contains(legacy, StringComparer.Ordinal) ||
        RepositoryAliases?.Any(pair => pair.Value == project && AllowsRepository(pair.Key)) == true;

    internal bool HasExplicitRepositoryMapping(string repository, string project) =>
        ExplicitRepositoryProjects?.GetValueOrDefault(CoordinationProjects.ProjectKey(repository)) == project &&
        Projects.Contains(project, StringComparer.Ordinal);

    // The short name of a repository named in full is enough, unless that name already stands for another repository.
    internal bool IsShortNameOf(string project, string repository) {
        var key = CoordinationProjects.ProjectKey(repository);
        return string.Equals(project, key[(key.IndexOf('/') + 1)..], StringComparison.OrdinalIgnoreCase) &&
            !(RepositoryAliases ?? Empty).Concat(ExplicitRepositoryProjects ?? Empty).Any(pair =>
                pair.Key != key && string.Equals(pair.Value, project, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    internal CoordinationPrincipal WithProjectPolicy(CoordinationPolicy policy) {
        var scoped = WithAddedProjects(policy.Projects);
        return scoped.AllowedRepositoryOwners.Length == 0 && policy.AllowedRepositoryOwners.Length == 0 ? scoped
            : scoped with { AllowedRepositoryOwners = policy.AllowedRepositoryOwners };
    }

    internal CoordinationPrincipal WithAddedProjects(string[] added) => added.All(Projects.Contains) ? this
        : this with { Projects = Projects.Union(added, StringComparer.Ordinal).ToArray() };
}

/// <summary>Separate opt-in command credentials; Ledger observation credentials grant no command authority.</summary>
public sealed record CoordinationConfiguration {
    // Room for a host, a client, and additional scoped credentials per capacity entry.
    internal const int MaximumPrincipals = 512;
    internal const int MaximumConfigurationBytes = 1024 * 1024;
    public required CoordinationPrincipal[] Principals { get; init; }
    public required CoordinationPolicy InitialPolicy { get; init; }
    /// <summary>Maximum notices per shared task and participant pair. Zero keeps all discussions passive.</summary>
    public int DiscussionExchangeLimit { get; init; } = 3;
}
