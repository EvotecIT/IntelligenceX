namespace IntelligenceX.Ledger.Contracts;

/// <summary>GitHub repository identities used by coordination.</summary>
public static class CoordinationProjects {
    /// <summary>The owner in a valid, qualified GitHub repository reference.</summary>
    public static string? RepositoryOwner(string? value) =>
        GitHubProject(value) is { } name ? name[..name.IndexOf('/')] : null;

    /// <summary>Reads an owner and repository, accepting the optional Git transport suffix.</summary>
    public static string? GitHubProject(string? value) {
        if (value?.Split('/') is not [var owner, var repository] || !OwnerName(owner)) return null;
        if (repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repository = repository[..^4];
        return RepositoryName(repository) ? owner + "/" + repository : null;
    }

    /// <summary>Whether the value is a single GitHub owner name.</summary>
    public static bool OwnerName(string? value) => value is { Length: > 0 and <= 39 } &&
        char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>Uses the same case for qualified GitHub identities while keeping explicit project IDs exact.</summary>
    public static string ProjectKey(string value) => GitHubProject(value)?.ToLowerInvariant() ?? value;

    /// <summary>Reads an exact GitHub repository from a supported origin remote.</summary>
    public static string? GitHubOrigin(string? remote) {
        if (string.IsNullOrWhiteSpace(remote)) return null;
        var name = remote.Trim().TrimEnd('/');
        foreach (var prefix in new[] { "https://github.com/", "ssh://git@github.com/", "git@github.com:" }) {
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            return GitHubProject(name[prefix.Length..]);
        }
        return null;
    }

    /// <summary>Whether the value is a single GitHub repository name.</summary>
    public static bool RepositoryName(string? value) => value is { Length: > 0 and <= 100 } && value is not ("." or "..") &&
        !value.EndsWith(".git", StringComparison.OrdinalIgnoreCase) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
