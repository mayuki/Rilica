using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What the host asks of the operating system's own kernel, for what .NET has nothing for: the locks of files, which
/// file a path or a descriptor is of, files mapped into memory, and some of what is changed of a file. Each answers what
/// the kernel does, or an error's number as its negative. Structures and numbers are Linux's, as the program's are,
/// whatever the system is.
/// </summary>
/// <remarks>
/// On Linux (x64 and Arm64) they are the system's own as well, and a C function that takes more arguments than it names
/// (<c>fcntl</c>) takes them where any other does. For macOS on Arm64, where neither is so, <see cref="MacOS"/> puts one
/// into the other's, and <see cref="Windows"/> does with the calls of Windows what those of Linux do. What a system has
/// none of here is asked for with <see cref="HasLocks"/>, <see cref="HasStatus"/> and <see cref="HasMappings"/> first.
/// </remarks>
internal static unsafe partial class HostKernel
{
    private const int CurrentDirectory = -100, EmptyPath = 0x1000, Interrupted = 4;

    /// <summary>All of a status that <c>struct stat</c> has too (<c>STATX_BASIC_STATS</c>).</summary>
    private const uint BasicStatus = 0x7ff;

    private static readonly bool s_isLinux =
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    private static readonly bool s_isMacOS = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture is Architecture.Arm64;

    private static readonly bool s_isWindows = OperatingSystem.IsWindows() && Environment.Is64BitProcess;

    /// <summary>Whether ranges of files can be locked (<see cref="Lock"/>).</summary>
    public static bool HasLocks => s_isLinux || s_isMacOS || s_isWindows;

