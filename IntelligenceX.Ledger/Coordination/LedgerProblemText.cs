using System.Text.RegularExpressions;

namespace IntelligenceX.Ledger.Coordination;

/// <summary>Keeps report text fit for a public issue: no credentials, private paths or long identifiers.</summary>
internal static partial class LedgerProblemText {
    [GeneratedRegex(@"(?i)\b(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|(bearer|basic)\s+\S+)|[""']?[\w-]*(token|password|passwd|secret|api_?key|key|authorization)[\w-]*[""']?\s*[=:]\s*((bearer|basic|token)\s+)?(""[^""]*""|'[^']*'|[^\s,;}]+)")]
    private static partial Regex Secret();

    [GeneratedRegex(@"(?i)([a-z]:\\|\\\\|/(Users|home|Volumes|private|var|tmp)/)[^\s'""`,;)]*")]
    private static partial Regex PrivatePath();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b|\b[A-Za-z0-9+/=_-]{41,}\b")]
    private static partial Regex LongIdentifier();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    internal static string Clean(string text) {
        text = Secret().Replace(text, "[credential]");
        text = PrivatePath().Replace(text, "[path]");
        return LongIdentifier().Replace(text, "[id]").Trim();
    }

    /// <summary>The summary without numbers, case or spacing, so "timed out after 15 s" and "after 16 s" are one problem.</summary>
    internal static string Fingerprint(string summary) => Space().Replace(Number().Replace(summary.ToLowerInvariant(), "#"), " ").Trim();
}
