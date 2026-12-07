namespace IntelligenceX.Ledger.Reporting;

/// <summary>Removes content only through a directory identity held open for the operation.</summary>
internal static partial class ScratchDirectoryRemoval {
    private const int MaximumDepth = 64;

    internal static void Apply(string path, Guid id, string marker, bool finalizing, CancellationToken token) {
        if (OperatingSystem.IsWindows()) ApplyWindows(path, id, marker, finalizing, token);
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) ApplyUnix(path, id, marker, finalizing, token);
        else throw new InvalidDataException("anchored-cleanup-unavailable");
    }

    private static void VerifyMarker(Stream stream, Guid id) {
        Span<byte> bytes = stackalloc byte[16];
        if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length ||
            new Guid(bytes) != id || stream.ReadByte() != -1) throw new InvalidDataException("scratch-identity-changed");
    }

    private static void CheckEntries(IEnumerable<string> names) {
        var entries = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (entries.Contains(".git") || entries.Contains("HEAD") && entries.Contains("objects") && entries.Contains("refs"))
            throw new InvalidDataException("git-checkout-present");
    }
}
