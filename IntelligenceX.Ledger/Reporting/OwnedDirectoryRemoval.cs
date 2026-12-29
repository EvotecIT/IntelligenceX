namespace IntelligenceX.Ledger.Reporting;

/// <summary>Removes the content of a directory the Ledger created, only through a directory identity held open for the
/// operation. What the directory holds doesn't matter: checkouts, read-only files and pipes go too. Links are removed
/// without touching their targets, and another mounted volume is never entered.</summary>
internal static partial class OwnedDirectoryRemoval {
    internal const string WorkspaceClaim = ".ix-disposing";
    private const int MaximumDepth = 256;

    /// <summary>Empties a directory whose name already proves who created it. The directory and its marker stay, so a
    /// retry can check them again. A marker that is there is read through the held directory and has to pass
    /// <paramref name="verify"/>; content may have removed it, so a missing one doesn't stop the removal.</summary>
    internal static void Empty(string path, string marker, Action<Stream> verify, CancellationToken token) =>
        Apply(path, null, marker, finalizing: false, token, verify);

    internal static void Apply(string path, Guid? id, string marker, bool finalizing, CancellationToken token,
        Action<Stream>? verify = null, TemporaryTree? temporary = null) {
        if (OperatingSystem.IsWindows()) ApplyWindows(path, id, marker, finalizing, verify, token, temporary);
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) ApplyUnix(path, id, marker, finalizing, verify, token, temporary);
        else throw new InvalidDataException("anchored-cleanup-unavailable");
    }

    private static void VerifyMarker(Stream stream, Guid id) {
        Span<byte> bytes = stackalloc byte[16];
        if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length ||
            new Guid(bytes) != id || stream.ReadByte() != -1) throw new InvalidDataException("scratch-identity-changed");
    }
}
