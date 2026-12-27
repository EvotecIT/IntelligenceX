using System.Net;
using System.Text.Json;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Rules;

namespace IntelligenceX.Ledger.Hosting;

/// <summary>Machine-local configuration, loaded explicitly rather than from a repository file.</summary>
public sealed record LedgerSettings {
    public required string DataDirectory { get; init; }
    /// <summary>Optional operator-managed startup permit shared by all eligible writer hosts.</summary>
    public WriterFence? WriterFence { get; init; }
    /// <summary>Whether the service reads pull requests from GitHub. Turn it off for an isolated instance.</summary>
    public bool GitHub { get; init; } = true;
    /// <summary>Exact repositories whose workflow and step history can be shared with every Ledger reader.</summary>
    public string[] ActionsHistoryRepositories { get; init; } = [];
    public required string ReadToken { get; init; }
    public required string WriteToken { get; init; }
    public string? OwnerToken { get; init; }
    /// <summary>Separate operator credential for on-demand context reads, disabled by default.</summary>
    public string? ContextToken { get; init; }
    /// <summary>Individual credentials for the machines allowed to serve their own sessions.</summary>
    public Dictionary<string, string> ContextSources { get; init; } = [];
    public string? TopicToken { get; init; }
    public string? LanAddress { get; init; }
    public int Port { get; init; } = 7348;
    public string? CertificatePath { get; init; }
    public string? CertificatePassword { get; init; }
    public Dictionary<string, string[]> ExpectedReporters { get; init; } = [];
    public RuleSettings Rules { get; init; } = new();
    public string? ProjectEvidenceReporterId { get; init; }
    public string? ProjectCatalogPath { get; init; }
    /// <summary>Repository-to-coordination aliases when the knowledge catalog uses a different project identifier.</summary>
    public Dictionary<string, string> CoordinationRepositoryProjects { get; init; } = [];
    /// <summary>Optional separate local enrollment for authenticated command principals and initial capacity policy.</summary>
    public string? CoordinationConfigPath { get; init; }
    /// <summary>Optional project catalog: GitHub owners, task labels and the board the task verdicts read.</summary>
    public Catalog.WorkCatalogSettings? WorkCatalog { get; init; }
    /// <summary>Explicit allowlist for automated direct PR merges. The service also needs a separate merge token.</summary>
    public PrWatchMergeSettings? PullRequestMerges { get; init; }
    /// <summary>Where reported Ledger problems are filed as issues. Without it they are only counted.</summary>
    public LedgerProblemSettings? ProblemReports { get; init; }

    public static LedgerSettings Load(string file) {
        var settings = JsonSerializer.Deserialize<LedgerSettings>(File.ReadAllText(file), LedgerJson.Options)
            ?? throw new InvalidDataException("Missing settings.");
        if (settings.DataDirectory is null || settings.ReadToken is null || settings.WriteToken is null ||
            settings.ExpectedReporters is null || settings.Rules is null ||
            !Path.IsPathFullyQualified(settings.DataDirectory) || settings.ReadToken.Length < 32 ||
            settings.WriteToken.Length < 32 || settings.ReadToken == settings.WriteToken ||
            settings.Port is < 1024 or > 65535 || settings.ExpectedReporters.Count == 0)
            throw new InvalidDataException("Invalid ledger settings.");
        if (settings.ContextSources == null || settings.ContextSources.Any(pair =>
                !SessionContextQuery.ValidMachine(pair.Key) || !settings.ExpectedReporters.ContainsKey(pair.Key) || pair.Value == null) ||
            (settings.ContextToken != null) != (settings.ContextSources.Count > 0))
            throw new InvalidDataException("Session context needs an operator and enrolled source machines.");
        var tokens = new[] { settings.ReadToken, settings.WriteToken, settings.OwnerToken, settings.TopicToken, settings.ContextToken }
            .OfType<string>().Concat(settings.ContextSources.Values).ToArray();
        if (tokens.Any(t => t.Length < 32 || t.Any(char.IsWhiteSpace)) || tokens.Distinct().Count() != tokens.Length)
            throw new InvalidDataException("Ledger credentials must be distinct.");
        settings.WorkCatalog?.Validate();
        if (settings.ActionsHistoryRepositories is null || settings.ActionsHistoryRepositories.Any(name =>
            name is null || CoordinationProjects.GitHubProject(name) != name))
            throw new InvalidDataException("Actions history requires exact owner/name repositories.");
        settings.PullRequestMerges?.Validate();
        settings.ProblemReports?.Validate();
        _ = ProjectContextService.NormalizeRepositoryProjects(settings.CoordinationRepositoryProjects);
        var reporters = settings.ExpectedReporters.Values.SelectMany(x => x).ToArray();
        if (settings.ExpectedReporters.Values.Any(x => x.Length == 0) || reporters.Distinct(StringComparer.Ordinal).Count() != reporters.Length)
            throw new InvalidDataException("Expected reporter IDs must be globally unique and nonempty.");
        if (settings.ProjectEvidenceReporterId is not null && !reporters.Contains(settings.ProjectEvidenceReporterId))
            throw new InvalidDataException("Project evidence requires an enrolled reporter.");
        if (settings.LanAddress is not null) {
            var ip = IPAddress.Parse(settings.LanAddress);
            if (!IsPrivateLan(ip) || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                !System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n =>
                    n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(ip)))
                throw new InvalidDataException("LAN address must identify a local interface.");
            if (settings.CertificatePath is null) throw new InvalidDataException("LAN access requires TLS.");
        }
        foreach (var interval in new[] { settings.Rules.RecentActivity, settings.Rules.AdmissionGrace,
            settings.Rules.InterruptionGrace, settings.Rules.NoProgressAfter, settings.Rules.ReporterTimeout, settings.Rules.ReviewWait,
            settings.Rules.EvidenceMaxAge, settings.Rules.UsageLimitWindow })
            if (interval <= TimeSpan.Zero) throw new InvalidDataException("Rule thresholds must be positive.");
        if (settings.Rules.RecentActivity >= settings.Rules.NoProgressAfter) throw new InvalidDataException("Invalid activity windows.");
        return settings;
    }

    private static bool IsPrivateLan(IPAddress address) {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4) return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254;
        return address.IsIPv6LinkLocal || (bytes[0] & 0xfe) == 0xfc;
    }
}
