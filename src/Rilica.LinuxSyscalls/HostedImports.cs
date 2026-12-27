using System.ComponentModel;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a program imports that an application runs inside of its own process (<c>rilica compile --hosted</c>): the functions of
/// <see cref="SyscallImports"/>, each of which is told for which run of the program it is called. There may be several at once,
/// and what one has asked for is given back when it has ended.
/// </summary>
#pragma warning disable IDE1006 // The names are the imports'
[EditorBrowsable(EditorBrowsableState.Never)]
public static class HostedImports
{
    /// <inheritdoc cref="SyscallImports.__rilica_syscall"/>
    public static long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f, ProgramInstance program) =>
        SyscallImports.Answer(program.Host, n, a, b, c, d, e, f);

    /// <summary>A block of so many bytes, or 0 where there is no memory.</summary>
    public static long __rilica_malloc(long size, ProgramInstance program) => program.Blocks.Allocate(size, isZeroed: false);

    /// <inheritdoc cref="SyscallImports.__rilica_calloc"/>
    public static long __rilica_calloc(long size, ProgramInstance program) => program.Blocks.Allocate(size, isZeroed: true);

    /// <inheritdoc cref="SyscallImports.__rilica_realloc"/>
    public static long __rilica_realloc(long block, long size, ProgramInstance program) => program.Blocks.Reallocate(block, size);

    /// <inheritdoc cref="SyscallImports.__rilica_aligned_alloc"/>
    public static long __rilica_aligned_alloc(long alignment, long size, ProgramInstance program) => program.Blocks.AllocateAligned(alignment, size);

    /// <inheritdoc cref="SyscallImports.__rilica_free"/>
    public static void __rilica_free(long block, ProgramInstance program) => ProgramBlocks.Free(block);

    /// <summary>How many bytes of a block the program may use: those it asked for.</summary>
    public static long __rilica_malloc_usable_size(long block, ProgramInstance program) => ProgramBlocks.SizeOf(block);
}
