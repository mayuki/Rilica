using System.Collections.Concurrent;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary><see cref="SyscallImports"/> for a program of which the test asks how often it made a system call.</summary>
#pragma warning disable IDE1006 // The names are the imports'
public static class CountedSyscallImports
{
    private static readonly ConcurrentDictionary<(LinuxSyscallHost Host, long Number), int> s_calls = [];

    /// <summary>How often the program of a host has made a system call so far, on all of its threads.</summary>
    public static int CallsOf(LinuxSyscallHost host, long number) => s_calls.GetValueOrDefault((host, number));

    public static long __rilica_syscall(long n, long a, long b, long c, long d, long e, long f)
    {
        s_calls.AddOrUpdate((LinuxSyscallHost.Current, n), 1, static (_, count) => count + 1);
        return SyscallImports.__rilica_syscall(n, a, b, c, d, e, f);
    }

    public static long __rilica_malloc(long size) => SyscallImports.__rilica_malloc(size);
    public static long __rilica_calloc(long size) => SyscallImports.__rilica_calloc(size);
    public static long __rilica_realloc(long block, long size) => SyscallImports.__rilica_realloc(block, size);
    public static long __rilica_aligned_alloc(long alignment, long size) => SyscallImports.__rilica_aligned_alloc(alignment, size);
    public static void __rilica_free(long block) => SyscallImports.__rilica_free(block);
    public static long __rilica_malloc_usable_size(long block) => SyscallImports.__rilica_malloc_usable_size(block);
}
