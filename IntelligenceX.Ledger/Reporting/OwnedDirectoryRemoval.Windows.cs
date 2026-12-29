using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace IntelligenceX.Ledger.Reporting;

internal static partial class OwnedDirectoryRemoval {
    private const uint ListDirectory = 0x1;
    private const uint ReadAttributes = 0x80;
    private const uint WriteAttributes = 0x100;
    private const uint DeleteAccess = 0x10000;
    private const uint SynchronizeAccess = 0x100000;
    private const uint OpenExisting = 3;
    private const uint OpenDirectoryOrFile = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint DontReparse = 0x1000;
    private const uint SynchronousIo = 0x20;
    private const int SharingViolation = 32;
    private const int MaximumAncestorRetries = 5;
    private const int InitialRetryMilliseconds = 25;
    private const int InvalidFunction = 1;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;
    private const int NoMoreFiles = unchecked((int)0x80000006);
    private const int NoSuchFile = unchecked((int)0xC000000F);

    private static void ApplyWindows(string path, Guid? id, string marker, bool finalizing, Action<Stream>? verify,
        CancellationToken token, TemporaryTree? temporary) {
        var root = Path.GetPathRoot(path) ?? throw new InvalidDataException("unsafe-cleanup-root");
        using var rootHandle = CreateFileW(root, ListDirectory | ReadAttributes, FileShare.Read, IntPtr.Zero,
            OpenExisting, OpenDirectoryOrFile | OpenReparsePoint, IntPtr.Zero);
        if (rootHandle.IsInvalid) throw WindowsError(Marshal.GetLastPInvokeError());
        CheckWindowsEntry(rootHandle, directory: true);

        var parents = new Stack<SafeFileHandle>();
        try {
            var parent = rootHandle;
            var retries = 0;
            foreach (var segment in Path.GetRelativePath(root, Path.GetDirectoryName(path)!).Split(Path.DirectorySeparatorChar)) {
                if (segment == ".") continue;
                // An ancestor shared with other jobs can briefly be open for writing. Keep the same
                // no-reparse and sharing rules. Spend one retry budget across the whole parent chain,
                // before opening the target or touching any content.
                while (true) {
                    token.ThrowIfCancellationRequested();
                    try {
                        parent = OpenWindowsEntry(parent, segment, delete: false);
                        break;
                    } catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: SharingViolation } &&
                        retries < MaximumAncestorRetries) {
                        if (token.WaitHandle.WaitOne(InitialRetryMilliseconds << retries++)) token.ThrowIfCancellationRequested();
                    }
                }
                parents.Push(parent);
                CheckWindowsEntry(parent, directory: true);
            }
            using var target = OpenWindowsEntry(parent, Path.GetFileName(path), delete: finalizing);
            CheckWindowsEntry(target, directory: true);
            var entries = WindowsEntryNames(target, temporary?.Limit ?? int.MaxValue);
            if (id is not { } expected) {
                if (entries.Contains(marker, StringComparer.Ordinal)) {
                    using var held = OpenWindowsEntry(target, marker, delete: finalizing);
                    CheckWindowsEntry(held, directory: false);
                    using var stream = new FileStream(held, FileAccess.Read);
                    verify?.Invoke(stream);
                    if (temporary != null) {
                        temporary.Visit(target, marker, token);
                        if (finalizing) {
                            temporary.VerifyRoot(target);
                            if (WindowsEntryNames(target).Any(name => name != marker)) throw new InvalidDataException("temporary-content-changed");
                            DeleteWindowsEntry(held);
                        }
                    }
                } else if (temporary != null) {
                    if (!temporary.ResumingWorkspace || entries.Count != 0) throw new InvalidDataException("workspace-not-owned");
                    temporary.Visit(target, marker, token);
                    if (finalizing) temporary.VerifyRoot(target);
                }
                if (temporary == null) RemoveWindowsContents(target, entries, marker, token, 0);
                else if (finalizing) DeleteWindowsEntry(target);
                return;
            }
            var identityPresent = entries.Contains(marker, StringComparer.Ordinal);
            if (finalizing && temporary != null) {
                temporary.VerifyRoot(target);
                if (!identityPresent) throw new InvalidDataException("scratch-identity-changed");
            }
            if (identityPresent) {
                using var identity = OpenWindowsEntry(target, marker, delete: finalizing);
                CheckWindowsEntry(identity, directory: false);
                using (var stream = new FileStream(identity, FileAccess.Read)) {
                    VerifyMarker(stream, expected);
                    if (finalizing) {
                        if (entries.Any(name => name != marker)) throw new InvalidDataException("final-cleanup-directory-not-empty");
                        DeleteWindowsEntry(identity);
                    }
                }
            } else if (!finalizing) {
                throw new InvalidDataException("scratch-identity-changed");
            }

