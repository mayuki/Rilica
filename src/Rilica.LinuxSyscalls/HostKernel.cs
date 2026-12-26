using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What the host asks of the operating system's own kernel, for what .NET has nothing for: the locks of files, which
/// file a path or a descriptor is of, and files mapped into memory. Each answers what the kernel does, or an error's
/// number as its negative. Structures and numbers are Linux's, as the program's are, whatever the system is.
/// </summary>
/// <remarks>
/// On Linux (x64 and Arm64) they are the system's own as well, and a C function that takes more arguments than it names
/// (<c>fcntl</c>) takes them where any other does. For macOS on Arm64, where neither is so, <see cref="MacOS"/> puts one
/// into the other's. What a system has none of here is asked for with <see cref="HasLocks"/>, <see cref="HasStatus"/>
/// and <see cref="HasMappings"/> first.
/// </remarks>
internal static unsafe partial class HostKernel
{
    private const int CurrentDirectory = -100, EmptyPath = 0x1000, Interrupted = 4;

    /// <summary>All of a status that <c>struct stat</c> has too (<c>STATX_BASIC_STATS</c>).</summary>
    private const uint BasicStatus = 0x7ff;

    private static readonly bool s_isLinux =
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    private static readonly bool s_isMacOS = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture is Architecture.Arm64;

    /// <summary>Whether ranges of files can be locked (<see cref="Lock"/>).</summary>
    public static bool HasLocks => s_isLinux || s_isMacOS;

    /// <summary>Whether files can be mapped into memory (<see cref="Map"/>, and what is done with such pages).</summary>
    public static bool HasMappings => s_isLinux || s_isMacOS;

    /// <summary>
    /// Whether the system is to be given no page of a mapped file to read a file into, or to write one from. macOS waits
    /// for itself without end where it is a page of the file at the very place that is read or written, and the process
    /// cannot even be ended then.
    /// </summary>
    public static bool HangsOnMappedBuffers => s_isMacOS;

