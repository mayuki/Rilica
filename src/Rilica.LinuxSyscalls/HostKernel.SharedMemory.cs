using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

// Memory that processes have in common: pages without a file, and the segments of System V
internal static unsafe partial class HostKernel
{
    /// <summary>
    /// Whether the system has pages that a process and those that it makes have in common (<see cref="MapShared"/>). Where it
    /// makes no process of another (Windows), there is nobody to share them with.
    /// </summary>
    public static bool HasSharedPages => s_isLinux || s_isMacOS;

    /// <summary>
    /// Whether the system's segments are used (<c>shmget</c>). macOS has some too, but 4 MB of them in all as it is
    /// delivered, and other structures.
    /// </summary>
    public static bool HasSegments => s_isLinux;

    /// <summary>The size of <c>struct shmid_ds</c>, which is the same on x64 and Arm64.</summary>
    public const int SegmentStatusSize = 112;

    /// <summary>Maps zeroed pages that a process made of this one shares: where they are, or an error.</summary>
    /// <param name="at">Where to put them, in place of what is there, or 0 for a place of the system's choice.</param>
    public static long MapShared(long at, long length, int protection)
    {
        const int Shared = 1;
        return MapPages(at, length, protection, Shared);
    }

    /// <summary>Puts zeroed pages that are the process's own in place of what is at an address.</summary>
    public static long MapOwn(long at, long length)
    {
        const int Private = 2, ReadWrite = 3;
        return MapPages(at, length, ReadWrite, Private);
    }

    private static long MapPages(long at, long length, int protection, int kind)
    {
        const int Fixed = 0x10;
        void* result = mmap((void*)at, (nuint)length, protection, kind | (s_isMacOS ? 0x1000 : 0x20) | (at != 0 ? Fixed : 0), -1, 0);
        return result == (void*)-1 ? Answer(-1) : (long)result;
    }

    /// <summary>The number of the segment that has a key, or of a new one (<c>shmget</c>).</summary>
    public static long GetSegment(int key, long size, int flags) => Answer(shmget(key, (nuint)size, flags));

    /// <summary>Maps a segment: where it is, or an error. It is unmapped as any pages are.</summary>
    /// <param name="at">Where to put it, in place of what is there, or 0 for a place of the system's choice.</param>
    public static long MapSegment(int segment, long at, bool readOnly)
    {
        const int ReadOnly = 0x1000, Replace = 0x4000;
        void* result = shmat(segment, (void*)at, (readOnly ? ReadOnly : 0) | (at != 0 ? Replace : 0));
        return result == (void*)-1 ? Answer(-1) : (long)result;
    }

    /// <summary>Tells of a segment, changes it, or removes it (<c>shmctl</c>).</summary>
    /// <param name="argument">What the command reads or writes, by Linux's structures.</param>
    public static long ControlSegment(int segment, int command, void* argument) => Answer(shmctl(segment, command, argument));

    [LibraryImport("libc", SetLastError = true)]
    private static partial void* mmap(void* address, nuint length, int protection, int flags, int file, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shmget(int key, nuint size, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial void* shmat(int segment, void* address, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shmctl(int segment, int command, void* argument);
}