            if (finalizing) {
                if (!identityPresent && entries.Count != 0) throw new InvalidDataException("final-cleanup-directory-not-empty");
                DeleteWindowsEntry(target);
            } else if (temporary != null) {
                temporary.Visit(target, marker, token);
            } else {
                RemoveWindowsContents(target, entries, marker, token, 0);
            }
        } finally {
            while (parents.TryPop(out var handle)) handle.Dispose();
        }
    }

    private static SafeFileHandle OpenWindowsEntry(SafeFileHandle parent, string name, bool delete) {
        if (name.Length == 0 || name is "." or ".." || name.Contains('\\') || name.Contains('/') || name.Contains(':'))
            throw new InvalidDataException("unsupported-scratch-entry");
        var text = Marshal.StringToHGlobalUni(name);
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try {
            var length = checked((ushort)(name.Length * sizeof(char)));
            Marshal.StructureToPtr(new UnicodeString(length, checked((ushort)(length + sizeof(char))), text), pointer, false);
            var attributes = new ObjectAttributes {
                Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(),
                ObjectName = pointer, Attributes = DontReparse
            };
            var access = ListDirectory | ReadAttributes | SynchronizeAccess | (delete ? DeleteAccess | WriteAttributes : 0);
            var status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0,
                FileShare.Read, 1, OpenReparsePoint | SynchronousIo, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status >= 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
            throw WindowsError(unchecked((int)RtlNtStatusToDosError(status)));
        } finally {
            Marshal.FreeHGlobal(pointer);
            Marshal.FreeHGlobal(text);
        }
    }

    private static void CheckWindowsEntry(SafeFileHandle handle, bool directory) {
        var attributes = WindowsAttributes(handle);
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("linked-content");
        if (attributes.HasFlag(FileAttributes.Directory) != directory) throw new InvalidDataException("path-identity-unconfirmed");
    }

    private static FileAttributes WindowsAttributes(SafeFileHandle handle) {
        const int attributeTagInformation = 9;
        if (!GetFileInformationByHandleEx(handle, attributeTagInformation, out var information, sizeof(uint) * 2))
            throw WindowsError(Marshal.GetLastPInvokeError());
        return information.Attributes;
    }

    private static List<string> WindowsEntryNames(SafeFileHandle directory, int limit = int.MaxValue) {
        const int fileNamesInformation = 12;
        const int headerSize = 12;
        const int capacity = 16 * 1024;
        var buffer = Marshal.AllocHGlobal(capacity);
        try {
            var entries = new List<string>();
            var restart = true;
            while (true) {
                var status = NtQueryDirectoryFile(directory, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var io, buffer,
                    capacity, fileNamesInformation, false, IntPtr.Zero, restart);
                if (status == NoMoreFiles || restart && status == NoSuchFile) return entries;
                if (status < 0) throw WindowsError(unchecked((int)RtlNtStatusToDosError(status)));
                restart = false;
                var length = io.Information.ToInt64();
                if (length is < headerSize or > capacity) throw new InvalidDataException("unsupported-scratch-entry");
                for (var offset = 0; ; ) {
                    if (offset > length - headerSize) throw new InvalidDataException("unsupported-scratch-entry");
                    var next = Marshal.ReadInt32(buffer, offset);
                    var nameBytes = Marshal.ReadInt32(buffer, offset + 8);
                    if (nameBytes <= 0 || nameBytes % 2 != 0 || nameBytes > length - offset - headerSize)
                        throw new InvalidDataException("unsupported-scratch-entry");
                    var name = Marshal.PtrToStringUni(buffer + offset + headerSize, nameBytes / 2)!;
                    if (name is not ("." or "..")) entries.Add(name);
                    if (entries.Count > limit) throw new InvalidDataException("measurement-limit");
                    if (next == 0) break;
                    if (next < headerSize + nameBytes || offset + (long)next > length - headerSize)
                        throw new InvalidDataException("unsupported-scratch-entry");
                    offset += next;
                }
            }
        } finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void RemoveWindowsContents(SafeFileHandle directory, List<string> entries, string marker,
        CancellationToken token, int depth) {
        if (depth > MaximumDepth) throw new InvalidDataException("directory-too-deep");
        foreach (var name in entries) {
            token.ThrowIfCancellationRequested();
            if (depth == 0 && name == marker) continue;
            using var entry = OpenWindowsEntry(directory, name, delete: true);
            // The handle is the link itself, not its target, so a link is removed without entering it.
            if ((WindowsAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                RemoveWindowsContents(entry, WindowsEntryNames(entry), marker, token, depth + 1);
            DeleteWindowsEntry(entry);
        }
    }

    private static void DeleteWindowsEntry(SafeFileHandle entry) {
        // Git keeps its objects read-only, which the original disposition refuses to delete.
        const int extendedDispositionInformation = 21;
        uint deletePosixIgnoringReadOnly = 0x1 | 0x2 | 0x10;
        if (SetFileInformationByHandle(entry, extendedDispositionInformation, ref deletePosixIgnoringReadOnly, sizeof(uint))) return;
        // Volumes without the extended form (such as exFAT) still support the original one, once the entry is writable.
        if (Marshal.GetLastPInvokeError() is not (InvalidFunction or NotSupported or InvalidParameter))
            throw WindowsError(Marshal.GetLastPInvokeError());
        const int basicInformation = 0;
        var attributes = WindowsAttributes(entry);
        if (attributes.HasFlag(FileAttributes.ReadOnly)) {
            attributes &= ~FileAttributes.ReadOnly;
            // Zero leaves a time as it is, and zero attributes would mean no change, so an entry with none left is normal.
            var writable = new FileBasicInformation { Attributes = attributes == 0 ? FileAttributes.Normal : attributes };
            if (!SetFileInformationByHandle(entry, basicInformation, ref writable, Marshal.SizeOf<FileBasicInformation>()))
                throw WindowsError(Marshal.GetLastPInvokeError());
        }
        const int dispositionInformation = 4;
        byte delete = 1;
        if (!SetFileInformationByHandle(entry, dispositionInformation, ref delete, sizeof(byte)))
            throw WindowsError(Marshal.GetLastPInvokeError());
    }

    private static IOException WindowsError(int code) => new("Unable to hold or remove the exact cleanup entry.", new Win32Exception(code));

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct UnicodeString(ushort Length, ushort MaximumLength, IntPtr Buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes {
        internal int Length;
        internal IntPtr RootDirectory;
        internal IntPtr ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor;
        internal IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock {
        internal IntPtr Status;
        internal IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInformation {
        internal FileAttributes Attributes;
        internal uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal FileAttributes Attributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out FileAttributeTagInformation information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte disposition, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref uint flags, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref FileBasicInformation basic, int size);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock io, IntPtr allocationSize, uint flags, FileShare share, uint disposition, uint options,
        IntPtr extendedAttributes, uint extendedAttributesLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryFile(SafeFileHandle directory, IntPtr @event, IntPtr apcRoutine, IntPtr apcContext,
        out IoStatusBlock io, IntPtr buffer, int length, int informationClass,
        [MarshalAs(UnmanagedType.U1)] bool singleEntry, IntPtr name, [MarshalAs(UnmanagedType.U1)] bool restartScan);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