    /// <summary>
    /// Whether the system tells what a file is (<see cref="GetStatus(SafeFileHandle, out FileStatus)"/>). On Linux that
    /// is whether the C library has <c>statx</c>: glibc does since 2.28.
    /// </summary>
    public static bool HasStatus { get; } =
        s_isMacOS || (s_isLinux && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "statx", out _));

    /// <summary><c>struct flock</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct FileLock
    {
        public short Type, Whence;
        public long Start, Length;
        public int Process;
    }

    /// <summary>The members of <c>struct statx</c> that <c>struct stat</c> has too.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    public struct FileStatus
    {
        [FieldOffset(0x04)]
        public uint BlockSize;

        [FieldOffset(0x10)]
        public uint Links;

        [FieldOffset(0x1c)]
        public ushort Mode;

        [FieldOffset(0x20)]
        public long Number;

        [FieldOffset(0x28)]
        public long Size;

        [FieldOffset(0x30)]
        public long Blocks;

        [FieldOffset(0x40)]
        public Time Accessed;

        [FieldOffset(0x60)]
        public Time Changed;

        [FieldOffset(0x70)]
        public Time Modified;

        [FieldOffset(0x80)]
        public uint SpecialMajor;

        [FieldOffset(0x84)]
        public uint SpecialMinor;

        [FieldOffset(0x88)]
        public uint DeviceMajor;

        [FieldOffset(0x8c)]
        public uint DeviceMinor;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    public struct Time
    {
        public long Seconds;
        public uint Nanoseconds;
    }

    /// <summary>
    /// Whether files are to be opened here (<see cref="Open"/>) and not by .NET, which has a lock of its own on every file
    /// it has open (<c>flock</c>). That is another kind than the program's, and Linux keeps the two apart. macOS does not:
    /// .NET could not open a file that another process has locked for writing, and with the file open nobody could lock
    /// it so.
    /// </summary>
    public static bool OpensFiles => s_isMacOS;

    /// <summary>Opens a file: 0, or an error.</summary>
    /// <param name="permissions">Those of a file that is made.</param>
    public static long Open(string path, FileMode mode, FileAccess access, int permissions, out SafeFileHandle file) =>
        MacOS.Open(path, mode, access, permissions, out file);

    /// <summary>
    /// Asks for a lock on a range of a file, or of the one that is in its way (<c>fcntl</c>). A command that waits does so
    /// here, and the descriptor is not closed before it is done.
    /// </summary>
    public static long Lock(SafeFileHandle file, int command, ref FileLock range)
    {
        if (s_isMacOS)
        {
            return MacOS.Lock(file, command, ref range);
        }

        // (a signal is not the program's, which has none: it is .NET's, or its user's)
        int result;
        do
        {
            result = fcntl(file, command, ref range);
        }
        while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);

        return result == -1 ? -Marshal.GetLastPInvokeError() : result;
    }

    public static long GetStatus(SafeFileHandle file, out FileStatus status) =>
        s_isMacOS ? MacOS.GetStatus(file, out status) :
        statx(file, "", EmptyPath, BasicStatus, out status) == -1 ? -Marshal.GetLastPInvokeError() : 0;

    /// <param name="flags"><c>AT_SYMLINK_NOFOLLOW</c>, or 0.</param>
    public static long GetStatus(string path, int flags, out FileStatus status) =>
        s_isMacOS ? MacOS.GetStatus(path, flags, out status) :
        statx(CurrentDirectory, path, flags, BasicStatus, out status) == -1 ? -Marshal.GetLastPInvokeError() : 0;

    /// <summary>Maps a file into memory at a place of the kernel's choice: the address, or an error.</summary>
    public static long Map(SafeFileHandle file, long length, int protection, bool shared, long offset)
    {
        const int Shared = 1, Private = 2;
        void* result = mmap(null, (nuint)length, protection, shared ? Shared : Private, file, offset);
        return result == (void*)-1 ? Answer(-1) : (long)result;
    }

    /// <param name="flags">Those of <c>msync</c>, of which the program has asked for no two that exclude each other.</param>
    public static long Synchronize(long address, long length, int flags) =>
        Answer(msync((void*)address, (nuint)length, s_isMacOS ? MacOS.SynchronizationOf(flags) : flags));

    public static long Protect(long address, long length, int protection) => Answer(mprotect((void*)address, (nuint)length, protection));

    /// <summary>Has the pages of a file be what the file has once more (<c>MADV_DONTNEED</c>).</summary>
    /// <param name="shared">Whether what is written to them is the file's.</param>
    public static long DropPages(long address, long length, bool shared)
    {
        const int DontNeed = 4;
        if (s_isMacOS)
        {
            // Pages that are the file's are that already. What was written to others macOS keeps, whatever it is
            // advised, and the program is told that they are not what it takes them for
            return shared ? 0 : -(long)LinuxErrno.Invalid;
        }

        return Answer(madvise((void*)address, (nuint)length, DontNeed));
    }

    private static long Answer(int result) =>
        result != -1 ? result : s_isMacOS ? -(long)MacOS.ErrnoOf(Marshal.GetLastPInvokeError()) : -Marshal.GetLastPInvokeError();

    /// <summary>Linux's number for an error that .NET tells by the system's (<c>HResult</c>), or null where that cannot be told.</summary>
    public static LinuxErrno? ErrnoOf(int number) =>
        OperatingSystem.IsLinux() && number is > 0 and < 134 ? (LinuxErrno)number :
        OperatingSystem.IsMacOS() && number is > 0 and < 107 ? MacOS.ErrnoOf(number) : null;

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeFileHandle file, int command, ref FileLock argument);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(SafeFileHandle directory, string path, int flags, uint mask, out FileStatus status);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int directory, string path, int flags, uint mask, out FileStatus status);

    [LibraryImport("libc", SetLastError = true)]
    private static partial void* mmap(void* address, nuint length, int protection, int flags, SafeFileHandle file, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int msync(void* address, nuint length, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int mprotect(void* address, nuint length, int protection);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int madvise(void* address, nuint length, int advice);
}
