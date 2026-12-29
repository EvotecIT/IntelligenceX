using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace IntelligenceX.Ledger.Reporting;

internal static partial class OwnedDirectoryRemoval {
    private static bool Darwin => OperatingSystem.IsMacOS();
    private static int NoFollow => Darwin ? 0x100 : 0x20000;
    private static int DirectoryFlags => NoFollow | (Darwin ? 0x1100000 : 0x90000);
    private static int AtRemoveDirectory => Darwin ? 0x80 : 0x200;
    private const int NoEntry = 2;
    private const int OwnerAccess = 0x1C0; // 0700
    private const byte DirectoryEntry = 4;

    private static void ApplyUnix(string path, Guid? id, string marker, bool finalizing, Action<Stream>? verify, CancellationToken token, TemporaryTree? temporary) {
        using var root = UnixHandle(OpenAt(Darwin ? -2 : -100, "/", DirectoryFlags));
        var parents = new Stack<SafeFileHandle>();
        try {
            var parent = root;
            foreach (var segment in Path.GetDirectoryName(path)!.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
                parent = UnixHandle(OpenAt(Descriptor(parent), segment, DirectoryFlags));
                parents.Push(parent);
            }
            var name = Path.GetFileName(path);
            using var directory = UnixHandle(OpenAt(Descriptor(parent), name, DirectoryFlags));
            var mount = UnixMountIdentity(directory);
            if (mount != UnixMountIdentity(parent)) throw new InvalidDataException("mounted-scratch-content");
            var identity = OpenAt(Descriptor(directory), marker, NoFollow | (Darwin ? 0x1000004 : 0x80800));
            if (id is not { } expected) {
                if (identity >= 0) {
                    using var stream = new FileStream(UnixHandle(identity), FileAccess.Read);
                    verify?.Invoke(stream);
                } else if (Marshal.GetLastPInvokeError() != NoEntry) {
                    throw UnixError();
                } else if (temporary != null) {
                    if (!name.EndsWith(WorkspaceClaim, StringComparison.Ordinal) ||
                        !(temporary.ResumingWorkspace || temporary.ReviewedClaim))
                        throw new InvalidDataException("workspace-not-owned");
                    if (!temporary.ReviewedClaim && UnixEntries(directory).Count != 0)
                        throw new InvalidDataException("workspace-changed-after-approval");
                }
                if (temporary != null) {
                    temporary.Visit(directory, marker, token);
                    if (finalizing) {
                        temporary.VerifyRoot(directory);
                        if (UnixEntries(directory).Any(entry => entry.Name != marker)) throw new InvalidDataException("temporary-content-changed");
                        if (!name.EndsWith(WorkspaceClaim, StringComparison.Ordinal))
                            name = ClaimUnix(parent, name, name + WorkspaceClaim);
                        using var rebound = UnixHandle(OpenAt(Descriptor(parent), name, DirectoryFlags));
                        temporary.VerifyRoot(rebound);
                        if (identity >= 0) {
                            using var held = UnixHandle(OpenAt(Descriptor(directory), marker, NoFollow | (Darwin ? 0x1000004 : 0x80800)));
                            using var stream = new FileStream(held, FileAccess.Read);
                            verify!(stream);
                            Unlink(directory, marker, 0);
                        }
                        RemoveVerifiedUnixDirectory(directory, () => Unlink(parent, name, AtRemoveDirectory));
                    }
                } else RemoveUnixContents(directory, mount, marker, token, 0);
                return;
            }
            if (identity >= 0) {
                using var stream = new FileStream(UnixHandle(identity), FileAccess.Read);
                VerifyMarker(stream, expected);
            } else if (!finalizing || Marshal.GetLastPInvokeError() != NoEntry) {
                throw new InvalidDataException("scratch-identity-changed");
            }
            if (finalizing) {
                if (UnixEntries(directory).Any(entry => entry.Name != marker))
                    throw new InvalidDataException("final-cleanup-directory-not-empty");
                if (temporary != null) {
                    temporary.VerifyRoot(directory);
                    if (identity < 0) throw new InvalidDataException("scratch-identity-changed");
                    // Rebind the root as well. A new empty .retiring directory is outside this claim.
                    name = ClaimUnix(parent, name, expected.ToString("N") + ".finalizing");
                    using var rebound = UnixHandle(OpenAt(Descriptor(parent), name, DirectoryFlags));
                    temporary.VerifyRoot(rebound);
                    var claimed = ClaimUnix(directory, marker);
                    using var held = UnixHandle(OpenAt(Descriptor(directory), claimed, NoFollow | (Darwin ? 0x1000004 : 0x80800)));
                    using var stream = new FileStream(held, FileAccess.Read);
                    VerifyMarker(stream, expected);
                    Unlink(directory, claimed, 0);
                    RemoveVerifiedUnixDirectory(directory, () => Unlink(parent, name, AtRemoveDirectory));
                } else {
                    if (identity >= 0) Unlink(directory, marker, 0);
                    RemoveVerifiedUnixDirectory(directory, () => Unlink(parent, name, AtRemoveDirectory));
                }
            } else if (temporary != null) {
                temporary.Visit(directory, marker, token);
            } else {
                RemoveUnixContents(directory, mount, marker, token, 0);
            }
        } finally {
            while (parents.TryPop(out var parent)) parent.Dispose();
        }
    }

