namespace IntelligenceX.Ledger.Reporting;

/// <summary>Removes the content of a directory the Ledger created, only through a directory identity held open for the
/// operation. What the directory holds doesn't matter: checkouts, read-only files and pipes go too. Links are removed
/// without touching their targets, and another mounted volume is never entered.</summary>
internal static partial class OwnedDirectoryRemoval {
    private const int MaximumDepth = 256;

    /// <summary>Empties a directory that needs no identity marker. The directory itself stays.</summary>
    internal static void Empty(string path, CancellationToken token) => Apply(path, null, "", finalizing: false, token);

    internal static void Apply(string path, Guid? id, string marker, bool finalizing, CancellationToken token) {
        if (OperatingSystem.IsWindows()) ApplyWindows(path, id, marker, finalizing, token);
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) ApplyUnix(path, id, marker, finalizing, token);
        else throw new InvalidDataException("anchored-cleanup-unavailable");
    }

    private static void VerifyMarker(Stream stream, Guid id) {
        Span<byte> bytes = stackalloc byte[16];
        if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length ||
            new Guid(bytes) != id || stream.ReadByte() != -1) throw new InvalidDataException("scratch-identity-changed");
    }
}
