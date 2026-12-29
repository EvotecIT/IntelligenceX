namespace IntelligenceX.Ledger.Contracts;

/// <summary>Last successfully observed component. A build report is diagnostic and grants no capability.</summary>
public sealed record ComponentBuild(string? Commit, string Product, string Runtime, string Platform, DateTimeOffset SeenAtUtc) {
    public const string Header = "X-Ledger-Build";
    public static string Describe() {
        var assembly = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(ComponentBuild).Assembly;
        var version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown";
        return string.Join("/", version, Environment.Version, System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier);
    }
    public static ComponentBuild? Read(string? value, DateTimeOffset now) {
        if (value is not { Length: > 0 and <= 160 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '+' or '-' or '/')) ||
            value.Split('/') is not [var product, var runtime, var platform] || product == "" || runtime == "" || platform == "") return null;
        var version = product.Split('+');
        return new(version is [_, { Length: 40 } sha] && sha.All(Uri.IsHexDigit) ? sha : null, version[0], runtime, platform, now);
    }
}

/// <summary>Classifies retained work independently of delivery, consumption and workspace retirement.</summary>
public sealed record RequestDiagnosis(string Id, long Generation, string State, string? Machine, string? Provider,
    int AgeSeconds, string? Delivery, string? Evidence, int? DeliveryAgeSeconds, string? Retirement, string? Blocker,
    string NextAction, string? CleanupAction);

/// <summary>Retained work across all pages in the indicated scope. Recent means an attempt in the last day.</summary>
public sealed record RecoverySummary(int Requests, int Uncertain, int RecentUncertain, int Held, int AwaitingDelivery,
    int WorkspaceReviews, int PendingHelperInputs, int PendingQuestions) {
    /// <summary>Null when the writer predates the full breakdown. Waiting work excludes retirements still progressing.</summary>
    public RetirementSummary? Retirements { get; init; }
}

/// <summary>Open retirements split by their current hold. Unknown reasons remain counted without exposing host text.</summary>
public sealed record RetirementSummary(int Open, int Waiting, int ChangedCheckpoints, int UnavailableWorkspaces,
    int BlockedRemovals, int OtherHolds);

public sealed record FleetDiagnosis(ComponentBuild? Writer, int Protocol, string? CatalogRevision, string[] Coverage,
    RequestDiagnosis[] Requests, long? NextOrder) {
    public RecoverySummary? ProjectRecovery { get; init; }
    public RecoverySummary? OperatorRecovery { get; init; }
    public int? UnconfirmedWakes { get; init; }
    public int? QueuedClaudeWakes { get; init; }
    public string? WriterId { get; init; }
    public long? WriterEpoch { get; init; }
    public int ProjectionVersion { get; init; }
    public string[] Capabilities { get; init; } = [];
}

public sealed partial class LedgerReadClient {
    public async Task<FleetDashboard> DoctorAsync(string project, string? request = null, long after = 0, CancellationToken token = default) {
        var view = await GetAsync("api/coordination/v1/updates/dashboard?diagnose=true&project=" + Uri.EscapeDataString(project) +
            "&after=" + after.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            (request is null ? "" : "&request=" + Uri.EscapeDataString(request)), LedgerReadJson.Default.FleetDashboard, token, readRejection: true);
        return view.Diagnosis is not null ? view : throw new InvalidDataException("Writer does not support diagnostics.");
    }
}