    /// <summary>Whether files can be mapped into memory (<see cref="Map"/>, and what is done with such pages).</summary>
    public static bool HasMappings => s_isLinux || s_isMacOS || s_isWindows;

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
        s_isMacOS || s_isWindows || (s_isLinux && NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "statx", out _));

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

        [FieldOffset(0x14)]
        public uint User;

        [FieldOffset(0x18)]
        public uint Group;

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

        public readonly bool IsDirectory => (Mode & 0xf000) == 0x4000;
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    public struct Time
    {
        public long Seconds;
        public uint Nanoseconds;
    }

    /// <summary>
    /// Whether files are to be opened here (<see cref="Open"/>) and not by .NET, which has a lock of its own on every file
    /// it has open. That is one of <c>flock</c>'s, which the program may ask for itself and other processes too: with it
    /// a file that is only open to be read would be locked. On macOS it is in the way of the locks of ranges as well.
    /// </summary>
    public static bool OpensFiles => s_isLinux || s_isMacOS;

    /// <summary>Opens a file: 0, or an error.</summary>
    /// <param name="append">Whether it is written behind its end, wherever that is by then.</param>
    /// <param name="nonBlocking">
    /// Whether neither this nor what is done with the file waits for the other end, where it is a pipe. A wait here is ended by
    /// what ends one of <see cref="SystemWait"/>.
    /// </param>
    /// <param name="followsLink">Whether a link is what it leads to, and no error (<c>ELOOP</c>).</param>
    /// <param name="permissions">Those of a file that is made.</param>
    /// <param name="takesTerminal">Whether a terminal becomes that of the process, if this begins a session and has none (what <c>O_NOCTTY</c> forbids).</param>
    public static long Open(
        string path, FileMode mode, FileAccess access, bool append, bool nonBlocking, bool followsLink, int permissions, out SafeFileHandle file,
        bool takesTerminal = true)
    {
        var (create, exclusive, truncate, closeOnExecute) = s_isMacOS ? (0x200, 0x800, 0x400, 0x1000000) : (0x40, 0x80, 0x200, 0x80000);
        int flags = closeOnExecute
            | access switch
            {
                FileAccess.Read => 0,
                FileAccess.Write => 1,
                _ => 2,
            }
            | mode switch
            {
                FileMode.CreateNew => create | exclusive,
                FileMode.Create => create | truncate,
                FileMode.OpenOrCreate => create,
                FileMode.Truncate => truncate,
                _ => 0,
            }
            | (append ? s_fileFlags.Append : 0) | (nonBlocking ? s_fileFlags.NonBlocking : 0) | (followsLink ? 0 : s_noFollow)
            | (takesTerminal ? 0 : s_isMacOS ? 0x20000 : 0x100);

        // (where another thread deletes the file just then, macOS rarely says that there is none, though it is to make one)
        const int Tries = 10;
        int result, tries = 0;
        long answer;
        do
        {
            do
            {
                result = s_isMacOS ? MacOS.Open(path, flags, permissions) : open(path, flags, permissions);
            }
            while (IsInterrupted(result) && SystemWait.GoesOn);

            answer = Answer(result);
        }
        while (s_isMacOS && answer == -(long)LinuxErrno.NoEntry && (flags & create) != 0 && ++tries < Tries && Directory.Exists(Path.GetDirectoryName(path)));

        // (a socket cannot be opened, which macOS says otherwise)
        file = new SafeFileHandle(result, ownsHandle: true);
        return answer == -(long)LinuxErrno.NotSupported ? -(long)LinuxErrno.NoDeviceOrAddress : Math.Min(answer, 0);
    }

    /// <summary>
    /// Has .NET open a file, where <see cref="OpensFiles"/> says no. False where that is refused, which Windows does for more
    /// than that the program may not (<see cref="OpenByRuntime"/>). .NET throws what else goes wrong.
    /// </summary>
    public static bool TryOpenByRuntime(string path, FileMode mode, FileAccess access, out SafeFileHandle file)
    {
        try
        {
            // (.NET wants an access that writes to empty a file, or to make one that must not be there yet, whatever the
            // program then does with it)
            file = File.OpenHandle(
                path, mode, mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate ? access | FileAccess.Write : access,
                FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            file = new();
            return false;
        }
    }

    /// <summary>The same for a file that was refused once, and may not be again: 0, or an error, which tells the reason that Linux has.</summary>
    public static long OpenByRuntime(string path, FileMode mode, FileAccess access, out SafeFileHandle file)
    {
        // (another process that deletes a file is soon done with it, but for one that waits for a processor just then)
        const int Tries = 20, TriesAtOnce = 10, TriesInAnyCase = 3;
        for (int i = 0; ; i++)
        {
            if (TryOpenByRuntime(path, mode, access, out file))
            {
                return 0;
            }

            // Windows says no more of a directory, which was made since the caller has looked
            if (mode is not (FileMode.Open or FileMode.Truncate) && Directory.Exists(path))
            {
                return -(long)(mode == FileMode.CreateNew ? LinuxErrno.Exists : LinuxErrno.IsDirectory);
            }

            // Nor of a file that somebody is deleting, for which there is none on Linux by then. (That may be over, and another
            // file be there, by the time that this looks)
            if (!s_isWindows || (i >= TriesInAnyCase && (i >= Tries || !Windows.IsGoing(path))))
            {
                return -(long)LinuxErrno.Access;
            }

            Thread.Sleep(i < TriesAtOnce ? 0 : 1);
        }
    }

    /// <summary>
    /// Asks for a lock on a range of a file, or of the one that is in its way (<c>fcntl</c>). A command that waits does so
    /// here, and the descriptor is not closed before it is done.
    /// </summary>
    /// <param name="program">
    /// Whose lock it is, unless it is the open file's: the process's by its number, or that of a program of which the process has several.
    /// </param>
    public static long Lock(SafeFileHandle file, int command, ref FileLock range, int program)
    {
        const int SetLockAndWait = 7;
        if (s_isWindows)
        {
            return Windows.Lock(file, command, ref range, program);
        }

        if (program != Environment.ProcessId && command <= SetLockAndWait && HasStatus)
        {
            return ProgramLocks.Lock(file, command, ref range, program);
        }

        if (s_isMacOS)
        {
            return MacOS.Lock(file, command, ref range);
        }

        // (a signal need not be one for the program: it may be .NET's, or its user's)
        int result;
        do
        {
            result = fcntl(file, command, ref range);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        return result == -1 ? -Marshal.GetLastPInvokeError() : result;
    }

    /// <summary>
    /// Locks a whole file for its open file, or gives it back (<c>flock</c>, whose operations are the same everywhere).
    /// </summary>
    public static long LockWhole(SafeFileHandle file, int operation)
    {
        if (s_isWindows)
        {
            return Windows.LockWhole(file, operation);
        }

        int result;
        do
        {
            result = flock(file, operation);
        }
        while (IsInterrupted(result) && SystemWait.GoesOn);

        return Answer(result);
    }

    /// <summary>
    /// Ends the locks that go with a descriptor which the program closes: those that the program has on the file, and
    /// those of the open file with its last descriptor. Linux and macOS do that for a process where it is closed; on Windows a
    /// handle has locks of its own alone.
    /// </summary>
    /// <param name="staysOpen">Whether the program has other descriptors of the open file, so that the system's stays.</param>
    /// <param name="program">The process, or one of several programs in it (<see cref="Lock"/>).</param>
    public static void EndLocks(SafeFileHandle file, bool staysOpen, int program)
    {
        if (s_isWindows)
        {
            Windows.EndLocks(file, staysOpen, program);
        }
        else if (HasLocks && HasStatus && program != Environment.ProcessId)
        {
            ProgramLocks.EndLocks(file, program);
        }
        else if (HasLocks && staysOpen)
        {
            const int SetLock = 6;
            const short Unlocked = 2;
            var all = new FileLock { Type = Unlocked };
            Lock(file, SetLock, ref all, program);
        }
    }

    /// <summary>
    /// Ends the locks that one of several programs in the process has yet as it ends: those on files that stay open, which are the
    /// process's own standard streams.
    /// </summary>
    public static void EndLocks(int program)
    {
        if (s_isWindows)
        {
            Windows.EndLocks(program);
        }
        else if (HasLocks)
        {
            ProgramLocks.EndLocks(program);
        }
    }

    /// <summary>
    /// Is told that a file may be longer than it was, for what is mapped of it beyond its end. Linux and macOS need not
    /// be told.
    /// </summary>
    public static void FollowGrowth(SafeFileHandle file)
    {
        if (s_isWindows)
        {
            Windows.FollowGrowth(file);
        }
    }

    public static long GetStatus(SafeFileHandle file, out FileStatus status) =>
        s_isMacOS ? MacOS.GetStatus(file, out status) :
        s_isWindows ? Windows.GetStatus(file, out status) :
        statx(file, "", EmptyPath, BasicStatus, out status) == -1 ? -Marshal.GetLastPInvokeError() : 0;

    /// <param name="flags"><c>AT_SYMLINK_NOFOLLOW</c>, or 0.</param>
    public static long GetStatus(string path, int flags, out FileStatus status) =>
        DescriptorAt(path) is { } open ? GetStatus(open, out status) :
        s_isMacOS ? MacOS.GetStatus(path, flags, out status) :
        s_isWindows ? Windows.GetStatus(path, flags, out status) :
        statx(CurrentDirectory, path, flags, BasicStatus, out status) == -1 ? -Marshal.GetLastPInvokeError() : 0;

    /// <summary>Maps a file into memory at a place of the kernel's choice: the address of what was asked for, or an error.</summary>
    /// <param name="length">
    /// How much of the file. On Windows it may be less in the end: what the file does not have yet can be mapped of a
    /// file that is written to through its pages only.
    /// </param>
    /// <param name="offset">From which place of the file on: a multiple of the program's pages.</param>
    /// <param name="before">
    /// How much of the file is mapped before that: the system's pages may be larger than the program's, or it maps files from
    /// certain places only.
    /// </param>
    public static long Map(SafeFileHandle file, ref long length, int protection, bool shared, long offset, out long before)
    {
        if (s_isWindows)
        {
            return Windows.Map(file, ref length, protection, shared, offset, out before);
        }

        before = offset % Environment.SystemPageSize;
        long result = MapAt(0, file, length + before, protection, shared, offset - before);
        return result < 0 ? result : result + before;
    }

    /// <summary>Maps a file into memory where the caller says, on Linux and macOS: the address, or an error.</summary>
    /// <param name="at">Where to put it, in place of what is there, or 0 for a place of the system's choice.</param>
    /// <param name="offset">From which place of the file on: a multiple of the system's pages.</param>
    public static long MapAt(long at, SafeFileHandle file, long length, int protection, bool shared, long offset)
    {
        const int Shared = 1, Private = 2, Fixed = 0x10;
        void* result = mmap((void*)at, (nuint)length, protection, (shared ? Shared : Private) | (at != 0 ? Fixed : 0), file, offset);
        return result == (void*)-1 ? Answer(-1) : (long)result;
    }

    /// <summary>Gives back all that <see cref="Map"/> mapped, by where that begins and how much it is.</summary>
    public static void Unmap(long address, long length)
    {
        if (s_isWindows)
        {
            Windows.Unmap(address);
        }
        else
        {
            VirtualMemory.Release((byte*)address, (nuint)length);
        }
    }

    /// <summary>
    /// Whether the system gives a range of a file its place where the file is kept (<see cref="Allocate"/>), and begins to
    /// write one there (<see cref="WriteBack"/>).
    /// </summary>
    public static bool HasRangesOfFiles => s_isLinux;

    /// <summary>Has a range of a file have its place where the file is kept, or gives that up, or moves what is there (<c>fallocate</c>).</summary>
    public static long Allocate(SafeFileHandle file, int mode, long offset, long length)
    {
        int result;
        do
        {
            result = fallocate(file, mode, offset, length);
        }
        while (result == -1 && Marshal.GetLastPInvokeError() == Interrupted);

        return Answer(result);
    }

    /// <summary>Has what was written to a range of a file go to where the file is kept, or waits for that (<c>sync_file_range</c>).</summary>
    public static long WriteBack(SafeFileHandle file, long offset, long length, uint flags) => Answer(sync_file_range(file, offset, length, flags));

    /// <param name="flags">Those of <c>msync</c>, of which the program has asked for no two that exclude each other.</param>
    public static long Synchronize(long address, long length, int flags) =>
        s_isWindows ? Windows.Synchronize(address, length, flags) :
        Answer(msync((void*)address, (nuint)length, s_isMacOS ? MacOS.SynchronizationOf(flags) : flags));

    public static long Protect(long address, long length, int protection) =>
        s_isWindows ? Windows.Protect(address, length, protection) : Answer(mprotect((void*)address, (nuint)length, protection));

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

        if (s_isWindows)
        {
            return Windows.DropPages(address, length);
        }

        // (of shared pages the process gives up only its hold on them, so nothing is wrong with a part of a page of the system's)
        long result = Answer(madvise((void*)address, (nuint)length, DontNeed));
        return shared ? 0 : result;
    }

    private static long Answer(int result) =>
        result != -1 ? result : OperatingSystem.IsMacOS() ? -(long)MacOS.ErrnoOf(Marshal.GetLastPInvokeError()) : -Marshal.GetLastPInvokeError();

    /// <summary>Linux's number for an error that .NET tells by the system's (<c>HResult</c>), or null where that cannot be told.</summary>
    public static LinuxErrno? ErrnoOf(int number) =>
        OperatingSystem.IsLinux() && number is > 0 and < 134 ? (LinuxErrno)number :
        OperatingSystem.IsMacOS() && number is > 0 and < 107 ? MacOS.ErrnoOf(number) :
        OperatingSystem.IsWindows() ? Windows.ErrnoOf(number) : null;

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags, int permissions);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int flock(SafeFileHandle file, int operation);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(SafeFileHandle file, int command, ref FileLock argument);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(SafeFileHandle directory, string path, int flags, uint mask, out FileStatus status);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int statx(int directory, string path, int flags, uint mask, out FileStatus status);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fallocate(SafeFileHandle file, int mode, long offset, long length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int sync_file_range(SafeFileHandle file, long offset, long length, uint flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial void* mmap(void* address, nuint length, int protection, int flags, SafeFileHandle file, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int msync(void* address, nuint length, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int mprotect(void* address, nuint length, int protection);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int madvise(void* address, nuint length, int advice);
}
