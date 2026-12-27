using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>Address space reserved without memory behind it, and memory committed within it.</summary>
internal static unsafe partial class VirtualMemory
{
    private const int ProtNone = 0, ProtReadWrite = 3;
    private const int MapPrivate = 0x02;
    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
    private const uint PageNoAccess = 0x01, PageReadWrite = 0x04;

    /// <summary>Reserves address space that no access is allowed to; null when the platform refuses.</summary>
    public static byte* Reserve(nuint size)
    {
        if (OperatingSystem.IsWindows())
        {
            return (byte*)VirtualAlloc(null, size, MemReserve, PageNoAccess);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            // MAP_ANONYMOUS is 0x20 on Linux and 0x1000 on macOS; MAP_NORESERVE (Linux) keeps the reservation out
            // of the commit charge
            int flags = MapPrivate | (OperatingSystem.IsLinux() ? 0x20 | 0x4000 : 0x1000);
            void* result = mmap(null, size, ProtNone, flags, -1, 0);
            return result == (void*)-1 ? null : (byte*)result;
        }

        return null;
    }

    /// <summary>Makes pages of a reservation, which no access was allowed to yet, readable and writable, zeroed.</summary>
    public static bool Commit(byte* address, nuint size)
    {
        if (OperatingSystem.IsWindows())
        {
            return VirtualAlloc(address, size, MemCommit, PageReadWrite) is not null;
        }

        return mprotect(address, size, ProtReadWrite) == 0;
    }

    /// <summary>
    /// Allocates zeroed memory at the start of a page, which <see cref="Release"/> gives back as a whole; null when the
    /// platform has none to give.
    /// </summary>
    public static byte* Allocate(nuint size)
    {
        if (OperatingSystem.IsWindows())
        {
            return (byte*)VirtualAlloc(null, size, MemReserve | MemCommit, PageReadWrite);
        }

        // (MAP_ANONYMOUS is 0x1000 on the BSDs, macOS and the systems like it among them)
        int flags = MapPrivate | (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 0x20 : 0x1000);
        void* result = mmap(null, size, ProtReadWrite, flags, -1, 0);
        return result == (void*)-1 ? null : (byte*)result;
    }

    /// <summary>
    /// Allocates zeroed memory for good, at a multiple of an alignment (a power of two) and of a page. The platform
    /// has no memory behind a page of it until the page is touched, where it can reserve address space.
    /// </summary>
    public static byte* AllocateZeroed(nuint size, nuint alignment)
    {
        // A page of 64 KiB is a multiple of every platform's own
        const nuint Page = 65536;
        nuint committed = checked(size + Page - 1) & ~(Page - 1);
        nuint aligned = Math.Max(alignment, Page);
        byte* reserved = Reserve(checked(committed + aligned - 1));
        if (reserved is not null)
        {
            byte* address = (byte*)(((nuint)reserved + aligned - 1) & ~(aligned - 1));
            if (Commit(address, committed))
            {
                return address;
            }

            Release(reserved, committed + aligned - 1);
        }

        byte* allocated = (byte*)NativeMemory.AlignedAlloc(committed, aligned);
        NativeMemory.Clear(allocated, committed);
        return allocated;
    }

    public static void Release(byte* address, nuint size)
    {
        if (OperatingSystem.IsWindows())
        {
            VirtualFree(address, 0, MemRelease);
        }
        else
        {
            munmap(address, size);
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial void* mmap(void* address, nuint length, int protection, int flags, int fd, nint offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int mprotect(void* address, nuint length, int protection);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int munmap(void* address, nuint length);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial void* VirtualAlloc(void* address, nuint size, uint allocationType, uint protection);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int VirtualFree(void* address, nuint size, uint freeType);
}
