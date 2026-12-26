using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    /// <summary>The calls of macOS on Arm64 whose structures or numbers are not Linux's.</summary>
    private static partial class MacOS
    {
        /// <summary><c>struct flock</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Range
        {
            public long Start, Length;
            public int Process;
            public short Type, Whence;
        }

        /// <summary><c>struct stat</c>.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct Status
        {
            [FieldOffset(0)]
            public uint Device;

            [FieldOffset(4)]
            public ushort Mode;

            [FieldOffset(6)]
            public ushort Links;

            [FieldOffset(8)]
            public long Number;

            [FieldOffset(24)]
            public uint Special;

            [FieldOffset(32)]
            public Time Accessed;

            [FieldOffset(48)]
            public Time Modified;

            [FieldOffset(64)]
            public Time Changed;

            [FieldOffset(96)]
            public long Size;

            [FieldOffset(104)]
            public long Blocks;

            [FieldOffset(112)]
            public uint BlockSize;
        }

        public static long Open(string path, FileMode mode, FileAccess access, int permissions, out SafeFileHandle file)
        {
            const int Create = 0x200, Truncate = 0x400, Exclusive = 0x800, CloseOnExecute = 0x1000000;
            int flags = CloseOnExecute
                | access switch
                {
                    FileAccess.Read => 0,
                    FileAccess.Write => 1,
                    _ => 2,
                }
                | mode switch
                {
                    FileMode.CreateNew => Create | Exclusive,
                    FileMode.Create => Create | Truncate,
                    FileMode.OpenOrCreate => Create,
                    FileMode.Truncate => Truncate,
                    _ => 0,
                };

            int result;
            do
            {
                result = open(path, flags, 0, 0, 0, 0, 0, 0, permissions);
            }
            while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);

            long answer = HostKernel.Answer(result);
            file = new SafeFileHandle(result, ownsHandle: true);
            return Math.Min(answer, 0);
        }

        // The kinds of a lock, by Linux's numbers: F_RDLCK, F_WRLCK and F_UNLCK
        private static ReadOnlySpan<short> Types => [1, 3, 2];

        public static long Lock(SafeFileHandle file, int command, ref FileLock range)
        {
            if (range.Type is < 0 or > 2)
            {
                return -(long)LinuxErrno.Invalid;
            }

            // (F_GETLK, F_SETLK and F_SETLKW, and those of an open file)
            int number = command switch
            {
                5 => 7,
                6 => 8,
                7 => 9,
                36 => 92,
                37 => 90,
                38 => 91,
                _ => throw new UnreachableException(),
            };
            var asked = new Range
            {
                Start = range.Start,
                Length = range.Length,
                Process = range.Process,
                Type = Types[range.Type],
                Whence = range.Whence,
            };

            int result;
            do
            {
                result = fcntl(file, number, 0, 0, 0, 0, 0, 0, ref asked);
            }
            while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);

            if (result != -1)
            {
                range = new FileLock
                {
                    Start = asked.Start,
                    Length = asked.Length,
                    Process = asked.Process,
                    Type = (short)Types.IndexOf(asked.Type),
                    Whence = asked.Whence,
                };
            }

            return HostKernel.Answer(result);
        }

        public static long GetStatus(SafeFileHandle file, out FileStatus status) => Convert(fstat(file, out var found), in found, out status);

        public static long GetStatus(string path, int flags, out FileStatus status) =>
            Convert(flags == 0 ? stat(path, out var found) : lstat(path, out found), in found, out status);

        private static long Convert(int result, in Status found, out FileStatus status)
        {
            status = new FileStatus
            {
                DeviceMajor = found.Device >> 24,
                DeviceMinor = found.Device & 0xffffff,
                Number = found.Number,
                Mode = found.Mode,
                Links = found.Links,
                SpecialMajor = found.Special >> 24,
                SpecialMinor = found.Special & 0xffffff,
                Size = found.Size,
                Blocks = found.Blocks,
                BlockSize = found.BlockSize,
                Accessed = found.Accessed,
                Modified = found.Modified,
                Changed = found.Changed,
            };
            return HostKernel.Answer(result);
        }

        /// <summary>
        /// The flags of <c>msync</c>. <c>MS_INVALIDATE</c> is left out: every mapping of a file has the same pages, so that
        /// it does nothing on Linux, and here it drops pages.
        /// </summary>
        public static int SynchronizationOf(int flags)
        {
            const int LinuxSynchronous = 4, Asynchronous = 1, Synchronous = 0x10;
            return (flags & LinuxSynchronous) != 0 ? Synchronous : Asynchronous;
        }

        /// <summary>Linux's number for an error: the two have the first 34 in common, but for one.</summary>
        public static LinuxErrno ErrnoOf(int number) => number switch
        {
            11 => LinuxErrno.Deadlock,
            <= 34 => (LinuxErrno)number,
            35 => LinuxErrno.Again,
            45 or 102 => LinuxErrno.NotSupported,
            60 => LinuxErrno.TimedOut,
            62 => LinuxErrno.TooManyLinks,
            63 => LinuxErrno.NameTooLong,
            66 => LinuxErrno.NotEmpty,
            69 => LinuxErrno.Quota,
            70 => LinuxErrno.Stale,
            77 => LinuxErrno.NoLocks,
            78 => LinuxErrno.NotImplemented,
            84 => LinuxErrno.Overflow,
            92 => LinuxErrno.IllegalSequence,
            _ => LinuxErrno.IO,
        };

        // The last argument of these two is one that the C function does not name. Such ones are on the stack here,
        // wherever the others are: the numbers before it take the registers that are left
        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int open(string path, int flags, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, int permissions);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int fcntl(
            SafeFileHandle file, int command, nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, ref Range argument);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int fstat(SafeFileHandle file, out Status status);

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int stat(string path, out Status status);

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int lstat(string path, out Status status);
    }
}
