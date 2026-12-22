using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ADPlayground.Monitoring.Probes;
using ADPlayground.Monitoring.Probes.Adfs;
using ADPlayground.Monitoring.Probes.EntraConnect;
using ADPlayground.Monitoring.Probes.Pki;
using ADPlayground.Monitoring.Probes.SqlServer;
using ADPlayground.Monitoring.Probes.WindowsBackup;
using CertNoob.Monitoring;
using IntelligenceX.Json;
using IntelligenceX.Tools.Common;

namespace IntelligenceX.Tools.ADPlayground;

public sealed partial class AdMonitoringProbeRunTool {
    private static bool IsEngineOwnedTargetResolutionProbe(string normalizedKind) {
        return normalizedKind is AdfsProbeKind or EntraConnectProbeKind or PkiProbeKind or SqlServerProbeKind or WindowsBackupProbeKind;
    }

    private static int ResolveDefaultTimeoutMs(string normalizedKind, int fallback) {
        return normalizedKind switch {
            AdfsProbeKind => 20_000,
            EntraConnectProbeKind => 15_000,
            PkiProbeKind => 120_000,
            SqlServerProbeKind => 10_000,
            WindowsBackupProbeKind => 15_000,
            _ => fallback
        };
    }

    private static int ResolveDefaultMaxConcurrency(string normalizedKind, int fallback) {
        return normalizedKind switch {
            AdfsProbeKind => 2,
            EntraConnectProbeKind => 2,
            PkiProbeKind => 2,
            WindowsBackupProbeKind => 2,
            _ => fallback
        };
    }

