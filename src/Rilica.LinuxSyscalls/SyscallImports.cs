namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a program with musl imports, as the static methods it calls for its imports of the module <c>env</c>
/// (<c>rilica compile --import env=Rilica.LinuxSyscalls.SyscallImports,Rilica.LinuxSyscalls</c>): the one function for
/// the system calls, which the thread's <see cref="LinuxSyscallHost"/> answers, and those for a <c>malloc</c> of the
/// host's, which a program has whose pointers are addresses of the host.
/// </summary>
#pragma warning disable IDE1006 // The names are the imports'
public static class SyscallImports
{
    /// <summary>
    /// A system call by its number on AArch64. What goes wrong is answered as Linux does: the negative of an error's
    /// number, also for an error of the host's own work (a file that is not there, a pointer outside the memory).
    /// </summary>
    public static long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f) => Answer(LinuxSyscallHost.Current, n, a, b, c, d, e, f);

    /// <summary>What a host answers the program that it is of.</summary>
    internal static long Answer(LinuxSyscallHost host, long n, long a, long b, long c, long d, long e, long f)
    {
        try
        {
            long result;
            try
            {
                result = host.SystemCall(n, a, b, c, d, e, f);
            }
            catch (Exception exception) when (LinuxSyscallHost.ErrnoOf(exception) is { } errno)
            {
                result = -(long)errno;
            }

            if (result == -(long)LinuxErrno.BrokenPipe)
            {
                result = host.AnswerClosedPipe(n, c, d);
            }
            else if (result == -(long)LinuxErrno.IO)
            {
                host.LogFailure();
            }

            return host.HasSignals ? host.AnswerWithSignals(n, result, a, b, c, d) : result;
        }
        catch (LinuxExitException exit) when (host.EndsProcess(exit))
        {
            // (what the host held is given back by now, and the program's own frames are as they were)
            return host.EndProcess(exit.ExitCode);
        }
        catch (Exception) when (host.IsHosted)
        {
            // (here too, before the thread waits for the others to leave the program with it)
            throw;
        }
    }

    // ---- malloc of the host's (eng/musl/src/host, for a program with addresses of the host) ----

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

    /// <summary>How many bytes of a block the program may use: those it asked for, or more.</summary>
    public static long __rilica_malloc_usable_size(long block) => HostAllocator.UsableSizeOf(block);
}
