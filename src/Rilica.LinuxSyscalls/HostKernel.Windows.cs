using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    /// <summary>What of these calls Windows has in another form.</summary>
    private static partial class Windows
    {
        /// <summary>Which file it is, whatever it is called.</summary>
        private readonly record struct FileKey(ulong Volume, UInt128 Number);

        private const int BasicInformation = 0, StandardInformation = 1, AttributeTagInformation = 9, IdInformation = 18, RenameInformation = 22;

        // ---- What a file is ----

        [StructLayout(LayoutKind.Sequential)]
        private struct Basic
        {
            public long Created, Accessed, Written, Changed;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Standard
        {
            public long Allocated, Size;
            public uint Links;
            public byte IsDeleted, IsDirectory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag
        {
            public uint Attributes, Tag;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Id
        {
            public ulong Volume, Low, High;
        }

        /// <summary><c>BY_HANDLE_FILE_INFORMATION</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Information
        {
            public uint Attributes;
            public fixed uint Times[6];
            public uint Volume, SizeHigh, SizeLow, Links, NumberHigh, NumberLow;
        }

        public static long GetStatus(string path, int flags, out FileStatus status)
        {
            const int NothingToOpen = 1920, NoFollow = 0x100;
            using var file = CreateFile(Extended(path), ReadAttributes, ShareAll, 0, OpenExisting, Directories | (flags != 0 ? TheLinkItself : 0), 0);
            if (file.IsInvalid)
            {
                // (a socket, say, which leads nowhere)
                status = default;
                return flags == 0 && Marshal.GetLastPInvokeError() == NothingToOpen ? GetStatus(path, NoFollow, out status) : LastError();
            }

            return GetStatus(file, out status);
        }

        public static long GetStatus(SafeFileHandle file, out FileStatus status)
        {
            const uint ReadOnly = 1, Directory = 0x10, ReparsePoint = 0x400, SymbolicLink = 0xa000000c, Junction = 0xa0000003, Socket = 0x80000023;
            status = default;
            if (!TryGetKey(file, out var key)
                || !GetFileInformation(file, BasicInformation, out Basic basic, (uint)sizeof(Basic))
                || !GetFileInformation(file, StandardInformation, out Standard standard, (uint)sizeof(Standard)))
            {
                return LastError();
            }

            // (a name that stands for another one, and not the other things that a file system keeps so: a file of a
            // cloud's that is not here yet is a file)
            AttributeTag tag = default;
            if ((basic.Attributes & ReparsePoint) != 0)
            {
                GetFileInformation(file, AttributeTagInformation, out tag, (uint)sizeof(AttributeTag));
            }

            uint volume = (uint)key.Volume;
            status = new FileStatus
            {
                DeviceMajor = volume >> 20,
                DeviceMinor = volume & 0xfffff,
                Number = (long)(ulong)(key.Number ^ (key.Number >> 64)),
                Mode = tag.Tag is SymbolicLink or Junction ? (ushort)0xa1ff
                    : tag.Tag == Socket ? (ushort)0xc1ff
                    : (basic.Attributes & Directory) != 0 ? (ushort)0x41ed
                    : (basic.Attributes & ReadOnly) != 0 ? (ushort)0x8124 : (ushort)0x81a4,
                Links = standard.Links,
                Size = standard.Size,
                BlockSize = (uint)ProgramMemory.PageSize,
                Blocks = (standard.Allocated + 511) / 512,
                Accessed = TimeOf(basic.Accessed),
                Modified = TimeOf(basic.Written),
                Changed = TimeOf(basic.Changed),
            };

            // (a program asks before it uses what another process has added to a file)
            FollowGrowth(file);
            return 0;

            static Time TimeOf(long fileTime)
            {
                const long Epoch = 116444736000000000;
                var (seconds, ticks) = Math.DivRem(fileTime - Epoch, TimeSpan.TicksPerSecond);
                return ticks < 0
                    ? new() { Seconds = seconds - 1, Nanoseconds = (uint)(ticks + TimeSpan.TicksPerSecond) * 100 }
                    : new() { Seconds = seconds, Nanoseconds = (uint)ticks * 100 };
            }
        }

        private static bool TryGetKey(SafeFileHandle file, out FileKey key)
        {
            if (GetFileInformation(file, IdInformation, out Id id, (uint)sizeof(Id)))
            {
                key = new(id.Volume, new UInt128(id.High, id.Low));
                return true;
            }

            // (not every file system has numbers of 128 bits)
            bool isKnown = GetFileInformationByHandle(file, out var information);
            key = new(information.Volume, ((ulong)information.NumberHigh << 32) | information.NumberLow);
            return isKnown;
        }

        // ---- Names ----

        /// <summary>
        /// Gives a file another name, also where that is the name of one that is open: programs that write a file anew
        /// under another name rely on that, and <c>MoveFileEx</c>, which .NET calls, refuses it. That the file may not be
        /// written is no matter either. False where the file system cannot do this.
        /// </summary>
        public static bool Rename(string from, string to)
        {
            const uint ReplaceExisting = 1, AsPosixHasIt = 2, IgnoreReadOnly = 0x40;
            using var file = CreateFile(Extended(from), DeleteAccess, ShareAll, 0, OpenExisting, Directories | TheLinkItself, 0);
            if (file.IsInvalid)
            {
                return false;
            }

            // FILE_RENAME_INFO: the flags, a handle that is not used, the length of the name in bytes, and the name
            string name = Extended(to);
            int nameAt = 2 * sizeof(nint) + sizeof(uint);
            byte[] information = new byte[nameAt + (name.Length + 1) * sizeof(char)];
            MemoryMarshal.Write(information.AsSpan(2 * sizeof(nint)), name.Length * sizeof(char));
            MemoryMarshal.AsBytes(name.AsSpan()).CopyTo(information.AsSpan(nameAt));

            // (Windows before 10 1809, and Server before 2019, do not know the last of the flags and refuse it)
            return With(ReplaceExisting | AsPosixHasIt | IgnoreReadOnly) || With(ReplaceExisting | AsPosixHasIt);

            bool With(uint flags)
            {
                MemoryMarshal.Write(information, flags);
                fixed (byte* start = information)
                {
                    return SetFileInformation(file, RenameInformation, start, (uint)information.Length);
                }
            }
        }

        /// <summary>A path that may be longer than the 260 characters which Windows takes otherwise.</summary>
        private static string Extended(string path) =>
            path.Length < 248 || path.StartsWith(WindowsPaths.Root, StringComparison.Ordinal) ? path :
            path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC" + path[1..] : WindowsPaths.Root + path;

        // ---- Errors ----

        private static long LastError() => -(long)ErrnoOf(Marshal.GetLastPInvokeError());

        /// <summary>The error of a call of the kernel's own (<c>NTSTATUS</c>).</summary>
        private static long ErrorOf(int status) => -(long)ErrnoOf((int)RtlNtStatusToDosError(status));

        /// <summary>Linux's number for an error of Windows', which .NET tells as a <c>HRESULT</c>.</summary>
        public static LinuxErrno ErrnoOf(int number) => number >>> 16 == 0x8007 ? ErrnoOf(number & 0xffff) : number switch
        {
            // (a name that is none, and a drive or a server that is not there)
            2 or 3 or 15 or 53 or 67 or 123 or 161 => LinuxErrno.NoEntry,
            4 => LinuxErrno.TooManyOpenFiles,
            5 or 65 or 1314 => LinuxErrno.Access,
            6 => LinuxErrno.BadDescriptor,
            8 or 14 or 487 or 1450 or 1455 => LinuxErrno.NoMemory,
            17 => LinuxErrno.OtherDevice,
            19 => LinuxErrno.ReadOnly,

            // What another process keeps for itself, which it cannot on Linux: the whole file, a locked range of it, and
            // the length of one that is mapped
            32 or 33 or 170 or 1224 => LinuxErrno.Busy,
            39 or 112 => LinuxErrno.NoSpace,
            50 => LinuxErrno.NotSupported,
            80 or 183 => LinuxErrno.Exists,
            87 or 1006 or 1132 => LinuxErrno.Invalid,
            109 or 232 or 233 => LinuxErrno.BrokenPipe,
            145 => LinuxErrno.NotEmpty,
            206 => LinuxErrno.NameTooLong,
            223 => LinuxErrno.FileTooLarge,
            267 => LinuxErrno.NotDirectory,
            1295 or 1816 => LinuxErrno.Quota,
            1920 => LinuxErrno.NoDeviceOrAddress,
            1921 => LinuxErrno.TooManyLinks,
            _ => LinuxErrno.IO,
        };

        [LibraryImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

        [LibraryImport("kernel32", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetFileInformation(SafeFileHandle file, int kind, void* information, uint size);

        private static bool GetFileInformation<T>(SafeFileHandle file, int kind, out T information, uint size) where T : unmanaged
        {
            fixed (T* start = &information)
            {
                return GetFileInformation(file, kind, start, size);
            }
        }

        [LibraryImport("kernel32", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetFileInformation(SafeFileHandle file, int kind, void* information, uint size);

        [LibraryImport("kernel32", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetFileInformationByHandle(SafeFileHandle file, out Information information);

        [LibraryImport("ntdll")]
        private static partial uint RtlNtStatusToDosError(int status);
    }
}
