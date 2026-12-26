namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a program with musl imports, as the static methods it calls for its imports of the module <c>env</c>
/// (<c>rilica compile --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls</c>): the one function for
/// the system calls, which the thread's <see cref="LinuxSyscallHost"/> answers, and those for a <c>malloc</c> of the
/// host's, which a program has only where it is linked with that.
/// </summary>
#pragma warning disable IDE1006 // The names are the imports'
public static class SyscallImports
{
    /// <summary>
    /// A system call by its number on AArch64. What goes wrong is answered as Linux does: the negative of an error's
    /// number, also for an error of the host's own work (a file that is not there, a pointer outside the memory).
    /// </summary>
    public static long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f)
    {
        try
        {
            return LinuxSyscallHost.Current.SystemCall(n, a, b, c, d, e, f);
        }
        catch (Exception exception) when (LinuxSyscallHost.ErrnoOf(exception) is { } errno)
        {
            return -(long)errno;
        }
    }

    // ---- malloc of the host's (malloc-host.o of the sysroot, for a program with addresses of the host) ----

    /// <summary>
    /// A block of <see cref="System.Runtime.InteropServices.NativeMemory"/> of so many bytes, or 0 where there is no
    /// memory.
    /// </summary>
    public static long __rilica_malloc(long size) => HostAllocator.Allocate(size);

    /// <summary>The same with all bytes zero.</summary>
    public static long __rilica_calloc(long size) => HostAllocator.AllocateZeroed(size);

    /// <summary>A block with what was in another one, which is given back; or 0, and the other one is as it was.</summary>
    public static long __rilica_realloc(long block, long size) => HostAllocator.Reallocate(block, size);

    /// <summary>A block at a multiple of a power of two.</summary>
    public static long __rilica_aligned_alloc(long alignment, long size) => HostAllocator.AllocateAligned(alignment, size);

    /// <summary>Takes a block back that any of the others gave.</summary>
    public static void __rilica_free(long block) => HostAllocator.Free(block);

    /// <summary>Told when a program with such a <c>malloc</c> starts: it has to be one whose pointers are addresses of the host.</summary>
    public static void __rilica_malloc_start()
    {
        if (!LinuxSyscallHost.Current.TakesHostAddresses)
        {
            throw new InvalidOperationException(
                "The program is linked with malloc-host.o, whose memory is the process's, and has a memory of its own, which no pointer leaves: compile it with --address-model host, or without that object.");
        }
    }

    /// <summary>How large a block is, which .NET does not tell.</summary>
    public static long __rilica_malloc_usable_size(long block) => throw new NotSupportedException(
        "The program calls malloc_usable_size, which cannot be told of the host's memory: link it without malloc-host.o, or have it not ask.");
}