    private static string? ValidateEnterpriseProbeRequest(
        string normalizedKind,
        JsonObject? arguments,
        IReadOnlyList<string> resolvedTargets,
        string? domainName,
        string? forestName,
        IReadOnlyList<string> includeDomains,
        bool includeTrusts,
        string? domainController,
        DirectoryDiscoveryFallback discoveryFallback) {
        if (normalizedKind == PkiProbeKind && !string.IsNullOrWhiteSpace(domainController)) {
            return "pki does not support domain_controller; use domain_name or forest_name to choose the forest, or list CAs in targets as host\\CA name.";
        }

        if (normalizedKind == PkiProbeKind && FindUnsupportedPkiScope(arguments, includeTrusts, discoveryFallback) is { } unsupportedScope) {
            return $"pki does not support {unsupportedScope}; enterprise CAs are registered for the whole forest. Use domain_name or forest_name to choose the forest, or list CAs in targets as host\\CA name.";
        }

        if (normalizedKind == PkiProbeKind
            && !string.IsNullOrWhiteSpace(domainName)
            && !string.IsNullOrWhiteSpace(forestName)
            && !string.Equals(domainName.TrimEnd('.'), forestName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) {
            return "pki accepts either domain_name or forest_name, because either one selects the forest to search.";
        }

        if (!IsEngineOwnedTargetResolutionProbe(normalizedKind) || resolvedTargets.Count > 0) {
            return null;
        }

        if (string.Equals(normalizedKind, SqlServerProbeKind, StringComparison.OrdinalIgnoreCase)) {
            return IsSqlDiscoveryEnabled(
                arguments,
                resolvedTargets,
                domainName,
                forestName,
                includeDomains,
                includeTrusts,
                domainController,
                discoveryFallback)
                ? null
                : "sql_server requires at least one explicit target or Active Directory SPN discovery scope.";
        }

        if (normalizedKind == PkiProbeKind) {
            return ShouldDiscoverAuthorities(resolvedTargets, domainName, forestName, discoveryFallback)
                ? null
                : "pki requires at least one CA in targets (host\\CA name), domain_name, forest_name, or a discovery_fallback other than none.";
        }

        return normalizedKind + " requires at least one explicit target or domain_controller.";
    }

    private static Task<ProbeResult> RunEnterpriseProbeAsync(
        string normalizedKind,
        JsonObject? arguments,
        string name,
        IReadOnlyList<string> resolvedTargets,
        string? domainName,
        string? forestName,
        IReadOnlyList<string> includeDomains,
        IReadOnlyList<string> excludeDomains,
        bool includeTrusts,
        string? domainController,
        TimeSpan timeout,
        int retries,
        TimeSpan retryDelay,
        int maxConcurrency,
        DirectoryDiscoveryFallback discoveryFallback,
        CancellationToken cancellationToken) {
        var definition = BuildEnterpriseProbeDefinition(
            normalizedKind: normalizedKind,
            arguments: arguments,
            name: name,
            resolvedTargets: resolvedTargets,
            domainName: domainName,
            forestName: forestName,
            includeDomains: includeDomains,
            excludeDomains: excludeDomains,
            includeTrusts: includeTrusts,
            domainController: domainController,
            timeout: timeout,
            retries: retries,
            retryDelay: retryDelay,
            maxConcurrency: maxConcurrency,
            discoveryFallback: discoveryFallback);
        var runner = ProbeRunnerCatalog.Create(definition.Type, pkiReader: new PkiAuthorityReader());
        return runner.ExecuteAsync(definition, cancellationToken);
    }

    internal static ProbeDefinition BuildEnterpriseProbeDefinition(
        string normalizedKind,
        JsonObject? arguments,
        string name,
        IReadOnlyList<string> resolvedTargets,
        string? domainName,
        string? forestName,
        IReadOnlyList<string> includeDomains,
        IReadOnlyList<string> excludeDomains,
        bool includeTrusts,
        string? domainController,
        TimeSpan timeout,
        int retries,
        TimeSpan retryDelay,
        int maxConcurrency,
        DirectoryDiscoveryFallback discoveryFallback = DirectoryDiscoveryFallback.None) {
        ProbeDefinition definition = normalizedKind switch {
            AdfsProbeKind => new AdfsProbeDefinition {
                Targets = CopyTargets(resolvedTargets),
                MonitorWebApplicationProxy = ToolArgs.GetBoolean(arguments, "adfs_monitor_web_application_proxy", defaultValue: false),
                FederationServiceHost = ToolArgs.GetOptionalTrimmed(arguments, "adfs_federation_service_host"),
                CheckFederationMetadata = ToolArgs.GetBoolean(arguments, "adfs_check_federation_metadata", defaultValue: true),
                CheckTlsCertificate = ToolArgs.GetBoolean(arguments, "verify_certificate", defaultValue: true),
                HttpsPort = ToolArgs.GetPositiveCappedInt32OrDefault(arguments, "port", defaultValue: 443, maxInclusive: 65535),
                QueryTimeout = timeout,
                MaxConcurrency = maxConcurrency
            },
            EntraConnectProbeKind => new EntraConnectProbeDefinition {
                Targets = CopyTargets(resolvedTargets),
                QueryTimeout = timeout,
                MaxConcurrency = maxConcurrency
            },
            PkiProbeKind => new PkiProbeDefinition {
                Targets = CopyTargets(resolvedTargets),
                DiscoverFromActiveDirectory = ShouldDiscoverAuthorities(resolvedTargets, domainName, forestName, discoveryFallback),
                Domain = domainName ?? forestName,
                CheckHostService = ToolArgs.GetBoolean(arguments, "pki_check_host_service", defaultValue: false),
                CheckDiskSpace = ToolArgs.GetBoolean(arguments, "pki_check_disk_space", defaultValue: false),
                CheckBackup = ToolArgs.GetBoolean(arguments, "pki_check_backup", defaultValue: false),
                CheckDatabase = ToolArgs.GetBoolean(arguments, "pki_check_database", defaultValue: false),
                MaxConcurrency = maxConcurrency
            },
            SqlServerProbeKind => new SqlServerProbeDefinition {
                Targets = CopyTargets(resolvedTargets),
                DiscoverFromActiveDirectory = IsSqlDiscoveryEnabled(
                    arguments,
                    resolvedTargets,
                    domainName,
                    forestName,
                    includeDomains,
                    includeTrusts,
                    domainController,
                    discoveryFallback),
                DiscoveryFallback = discoveryFallback,
                DomainName = domainName,
                ForestName = forestName,
                IncludeDomains = CopyTargets(includeDomains),
                ExcludeDomains = CopyTargets(excludeDomains),
                IncludeTrusts = includeTrusts,
                DomainController = domainController,
                DiscoveryBindIdentity = ToolArgs.GetOptionalTrimmed(arguments, "bind_identity"),
                DiscoveryBindSecret = ToolArgs.GetOptionalTrimmed(arguments, "bind_secret"),
                Database = ToolArgs.GetOptionalTrimmed(arguments, "sql_database") ?? "master",
                IntegratedSecurity = ToolArgs.GetBoolean(arguments, "sql_integrated_security", defaultValue: true),
                Username = ToolArgs.GetOptionalTrimmed(arguments, "sql_username"),
                PasswordSecret = ToolArgs.GetOptionalTrimmed(arguments, "sql_password_secret"),
                Port = ToolArgs.ToPositiveInt32OrNull(arguments?.GetInt64("port"), maxInclusive: 65535),
                TrustServerCertificate = ToolArgs.GetBoolean(arguments, "sql_trust_server_certificate", defaultValue: false),
                CheckServices = ToolArgs.GetBoolean(arguments, "sql_check_services", defaultValue: true),
                IncludeSystemDatabases = ToolArgs.GetBoolean(arguments, "sql_include_system_databases", defaultValue: false),
                IncludeAgentJobs = ToolArgs.GetBoolean(arguments, "sql_include_agent_jobs", defaultValue: true),
                IncludeWaitStatistics = ToolArgs.GetBoolean(arguments, "sql_include_wait_statistics", defaultValue: false),
                IncludeAvailabilityGroups = ToolArgs.GetBoolean(arguments, "sql_include_availability_groups", defaultValue: false),
                MaxConcurrency = maxConcurrency
            },
            WindowsBackupProbeKind => new WindowsBackupProbeDefinition {
                Targets = CopyTargets(resolvedTargets),
                QueryTimeout = timeout,
                MaxConcurrency = maxConcurrency
            },
            _ => throw new ArgumentOutOfRangeException(nameof(normalizedKind), normalizedKind, "Unsupported enterprise probe kind.")
        };

        definition.Name = name;
        definition.Timeout = timeout;
        definition.PerTargetTimeout = timeout;
        definition.Retries = retries;
        definition.RetryDelay = retryDelay;
        return definition;
    }

    /// <summary>The first discovery setting in the request that CA discovery cannot apply, or null.</summary>
    private static string? FindUnsupportedPkiScope(JsonObject? arguments, bool includeTrusts, DirectoryDiscoveryFallback discoveryFallback) {
        foreach (var name in new[] { "include_domains", "exclude_domains", "include_domain_controllers", "exclude_domain_controllers" }) {
            if (ToolArgs.ReadDistinctStringArray(arguments?.GetArray(name)).Count > 0) {
                return name;
            }
        }

        if (includeTrusts) {
            return "include_trusts";
        }

        return discoveryFallback == DirectoryDiscoveryFallback.CurrentDomain ? "discovery_fallback=current_domain" : null;
    }

    private static bool ShouldDiscoverAuthorities(
        IReadOnlyList<string> resolvedTargets,
        string? domainName,
        string? forestName,
        DirectoryDiscoveryFallback discoveryFallback) {
        return resolvedTargets.Count == 0
               && (!string.IsNullOrWhiteSpace(domainName)
                   || !string.IsNullOrWhiteSpace(forestName)
                   || discoveryFallback != DirectoryDiscoveryFallback.None);
    }

    /// <summary>
    /// CA host names for follow-up tools, hosts with findings first because next actions use the first one.
    /// PKI targets are host\CA name strings, and failed discovery has no host.
    /// </summary>
    internal static IReadOnlyList<string> ResolvePkiHosts(ProbeResult result) {
        return (result.Children ?? new List<ProbeResult>())
            .Where(static child => child.Metadata?.ContainsKey("CertificationAuthority") == true)
            .OrderBy(static child => child.Status switch {
                ProbeStatus.Down => 0,
                ProbeStatus.Up => 2,
                _ => 1
            })
            .Select(static child => (child.Target ?? string.Empty).Trim())
            .Where(static host => host.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsSqlDiscoveryEnabled(
        JsonObject? arguments,
        IReadOnlyList<string> resolvedTargets,
        string? domainName,
        string? forestName,
        IReadOnlyList<string> includeDomains,
        bool includeTrusts,
        string? domainController,
        DirectoryDiscoveryFallback discoveryFallback) {
        return ToolArgs.GetBoolean(
            arguments,
            "sql_discover_from_active_directory",
            defaultValue: ShouldDiscoverSqlServers(
                resolvedTargets,
                domainName,
                forestName,
                includeDomains,
                includeTrusts,
                domainController,
                discoveryFallback));
    }

    private static bool ShouldDiscoverSqlServers(
        IReadOnlyList<string> resolvedTargets,
        string? domainName,
        string? forestName,
        IReadOnlyList<string> includeDomains,
        bool includeTrusts,
        string? domainController,
        DirectoryDiscoveryFallback discoveryFallback) {
        return resolvedTargets.Count == 0
               && (!string.IsNullOrWhiteSpace(domainName)
                   || !string.IsNullOrWhiteSpace(forestName)
                   || includeDomains.Count > 0
                   || includeTrusts
                   || !string.IsNullOrWhiteSpace(domainController)
                   || discoveryFallback != DirectoryDiscoveryFallback.None);
    }

    private static string[] CopyTargets(IReadOnlyList<string> values) {
        if (values.Count == 0) {
            return Array.Empty<string>();
        }

        var result = new string[values.Count];
        for (var i = 0; i < values.Count; i++) {
            result[i] = values[i];
        }

        return result;
    }
}
