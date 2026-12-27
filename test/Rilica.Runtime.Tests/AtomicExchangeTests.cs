using System.Runtime.CompilerServices;

namespace Rilica.Runtime.Tests;

/// <summary>
/// What a compare and exchange of 32 bits leaves above them, where the value it is compared with was cut from one of
/// 64 bits: on x64 the instruction does not write the register of a value that is equal, and the JIT takes it for
/// written.
/// </summary>
public sealed unsafe class AtomicExchangeTests
{
    [Theory]
    [InlineData(0x1234_5678_0000_0005, 5, 7)]
    [InlineData(-1L << 32 | 5, 5, 7)]
    [InlineData(0x1234_5678_0000_0005, 6, 6)]
    public void WhatWasFoundIsZeroExtended(long expected, int stored, int left)
    {
        long* values = stackalloc long[] { expected, 7, 0 };
        foreach (var exchange in (Exchange[])[Exchange32, Exchange4, Exchange2, Exchange1])
        {
            int memory = stored;
            values[2] = 0;
            ulong found = exchange((nint)(&memory), values);
            Assert.Equal(((ulong)stored, left, expected), (found, memory, values[2]));
        }
    }

    private delegate ulong Exchange(nint address, long* values);

    // Optimized from the first call: without that every value is loaded where it is used
    private const MethodImplOptions Optimized = MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization;

    [MethodImpl(Optimized)]
    private static ulong Exchange32(nint address, long* values) =>
        (uint)Ops.AtomicCompareExchange32(address, (int)Expected(values), (int)values[1]);

    [MethodImpl(Optimized)]
    private static ulong Exchange4(nint address, long* values) =>
        (ulong)Ops.AtomicCompareExchange(address, Expected(values), values[1], 4);

    [MethodImpl(Optimized)]
    private static ulong Exchange2(nint address, long* values) =>
        (ulong)Ops.AtomicCompareExchange(address, Expected(values), values[1], 2);

    [MethodImpl(Optimized)]
    private static ulong Exchange1(nint address, long* values) =>
        (ulong)Ops.AtomicCompareExchange(address, Expected(values), values[1], 1);

    /// <summary>
    /// The value to compare with. All its 64 bits are used, or only those that are compared would be loaded and there
    /// would be nothing above them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Expected(long* values)
    {
        long expected = values[0];
        values[2] = expected;
        return expected;
    }
}
