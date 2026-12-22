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

    /// <summary>Makes the first bytes of a reservation readable and writable, zeroed.</summary>
    public static bool Commit(byte* address, nuint size)
    {
        if (OperatingSystem.IsWindows())
        {
            return VirtualAlloc(address, size, MemCommit, PageReadWrite) is not null;
        }

        return mprotect(address, size, ProtReadWrite) == 0;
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
