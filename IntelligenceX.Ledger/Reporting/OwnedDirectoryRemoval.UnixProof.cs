using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace IntelligenceX.Ledger.Reporting;

internal static partial class OwnedDirectoryRemoval {
    // Successful rmdir by name does not prove which directory was unlinked. Check the original open
    // descriptor as well, so moving it away and substituting an empty directory cannot produce success.
    internal static void RemoveVerifiedUnixDirectory(SafeFileHandle directory, Action remove) {
        const string unconfirmed = "temporary-removal-unconfirmed";
        if (!Darwin) {
            remove();
            try {
                _ = TemporaryTree.UnixIdentity(directory, out _, out var unlinked);
                if (!unlinked) throw new InvalidDataException(unconfirmed);
            } catch (IOException failure) {
                throw new InvalidDataException(unconfirmed, failure);
            }
            return;
        }

        // APFS reports the old link count even after rmdir. Subscribe on this descriptor alone and
        // require NOTE_DELETE. Renames, attribute changes and a successful syscall alone are insufficient.
        const short vnode = -4;
        const ushort addAndClear = 0x21;
        const uint deleted = 1;
        const ushort error = 0x4000;
        using var queue = UnixHandle(Kqueue());
        var watch = new KeventRecord { Descriptor = (nuint)Descriptor(directory), Filter = vnode,
            Flags = addAndClear, Events = deleted };
        try {
            var timeout = default(Timespec);
            if (Kevent(Descriptor(queue), ref watch, 1, out _, 0, in timeout) != 0) throw UnixError();
            remove();
            var count = Kevent(Descriptor(queue), ref watch, 0, out var observed, 1, in timeout);
            if (count < 0) throw new InvalidDataException(unconfirmed, UnixError());
            if (count != 1 || observed.Descriptor != watch.Descriptor || observed.Filter != vnode ||
                (observed.Flags & error) != 0 || (observed.Events & deleted) == 0)
                throw new InvalidDataException(unconfirmed);
        } finally {
            GC.KeepAlive(directory);
            GC.KeepAlive(queue);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct KeventRecord {
        internal nuint Descriptor;
        internal short Filter;
        internal ushort Flags;
        internal uint Events;
        internal nint Data;
        internal IntPtr UserData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec {
        internal nint Seconds;
        internal nint Nanoseconds;
    }

    [DllImport("libc", EntryPoint = "kqueue", SetLastError = true)]
    private static extern int Kqueue();

    [DllImport("libc", EntryPoint = "kevent", SetLastError = true)]
    private static extern int Kevent(int queue, ref KeventRecord change, int changes, out KeventRecord result,
        int capacity, in Timespec timeout);
}
