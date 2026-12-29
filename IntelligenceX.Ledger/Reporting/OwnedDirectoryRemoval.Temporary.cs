using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace IntelligenceX.Ledger.Reporting;

internal static partial class OwnedDirectoryRemoval {
    // Automatic cleanup has narrower authority than an explicit owner delete. The last scan supplies
    // the allowlist. Never feed an independently enumerated tree to the unrestricted removal path.
    internal sealed class TemporaryTree(int limit, DateTimeOffset? workspaceApproval = null, HashSet<string>? remaining = null,
        string? reviewedRoot = null) {
        private readonly record struct Entry(long Identity, long Length, long Modified);
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private bool _removing;
        private long _rootId;

        internal void VerifyRoot(SafeFileHandle root) {
            if (!_removing || _entries.Count != 0 || Read(root, true).Identity != _rootId) throw Changed();
        }
        internal int Limit => limit;
        internal bool ReviewedClaim => workspaceApproval != null && remaining == null && reviewedRoot != null;
        internal bool ResumingWorkspace => workspaceApproval != null && remaining != null;

        // A partial removal changes directory mtimes. Bind the retry to the same directory identities
        // and a subset of the originally inspected files, including their sizes and write times.
        private const string ClaimPrefix = ".ix-retiring-";
        internal static string WorkspaceEntryClaim(string name) =>
            ClaimPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

        private static string Fingerprint(string path, Entry entry, bool claimed = false) {
            var name = Path.GetFileName(path);
            // Bind a Unix claim to the original parent, entry identity and metadata. After a crash
            // the name alone never authorizes removal of a replacement file.
            var key = claimed ? path : Path.Combine(Path.GetDirectoryName(path) ?? "", WorkspaceEntryClaim(name));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{entry.Identity}:{entry.Length}:{(entry.Length == -1 ? 0 : entry.Modified)}:{key}"))));
        }

        private bool PriorClaim(string path, Entry entry) => !OperatingSystem.IsWindows() && remaining != null &&
            Path.GetFileName(path).StartsWith(ClaimPrefix, StringComparison.Ordinal) &&
            remaining.Contains(Fingerprint(path, entry, claimed: true));

        internal string RootFingerprint => Fingerprint("", _entries[""])[..32];

        internal string Manifest() => string.Join("\n", _entries.Select(pair => Fingerprint(pair.Key, pair.Value)).Order(StringComparer.Ordinal));

        internal string Seal() {
            if (_removing || !_entries.ContainsKey("")) throw new InvalidDataException("temporary-scan-unavailable");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (path, entry) in _entries.OrderBy(e => e.Key, StringComparer.Ordinal))
                hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
                    $"{entry.Identity}:{entry.Length}:{entry.Modified}:{path}\0")));
            _rootId = _entries[""].Identity;
            _removing = true;
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        internal void Visit(SafeFileHandle root, string marker, CancellationToken token) {
            var mount = OperatingSystem.IsWindows() ? 0 : UnixMountIdentity(root);
            Walk(root, "", 0);
            if (_removing && _entries.Count != 0) throw Changed();

            void Check(string path, Entry entry) {
                if (path.Length == 0 && ReviewedClaim && Fingerprint(path, entry)[..32] != reviewedRoot)
                    throw new InvalidDataException("workspace-not-owned");
                if (!_removing && workspaceApproval is { } approved &&
                    (remaining == null ? entry.Modified > approved.UtcTicks : !remaining.Contains(Fingerprint(path, entry)) && !PriorClaim(path, entry)))
                    throw new InvalidDataException("workspace-changed-after-approval");
                if (_removing) {
                    if (!_entries.Remove(path, out var expected) || expected != entry) throw Changed();
                } else if (!_entries.TryAdd(path, entry)) throw Changed();
                else if (_entries.Count > limit + 1) throw new InvalidDataException("measurement-limit");
            }

            void Walk(SafeFileHandle folder, string path, int depth) {
                token.ThrowIfCancellationRequested();
                if (depth > MaximumDepth) throw new InvalidDataException("directory-too-deep");
                var before = Read(folder, true);
                Check(path, before);
                var unix = OperatingSystem.IsWindows() ? null : UnixEntries(folder, limit);
                var names = unix == null ? WindowsEntryNames(folder, limit) : unix.Select(e => e.Name).ToList();
                var special = workspaceApproval != null && unix != null ?
                    unix.Where(e => e.Type is 1 or 12).Select(e => e.Name).ToHashSet(StringComparer.Ordinal) : null;
                if (Read(folder, true) != before) throw Changed();
                if (_removing && workspaceApproval != null && !OperatingSystem.IsWindows()) {
                    _ = ChangeMode(Descriptor(folder), OwnerAccess);
                    if (names.Any(n => n.StartsWith(ClaimPrefix, StringComparison.Ordinal))) names = ClaimsFirst(names);
                }
                foreach (var name in names) {
                    token.ThrowIfCancellationRequested();
                    if (depth == 0 && name == marker) continue;
                    if (workspaceApproval is null && name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("git-checkout-present");
                    var key = Path.Combine(path, name);
                    if (special?.Contains(name) == true) {
                        var entry = ReadUnixSpecial(folder, name);
                        Check(key, entry);
                        if (_removing) {
                            var claim = PriorClaim(key, entry) ? name : ClaimUnix(folder, name, WorkspaceEntryClaim(name));
                            if (ReadUnixSpecial(folder, claim) != entry) throw Changed();
                            Unlink(folder, claim, 0);
                        }
                        continue;
                    }
                    using var child = Open(folder, name, _removing, out var directory);
                    var observed = Read(child, directory);
                    if (directory) {
                        if (!OperatingSystem.IsWindows() && UnixMountIdentity(child) != mount)
                            throw new InvalidDataException("mounted-scratch-content");
                        Walk(child, key, depth + 1);
                    } else Check(key, observed);
                    if (!_removing) continue;
                    if (OperatingSystem.IsWindows()) DeleteWindowsEntry(child);
                    else {
                        // Claim a fresh name first. A writer recreating the original name keeps its entry.
                        // Removing children changes a directory's timestamp. Only rmdir may remove it.
                        var claimed = workspaceApproval == null ? ClaimUnix(folder, name) :
                            PriorClaim(key, observed) ? name : ClaimUnix(folder, name, WorkspaceEntryClaim(name));
                        using var current = Open(folder, claimed, false, out var stillDirectory);
                        if (stillDirectory != directory) throw Changed();
                        var actual = Read(current, directory);
                        if (directory ? actual.Identity != observed.Identity : actual != observed) throw Changed();
                        Unlink(folder, claimed, directory ? AtRemoveDirectory : 0);
                    }
                }
                if (!_removing && Read(folder, true) != before) throw Changed();
            }
        }

        // A fresh approval may include both a recreated entry and a previous claim of that name.
        // Remove the already inspected destinations first, even if they form a longer chain.
        private static List<string> ClaimsFirst(List<string> names) {
            var pending = names.ToHashSet(StringComparer.Ordinal);
            var ordered = new List<string>(names.Count);
            var chain = new Stack<string>();
            foreach (var first in names) {
                for (var name = first; pending.Remove(name); name = WorkspaceEntryClaim(name)) chain.Push(name);
                while (chain.TryPop(out var entry)) ordered.Add(entry);
            }
            return ordered;
        }

        // FIFOs and sockets cannot be inspected as ordinary seekable files. Read metadata relative
        // to the held parent without opening an endpoint or following a link, including after rename.
        private static Entry ReadUnixSpecial(SafeFileHandle folder, string name) {
            var arch = RuntimeInformation.ProcessArchitecture;
            var buffer = Marshal.AllocHGlobal(512);
            try {
                var status = Darwin && arch == Architecture.X64 ? StatAtMacX64(Descriptor(folder), name, buffer, 0x20) :
                    StatAt(Descriptor(folder), name, buffer, Darwin ? 0x20 : 0x100);
                if (status != 0) throw UnixError();
                var kind = Marshal.ReadInt16(buffer, Darwin ? 4 : arch == Architecture.X64 ? 24 : 16) & 0xF000;
                if (kind is not (0x1000 or 0xC000)) throw Changed();
                var offset = Darwin ? 48 : 88;
                var modified = DateTimeOffset.FromUnixTimeSeconds(Marshal.ReadInt64(buffer, offset)).UtcTicks +
                    Marshal.ReadInt64(buffer, offset + 8) / 100;
                return new(Marshal.ReadInt64(buffer, 8), -kind, modified);
            } finally {
                Marshal.FreeHGlobal(buffer);
                GC.KeepAlive(folder);
            }
        }

        [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
        private static extern int StatAt(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr buffer, int flags);

        [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
        private static extern int StatAtMacX64(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr buffer, int flags);

        private static InvalidDataException Changed() => new("temporary-content-changed");

        private SafeFileHandle Open(SafeFileHandle parent, string name, bool delete, out bool directory) {
            var handle = OperatingSystem.IsWindows() ? OpenWindowsEntry(parent, name, delete) :
                OpenUnix(parent, name);
            try {
                if (OperatingSystem.IsWindows()) {
                    var attributes = WindowsAttributes(handle);
                    var link = attributes.HasFlag(FileAttributes.ReparsePoint);
                    if (link && workspaceApproval is null) throw new InvalidDataException("linked-content");
                    directory = !link && attributes.HasFlag(FileAttributes.Directory);
                } else {
                    _ = UnixIdentity(handle, out var kind);
                    directory = kind == 0x4000;
                    if (!directory && kind != 0x8000 && !(kind == 0xA000 && workspaceApproval != null)) throw new InvalidDataException("unsupported-scratch-entry");
                }
                return handle;
            } catch {
                handle.Dispose();
                throw;
            }
        }

        private SafeFileHandle OpenUnix(SafeFileHandle parent, string name) {
            var fd = OpenAt(Descriptor(parent), name, NoFollow | (Darwin ? 0x1000004 : 0x80800));
            // An explicit workspace disposal includes links. Open only the link itself (O_SYMLINK or O_PATH).
            if (fd < 0 && workspaceApproval != null && Marshal.GetLastPInvokeError() == (Darwin ? 62 : 40))
                fd = OpenAt(Descriptor(parent), name, Darwin ? 0x1200000 : 0x2a0000);
            return UnixHandle(fd);
        }

        private static Entry Read(SafeFileHandle handle, bool directory) {
            long id;
            bool link;
            if (OperatingSystem.IsWindows()) {
                // FILE_ID_INFO holds the volume serial number followed by the 128-bit file ID.
                if (!GetFileId(handle, 18, out var info, 24) || info.High != 0)
                    throw new InvalidDataException("temporary-identity-unavailable");
                id = info.Low;
                link = WindowsAttributes(handle).HasFlag(FileAttributes.ReparsePoint);
            } else {
                id = UnixIdentity(handle, out var kind);
                link = kind == 0xA000;
            }
            // Linux O_PATH descriptors for symlinks are not seekable. Bind the link itself by type, identity and mtime.
            return new(id, directory ? -1 : link ? -2 : RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle).Ticks);
        }

        private static long UnixIdentity(SafeFileHandle handle, out int kind) => UnixIdentity(handle, out kind, out _);

        internal static long UnixIdentity(SafeFileHandle handle, out int kind, out bool unlinked) {
            // 64-bit Darwin and Linux x64/arm64 stat have st_ino at offset 8. st_mode varies by ABI.
            var arch = RuntimeInformation.ProcessArchitecture;
            if (arch is not (Architecture.X64 or Architecture.Arm64)) throw new InvalidDataException("temporary-identity-unavailable");
            var buffer = Marshal.AllocHGlobal(512);
            try {
                var status = Darwin && arch == Architecture.X64 ? StatMacX64(Descriptor(handle), buffer) : Stat(Descriptor(handle), buffer);
                if (status != 0) throw UnixError();
                kind = Marshal.ReadInt16(buffer, Darwin ? 4 : arch == Architecture.X64 ? 24 : 16) & 0xF000;
                // Linux st_nlink is unsigned long at offset 16 on x64 and uint at 20 on arm64.
                // APFS can retain the old link count for an open directory, so Darwin uses NOTE_DELETE.
                unlinked = !Darwin && (arch == Architecture.X64 ? Marshal.ReadInt64(buffer, 16) : Marshal.ReadInt32(buffer, 20)) == 0;
                return Marshal.ReadInt64(buffer, 8);
            } finally { Marshal.FreeHGlobal(buffer); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileId { internal long Volume, Low, High; }

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetFileId(SafeFileHandle handle, int type, out FileId info, int size);

        [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
        private static extern int Stat(int fd, IntPtr buffer);

        [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
        private static extern int StatMacX64(int fd, IntPtr buffer);
    }
}