    private static void RemoveUnixContents(SafeFileHandle directory, long mount, string marker, CancellationToken token, int depth) {
        if (depth > MaximumDepth) throw new InvalidDataException("directory-too-deep");
        // Package caches make folders read-only. If this fails, removing an entry reports the reason.
        _ = ChangeMode(Descriptor(directory), OwnerAccess);
        foreach (var (name, type) in UnixEntries(directory)) {
            token.ThrowIfCancellationRequested();
            if (depth == 0 && name == marker) continue;
            if (type == DirectoryEntry) {
                using var child = UnixHandle(OpenAt(Descriptor(directory), name, DirectoryFlags));
                if (UnixMountIdentity(child) != mount) throw new InvalidDataException("mounted-scratch-content");
                RemoveUnixContents(child, mount, marker, token, depth + 1);
                Unlink(directory, name, AtRemoveDirectory);
            } else {
                // unlinkat removes the entry itself, never a link's target, and refuses a directory.
                Unlink(directory, name, 0);
            }
        }
    }

    private static long UnixMountIdentity(SafeFileHandle directory) {
        if (!Darwin) {
            foreach (var line in File.ReadLines("/proc/self/fdinfo/" + Descriptor(directory)))
                if (line.StartsWith("mnt_id:", StringComparison.Ordinal) && long.TryParse(line.AsSpan(7).Trim(), out var id))
                    return id;
            throw new InvalidDataException("scratch-mount-identity-unavailable");
        }

        // Darwin's 64-bit statfs ABI places fsid_t after the block sizes and five 64-bit counts.
        const int fileSystemIdOffset = 48;
        const int statFsBufferSize = 4096;
        var buffer = Marshal.AllocHGlobal(statFsBufferSize);
        try {
            if (FStatFs(Descriptor(directory), buffer) != 0) throw UnixError();
            return Marshal.ReadInt64(buffer, fileSystemIdOffset);
        } finally { Marshal.FreeHGlobal(buffer); }
    }

    private static List<(string Name, byte Type)> UnixEntries(SafeFileHandle directory, int limit = int.MaxValue) {
        if (!Environment.Is64BitProcess) throw new InvalidDataException("anchored-cleanup-unavailable");
        // A dup shares the original directory cursor and can hide entries on the final pass.
        var copy = OpenAt(Descriptor(directory), ".", DirectoryFlags);
        if (copy < 0) throw UnixError();
        var cursor = FdOpenDir(copy);
        if (cursor == IntPtr.Zero) {
            var error = UnixError();
            Close(copy);
            throw error;
        }
        try {
            var entries = new List<(string Name, byte Type)>();
            while (true) {
                var entry = Darwin && RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? ReadDirMacX64(cursor) : ReadDir(cursor);
                if (entry == IntPtr.Zero) {
                    if (Marshal.GetLastPInvokeError() != 0) throw UnixError();
                    return entries;
                }
                var offset = Darwin ? 21 : 19;
                var length = (ushort)Marshal.ReadInt16(entry, 16) - offset;
                if (length is <= 0 or > 1024) throw new InvalidDataException("unsupported-scratch-entry");
                var bytes = new byte[length];
                Marshal.Copy(entry + offset, bytes, 0, bytes.Length);
                var end = Array.IndexOf(bytes, (byte)0);
                if (end < 0) throw new InvalidDataException("unsupported-scratch-entry");
                string name;
                try { name = new UTF8Encoding(false, true).GetString(bytes, 0, end); }
                catch (DecoderFallbackException) { throw new InvalidDataException("unsupported-scratch-entry"); }
                if (name is not ("." or "..")) entries.Add((name, Marshal.ReadByte(entry, offset - 1)));
                if (entries.Count > limit) throw new InvalidDataException("measurement-limit");
            }
        } finally {
            CloseDir(cursor);
        }
    }

    private static SafeFileHandle UnixHandle(int fd) => fd < 0 ? throw UnixError() : new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    private static int Descriptor(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();
    private static IOException UnixError() => new("Unable to hold or remove the exact cleanup entry.",
        new Win32Exception(Marshal.GetLastPInvokeError()));

    private static string ClaimUnix(SafeFileHandle parent, string name, string? target = null) {
        target ??= ".ix-retiring-" + Guid.NewGuid().ToString("N");
        var fd = Descriptor(parent);
        try {
            // RENAME_EXCL on Darwin and RENAME_NOREPLACE on Linux.
            if ((Darwin ? RenameExclusive(fd, name, fd, target, 4) : RenameNoReplace(fd, name, fd, target, 1)) != 0)
                throw UnixError();
        } catch (EntryPointNotFoundException e) {
            throw new InvalidDataException("exclusive-claim-unavailable", e);
        } finally { GC.KeepAlive(parent); }
        return target;
    }

    [DllImport("libc", EntryPoint = "renameatx_np", SetLastError = true)]
    private static extern int RenameExclusive(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, int flags);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameNoReplace(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, int flags);

    private static void Unlink(SafeFileHandle parent, string name, int flags) {
        if (UnlinkAt(Descriptor(parent), name, flags) != 0) throw UnixError();
    }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", EntryPoint = "fchmod")]
    private static extern int ChangeMode(int fd, int mode);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);
    [DllImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
    private static extern IntPtr FdOpenDir(int fd);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)]
    private static extern IntPtr ReadDir(IntPtr directory);
    // Intel macOS uses the suffixed export for the 64-bit dirent layout. Darwin arm64 uses that layout for readdir.
    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)]
    private static extern IntPtr ReadDirMacX64(IntPtr directory);
    [DllImport("libc", EntryPoint = "closedir")]
    private static extern int CloseDir(IntPtr directory);
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int FStatFs(int fd, IntPtr buffer);
}
