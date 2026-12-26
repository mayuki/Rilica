using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What the host asks of the operating system's own kernel, for what .NET has nothing for: the locks of files, which
/// file a path or a descriptor is of, and files mapped into memory. Each answers what the kernel does, or an error's
/// number as its negative.
/// </summary>
/// <remarks>
/// It is for Linux on x64 and Arm64 (<see cref="IsLinux"/>). The structures and numbers of these calls are the same
/// there as the program's, and a C function that takes more arguments than it names (<c>fcntl</c>) takes them where any
/// other does, which is not so everywhere (macOS on Arm64).
/// </remarks>
internal static unsafe partial class HostKernel
{
    private const int CurrentDirectory = -100, EmptyPath = 0x1000, Interrupted = 4;

    /// <summary>All of a status that <c>struct stat</c> has too (<c>STATX_BASIC_STATS</c>).</summary>
    private const uint BasicStatus = 0x7ff;

    /// <summary>Whether the methods here can be called.</summary>
    public static bool IsLinux { get; } =
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    /// <summary>Whether the C library has <c>statx</c>: glibc does since 2.28.</summary>
    public static bool HasStatus { get; } = IsLinux && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "statx", out _);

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
    /// Asks for a lock on a range of a file, or of the one that is in its way (<c>fcntl</c>). A command that waits does so
    /// here, and the descriptor is not closed before it is done.
    /// </summary>
    public static long Lock(SafeFileHandle file, int command, ref FileLock range)
    {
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
        statx(file, "", EmptyPath, BasicStatus, out status) == -1 ? -Marshal.GetLastPInvokeError() : 0;

    /// <param name="flags"><c>AT_SYMLINK_NOFOLLOW</c>, or 0.</param>
    public static long GetStatus(string path, int flags, out FileStatus status) =>
        statx(CurrentDirectory, path, flags, BasicStatus, out status) == -1 ? -Marshal.GetLastPInvokeError() : 0;

    /// <summary>Maps a file into memory at a place of the kernel's choice: the address, or an error.</summary>
    public static long Map(SafeFileHandle file, long length, int protection, bool shared, long offset)
    {
        const int Shared = 1, Private = 2;
        void* result = mmap(null, (nuint)length, protection, shared ? Shared : Private, file, offset);
        return result == (void*)-1 ? -Marshal.GetLastPInvokeError() : (long)result;
    }

    public static long Synchronize(long address, long length, int flags) => Answer(msync((void*)address, (nuint)length, flags));

    public static long Protect(long address, long length, int protection) => Answer(mprotect((void*)address, (nuint)length, protection));

    /// <summary>Has the pages of a file be what the file has once more (<c>MADV_DONTNEED</c>).</summary>
    public static long DropPages(long address, long length)
    {
        const int DontNeed = 4;
        return Answer(madvise((void*)address, (nuint)length, DontNeed));
    }

    private static long Answer(int result) => result == -1 ? -Marshal.GetLastPInvokeError() : result;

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
