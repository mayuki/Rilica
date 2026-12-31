using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Rilica.Runtime.WindowsFiles;

namespace Rilica.LinuxSyscalls;

// What the system says of a whole file system, and what it does with files beside opening, reading and writing them
internal static unsafe partial class HostKernel
{
    /// <summary><c>struct statfs</c> of AArch64, which that of x64 is as well.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 120)]
    public struct FileSystemStatus
    {
        /// <summary>What kinds of file systems Linux has a number for (<c>linux/magic.h</c>).</summary>
        public const long Ext = 0xef53, Memory = 0x01021994, Pipes = 0x50495045, Sockets = 0x534f434b, Anonymous = 0x09041934, Terminals = 0x1cd1,
            Overlay = 0x794c7630;

        public long Type, BlockSize;
        public ulong Blocks, Free, Available, Files, FreeFiles;
        public int FirstId, SecondId;
        public long LongestName, FragmentSize, Flags;

        /// <summary>That of what has no room: a file system of the kernel's own, or directories that only the program has.</summary>
        public static FileSystemStatus Empty(long type) =>
            new() { Type = type, BlockSize = ProgramMemory.PageSize, FragmentSize = ProgramMemory.PageSize, LongestName = 255 };
    }

    /// <summary>Tells how large the file system is that a path is on, and what is free of it: 0, or an error.</summary>
    public static long GetFileSystem(string path, out FileSystemStatus status)
    {
        status = default;
        if (DescriptorAt(path) is { } open)
        {
            return GetFileSystem(open, out status);
        }

        return s_isLinux ? Answer(statfs(path, out status))
            : s_isMacOS ? MacOS.GetFileSystem(path, out status)
            : s_isWindows ? Windows.GetFileSystem(path, out status)
            : -(long)LinuxErrno.NotImplemented;
    }

    public static long GetFileSystem(SafeFileHandle file, out FileSystemStatus status)
    {
        status = default;
        return s_isLinux ? Answer(fstatfs(file, out status))
            : s_isMacOS ? MacOS.GetFileSystem(file, out status)
            : s_isWindows ? Windows.GetFileSystem(file, out status)
            : -(long)LinuxErrno.NotImplemented;
    }

    /// <summary>Whether the system has pipes with a name among the files.</summary>
    public static bool HasNamedPipes => !OperatingSystem.IsWindows();

    /// <summary>Makes a pipe that has a name: 0, or an error.</summary>
    /// <param name="mode">Its mode, but for what the process's own mask takes away.</param>
    public static long MakeNamedPipe(string path, int mode) => Answer(mkfifo(path, (uint)mode));

    /// <summary>
    /// Whether the system itself has files without a name in memory, and what goes with them: a name to tell them apart by, and seals
    /// (<see cref="AddSeals"/>).
    /// </summary>
    public static bool HasFilesInMemory => s_isLinux;

    /// <summary>Makes a file in memory (<c>memfd_create</c>): 0, or an error.</summary>
    public static long MakeFileInMemory(string name, uint flags, out SafeFileHandle file)
    {
        const uint CloseOnExecute = 1;
        file = new(memfd_create(name, flags | CloseOnExecute), ownsHandle: true);
        return file.IsInvalid ? Answer(-1) : 0;
    }

    /// <summary>Has nobody do any more what the seals say with a file in memory.</summary>
    public static long AddSeals(SafeFileHandle file, int seals) => Answer(fcntl(file, 1033, seals));

    public static long GetSeals(SafeFileHandle file) => Answer(fcntl(file, 1034, 0));

    /// <summary>
    /// Copies from one file to another without the bytes coming here, which some file systems do by letting both have them:
    /// how many there were, or an error. Null where the system cannot do that with these two.
    /// </summary>
    /// <param name="from">Where to begin, which moves on, or null for the place of the file itself.</param>
    public static long? Copy(SafeFileHandle source, ref long? from, SafeFileHandle target, ref long? to, long count)
    {
        if (!s_isLinux)
        {
            return null;
        }

        long fromPlace = from ?? 0, toPlace = to ?? 0, result;
        do
        {
            result = copy_file_range(source, from is null ? null : &fromPlace, target, to is null ? null : &toPlace, (nuint)count, 0);
        }
        while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);

        if (result >= 0)
        {
            (from, to) = (from is null ? null : fromPlace, to is null ? null : toPlace);
            return result;
        }

