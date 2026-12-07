namespace IntelligenceX.Ledger.Contracts;

/// <summary>Repository names used for the fleet's GitHub organization policy.</summary>
public static class CoordinationProjects {
    /// <summary>The short name in an explicit EvotecIT repository reference, if valid.</summary>
    public static string? EvotecRepository(string? value) =>
        value?.Split('/') is [var owner, var repository] && owner.Equals("EvotecIT", StringComparison.OrdinalIgnoreCase) &&
        RepositoryName(repository) ? repository : null;

    /// <summary>Whether the value is a single GitHub repository name.</summary>
    public static bool RepositoryName(string? value) => value is { Length: > 0 and <= 100 } && value is not ("." or "..") &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
