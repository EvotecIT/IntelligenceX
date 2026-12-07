using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace IntelligenceX.Ledger.Reporting;

internal static partial class ScratchDirectoryRemoval {
    private const uint ReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const uint OpenDirectoryOrFile = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;

    private static void ApplyWindows(string path, Guid id, string marker, bool finalizing, CancellationToken token) {
        var parents = new Stack<SafeFileHandle>();
        try {
            var root = Path.GetPathRoot(path) ?? throw new InvalidDataException("unsafe-cleanup-root");
            var parent = root;
            parents.Push(PinWindowsDirectory(parent));
            foreach (var segment in Path.GetRelativePath(root, Path.GetDirectoryName(path)!).Split(Path.DirectorySeparatorChar)) {
                if (segment == ".") continue;
                parent = Path.Combine(parent, segment);
                parents.Push(PinWindowsDirectory(parent));
            }
            using (PinWindowsDirectory(path)) {
                var identity = Path.Combine(path, marker);
                try {
                    if ((File.GetAttributes(identity) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new InvalidDataException("scratch-identity-changed");
                    using var stream = File.OpenRead(identity);
                    VerifyMarker(stream, id);
                } catch (FileNotFoundException) when (finalizing) { }
                if (finalizing) {
                    if (Directory.EnumerateFileSystemEntries(path).Any(entry => Path.GetFileName(entry) != marker))
                        throw new InvalidDataException("final-cleanup-directory-not-empty");
                    File.Delete(identity);
                } else {
                    RemoveWindowsContents(path, marker, token, 0);
                }
            }
            if (finalizing) Directory.Delete(path, recursive: false);
        } finally {
            while (parents.TryPop(out var handle)) handle.Dispose();
        }
    }

    private static SafeFileHandle PinWindowsDirectory(string path) {
        // Excluding write and delete sharing keeps this component from becoming a
        // junction or being renamed while a descendant pathname is used.
        var handle = CreateFileW(path, ReadAttributes, FileShare.Read, IntPtr.Zero, OpenExisting,
            OpenDirectoryOrFile | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException("Unable to hold the exact cleanup directory.", new Win32Exception(error));
        }
        try {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("path-identity-unconfirmed");
            return handle;
        } catch {
            handle.Dispose();
            throw;
        }
    }

    private static void RemoveWindowsContents(string path, string marker, CancellationToken token, int depth) {
        if (depth > MaximumDepth) throw new InvalidDataException("directory-too-deep");
        var entries = Directory.GetFileSystemEntries(path);
        CheckEntries(entries.Select(Path.GetFileName).OfType<string>());
        foreach (var entry in entries) {
            token.ThrowIfCancellationRequested();
            if (depth == 0 && Path.GetFileName(entry) == marker) continue;
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("linked-content");
            if (attributes.HasFlag(FileAttributes.Directory)) {
                using (PinWindowsDirectory(entry)) RemoveWindowsContents(entry, marker, token, depth + 1);
                Directory.Delete(entry, recursive: false);
            } else {
                File.Delete(entry);
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}