        long error = Answer(-1);
        return error is -(long)LinuxErrno.NotImplemented or -(long)LinuxErrno.OtherDevice or -(long)LinuxErrno.NotSupported or -(long)LinuxErrno.NotPermitted ? null : error;
    }

    /// <summary>Whether two open files are of one file, as far as the system tells.</summary>
    public static bool AreOfOneFile(SafeFileHandle first, SafeFileHandle second) =>
        HasStatus && GetStatus(first, out var one) == 0 && GetStatus(second, out var other) == 0
            && (one.DeviceMajor, one.DeviceMinor, one.Number) == (other.DeviceMajor, other.DeviceMinor, other.Number);

    /// <summary>
    /// Has all that was written, by whichever process, go to where the files are kept. False where a process can ask that for its own
    /// files alone.
    /// </summary>
    public static bool SynchronizeAll()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        sync();
        return true;
    }

    /// <summary>The same for the file system that a file is on: 0, or an error. Null where the system does not do it.</summary>
    public static long? SynchronizeFileSystem(SafeFileHandle file) => s_isLinux ? Answer(syncfs(file)) : null;

    private static partial class MacOS
    {
        /// <summary><c>struct statfs</c>, as far as it is asked for, but for the paths in it.</summary>
        [StructLayout(LayoutKind.Explicit, Size = 2168)]
        private struct FileSystem
        {
            [FieldOffset(0)]
            public uint BlockSize;

            [FieldOffset(8)]
            public ulong Blocks;

            [FieldOffset(16)]
            public ulong Free;

            [FieldOffset(24)]
            public ulong Available;

            [FieldOffset(32)]
            public ulong Files;

            [FieldOffset(40)]
            public ulong FreeFiles;

            [FieldOffset(48)]
            public int FirstId;

            [FieldOffset(52)]
            public int SecondId;

            [FieldOffset(64)]
            public uint Flags;

            [FieldOffset(72)]
            public fixed byte Name[16];
        }

        public static long GetFileSystem(string path, out FileSystemStatus status)
        {
            long result = Answer(statfs(path, out var told));
            status = StatusOf(in told);
            return result;
        }

        public static long GetFileSystem(SafeFileHandle file, out FileSystemStatus status)
        {
            long result = Answer(fstatfs(file, out var told));
            status = StatusOf(in told);
            return result;
        }

        private static FileSystemStatus StatusOf(in FileSystem told)
        {
            const uint ReadOnly = 1, Synchronous = 2, NoExecute = 4, NoSetUser = 8, NoDevices = 0x10, NoAccessTimes = 0x10000000;
            string name;
            fixed (byte* start = told.Name)
            {
                name = Marshal.PtrToStringUTF8((nint)start) ?? "";
            }

            uint flags = told.Flags;
            return new()
            {
                Type = TypeOf(name),
                BlockSize = told.BlockSize,
                Blocks = told.Blocks,
                Free = told.Free,
                Available = told.Available,
                Files = told.Files,
                FreeFiles = told.FreeFiles,
                FirstId = told.FirstId,
                SecondId = told.SecondId,
                LongestName = 255,
                FragmentSize = told.BlockSize,
                Flags = Flag(ReadOnly, 1) | Flag(NoSetUser, 2) | Flag(NoDevices, 4) | Flag(NoExecute, 8) | Flag(Synchronous, 0x10) | Flag(NoAccessTimes, 0x400),
            };

            long Flag(uint ofMacOS, long ofLinux) => (flags & ofMacOS) != 0 ? ofLinux : 0;
        }

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int statfs(string path, out FileSystem status);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int fstatfs(SafeFileHandle file, out FileSystem status);
    }

    /// <summary>
    /// Linux's number for a file system that macOS or Windows has the name of: a program asks for it to know whether files are on
    /// a network or in memory. The two that Linux itself does not have are told by what such a volume begins with, as most of
    /// Linux' numbers are. Any other is 0, which is none.
    /// </summary>
    private static long TypeOf(string name) => name.ToUpperInvariant() switch
    {
        "APFS" => 0x4253584e, // "NXSB"
        "HFS" => 0x482b,
        "NTFS" => 0x5346544e,
        "REFS" => 0x53466552, // "ReFS"
        "MSDOS" or "FAT" or "FAT32" => 0x4d44,
        "EXFAT" => 0x2011bab0,
        "UDF" => 0x15013346,
        "CD9660" or "CDFS" => 0x9660,
        "NFS" => 0x6969,
        "SMBFS" => NetworkFiles,
        "AUTOFS" => 0x187,
        "DEVFS" or "TMPFS" => FileSystemStatus.Memory,
        _ => 0,
    };

    /// <summary>Files of another machine that are had by the protocol of Windows (<c>SMB2_SUPER_MAGIC</c>).</summary>
    private const long NetworkFiles = 0xfe534d42;

    private static partial class Windows
    {
        public static long GetFileSystem(string path, out FileSystemStatus status)
        {
            using var file = CreateFile(Extended(path), ReadAttributes, ShareAll, 0, OpenExisting, Directories, 0);
            if (file.IsInvalid)
            {
                status = default;
                return LastError();
            }

            return GetFileSystem(file, out status);
        }

        public static long GetFileSystem(SafeFileHandle file, out FileSystemStatus status)
        {
            // (by the kernel's own function: those of Windows want the path of a volume, which not every file has, or do not
            // tell of a share)
            const int DeviceInformation = 4, AttributeInformation = 5, SizeInformation = 7;
            const uint IsRemote = 0x10, ReadOnly = 0x00080000;
            status = default;
            RoomOfVolume room = default;
            DeviceOfVolume device = default;
            AttributesOfVolume attributes = default;
            int result = NtQueryVolumeInformationFile(file, out _, &room, (uint)sizeof(RoomOfVolume), SizeInformation);
            if (result >= 0)
            {
                result = NtQueryVolumeInformationFile(file, out _, &attributes, (uint)sizeof(AttributesOfVolume), AttributeInformation);
            }

            if (result >= 0)
            {
                result = NtQueryVolumeInformationFile(file, out _, &device, (uint)sizeof(DeviceOfVolume), DeviceInformation);
            }

            if (result < 0)
            {
                return ErrorOf(result);
            }

            // (how many files there can be is nothing that these file systems know, which some of Linux' say by zeros as well)
            var name = new ReadOnlySpan<char>(attributes.Name, (int)Math.Min(attributes.NameLength / sizeof(char), AttributesOfVolume.LongestName));
            long unit = (long)room.SectorsOfUnit * room.BytesOfSector;
            status = new()
            {
                Type = (device.Characteristics & IsRemote) != 0 ? NetworkFiles : TypeOf(name.ToString()),
                BlockSize = unit,
                Blocks = (ulong)room.Units,
                Free = (ulong)room.FreeUnits,
                Available = (ulong)room.AvailableUnits,
                FirstId = TryGetKey(file, out var key) ? (int)key.Volume : 0,
                LongestName = attributes.LongestComponent,
                FragmentSize = unit,
                Flags = (attributes.Attributes & ReadOnly) != 0 ? 1 : 0,
            };
            return 0;
        }

        /// <summary><c>FILE_FS_FULL_SIZE_INFORMATION</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct RoomOfVolume
        {
            public long Units, AvailableUnits, FreeUnits;
            public uint SectorsOfUnit, BytesOfSector;
        }

        /// <summary><c>FILE_FS_DEVICE_INFORMATION</c>.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceOfVolume
        {
            public uint Type, Characteristics;
        }

        /// <summary><c>FILE_FS_ATTRIBUTE_INFORMATION</c>, with room for a name.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct AttributesOfVolume
        {
            public const int LongestName = 64;

            public uint Attributes;
            public int LongestComponent;
            public uint NameLength;
            public fixed char Name[LongestName];
        }

        [LibraryImport("ntdll")]
        private static partial int NtQueryVolumeInformationFile(SafeFileHandle file, out IoStatus status, void* information, uint length, int kind);
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statfs(string path, out FileSystemStatus status);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fstatfs(SafeFileHandle file, out FileSystemStatus status);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int mkfifo(string path, uint mode);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint copy_file_range(SafeFileHandle source, long* from, SafeFileHandle target, long* to, nuint count, uint flags);

    [LibraryImport("libc")]
    private static partial void sync();

    [LibraryImport("libc", SetLastError = true)]
    private static partial int syncfs(SafeFileHandle file);
#pragma warning restore IDE1006
}
