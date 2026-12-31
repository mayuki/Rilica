using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <summary>
/// What generated code calls for the operations that are no single instruction of CIL. The methods are small and
/// inlined into their callers; a pointer here is an address of the host (the memory's address already added).
/// </summary>
/// <remarks>
/// The names and signatures are the interface between the compiler and compiled assemblies: a method is added, never
/// changed, so that an assembly compiled earlier keeps running.
/// </remarks>
public static unsafe partial class Ops
{
    // ---- Traps: the exception is returned and the generated code throws it ----

    public static Exception Unreachable() => new TrapException("unreachable code was reached");

    public static Exception UnboundImport(string name) => new TrapException($"the import '{name}' is not bound to a function of the host");

    public static Exception UndefinedFunction(string name) => new TrapException($"'{name}' is called and nothing defines it");

    public static Exception SignatureMismatch(string name) => new TrapException($"'{name}' is called with arguments of types that its definition cannot take");

    public static Exception IndirectCallTrap(long index, nint table, int size, int expectedType)
    {
        if ((ulong)index >= (ulong)size)
        {
            return new TrapException($"a call through a pointer: {index} is no function (the table has {size} entries)");
        }

        int actual = *(int*)((byte*)table + (index << FunctionTable.EntryShift) + FunctionTable.TypeOffset);
        return actual == FunctionTable.NoType
            ? new TrapException(index == 0 ? "a call through a null pointer" : $"a call through a pointer: entry {index} of the table is empty")
            : new TrapException($"a call through a pointer: function {index} has type #{actual}, and the call is of type #{expectedType}");
    }

    /// <summary>The same where a pointer to a function is the address of its entry (<see cref="FunctionTable"/>).</summary>
    /// <param name="data">Where the program's data begins, before which the entries are.</param>
    public static Exception PointerCallTrap(long pointer, nint data, int size, int expectedType)
    {
        if (pointer == 0)
        {
            return new TrapException("a call through a null pointer");
        }

        long distance = data - pointer;
        if (distance <= 0 || distance > (long)size * FunctionTable.EntrySize || distance % FunctionTable.EntrySize != 0)
        {
            return new TrapException($"a call through a pointer: 0x{pointer:x} is no function");
        }

        long index = (distance / FunctionTable.EntrySize) - 1;
        int actual = *(int*)((byte*)pointer + FunctionTable.TypeOffset);
        return new TrapException(
            actual == FunctionTable.NoType
                ? $"a call through a pointer: entry {index} of the table is empty"
                : $"a call through a pointer: function {index} has type #{actual}, and the call is of type #{expectedType}");
    }

    /// <summary>
    /// The pointer whose lower half a number of 32 bits is, as WebAssembly's calls through pointers take it. A number that is not
    /// of an entry stays as it is.
    /// </summary>
    /// <param name="data">Where the program's data begins, before which the entries of the function table are.</param>
    /// <param name="size">How many entries there are.</param>
    public static long PointerOfLowerHalf(long number, nint data, int size)
    {
        uint distance = (uint)data - (uint)number;
        return distance - 1 < (ulong)size * FunctionTable.EntrySize ? data - distance : number;
    }

    // ---- The memory an instance is made on ----

    /// <summary>
    /// Refuses a memory that has, or can grow to have, bytes that the program's pointers do not reach. A program
    /// compiled for a memory of at most 4 GiB takes the low 32 bits of a pointer for the address: on a larger
    /// memory it would read and write the wrong bytes, and nothing would say so.
    /// </summary>
    public static void CheckMemoryReach(LinearMemory memory, long reach)
    {
        if (memory.Capacity > reach)
        {
            throw new ArgumentException(
                $"the program was compiled for a memory of at most {reach >> 20} MiB, and this one {(memory.IsGuarded ? "can grow to" : "has")} {memory.Capacity >> 20} MiB",
                nameof(memory));
        }
    }

    // ---- Selection without a branch ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Select32(int whenTrue, int whenFalse, int condition) => condition != 0 ? whenTrue : whenFalse;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Select64(long whenTrue, long whenFalse, int condition) => condition != 0 ? whenTrue : whenFalse;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SelectF32(float whenTrue, float whenFalse, int condition) => condition != 0 ? whenTrue : whenFalse;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double SelectF64(double whenTrue, double whenFalse, int condition) => condition != 0 ? whenTrue : whenFalse;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Select128(UInt128 whenTrue, UInt128 whenFalse, int condition) => condition != 0 ? whenTrue : whenFalse;

    // ---- Integers of widths that are no CIL type ----

    /// <summary>
    /// Loads an integer of 3, 5, 6 or 7 bytes, zero-extended: its first bytes and its last, which may have some in common.
    /// (Copied to a local and read there as one, it would wait until both parts are written.)
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long LoadBytes(nint address, int count) => count == 3
        ? (uint)(Unsafe.ReadUnaligned<ushort>((void*)address) | *((byte*)address + 2) << 16)
        : Unsafe.ReadUnaligned<uint>((void*)address) | (long)Unsafe.ReadUnaligned<uint>((byte*)address + count - 4) << (8 * (count - 4));

    /// <summary>Stores the low bytes of an integer, 3, 5, 6 or 7 of them, in the same way.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreBytes(nint address, long value, int count)
    {
        if (count == 3)
        {
            Unsafe.WriteUnaligned((void*)address, (ushort)value);
            *((byte*)address + 2) = (byte)(value >> 16);
            return;
        }

        Unsafe.WriteUnaligned((void*)address, (uint)value);
        Unsafe.WriteUnaligned((byte*)address + count - 4, (uint)(value >> (8 * (count - 4))));
    }

    /// <summary>
    /// Loads an integer of 9 to 15 bytes, zero-extended: its first eight bytes and its last eight, which have some in common.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 LoadBytes128(nint address, int count) => new(
        Unsafe.ReadUnaligned<ulong>((byte*)address + count - 8) >> (8 * (16 - count)),
        Unsafe.ReadUnaligned<ulong>((void*)address));

    /// <summary>Stores the low bytes of an integer, 9 to 15 of them, in the same way.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreBytes128(nint address, UInt128 value, int count)
    {
        ulong low = (ulong)value, high = (ulong)(value >> 64);
        int common = 8 * (16 - count);
        Unsafe.WriteUnaligned((void*)address, low);
        Unsafe.WriteUnaligned((byte*)address + count - 8, high << common | low >> (64 - common));
    }

    // ---- 128-bit integers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 SignExtend64To128(long value) => (UInt128)(Int128)value;

    /// <summary>Sign-extends the low <paramref name="bits"/> bits of a value to 128 bits.</summary>
    public static UInt128 SignExtend128(UInt128 value, int bits)
    {
        int shift = 128 - bits;
        return (UInt128)((Int128)(value << shift) >> shift);
    }

    /// <summary>Clears all but the low <paramref name="bits"/> bits of a value.</summary>
    public static UInt128 ZeroExtend128(UInt128 value, int bits) => value & ((UInt128.One << bits) - 1);

    public static UInt128 SignedDivide128(UInt128 left, UInt128 right) => (UInt128)((Int128)left / (Int128)right);

    public static UInt128 SignedRemainder128(UInt128 left, UInt128 right) => (UInt128)((Int128)left % (Int128)right);

    public static UInt128 ShiftRightArithmetic128(UInt128 value, int count) => (UInt128)((Int128)value >> count);

    public static int SignedLessThan128(UInt128 left, UInt128 right) => (Int128)left < (Int128)right ? 1 : 0;

    public static int LessThan128(UInt128 left, UInt128 right) => left < right ? 1 : 0;

    public static int Equals128(UInt128 left, UInt128 right) => left == right ? 1 : 0;

    public static UInt128 UnsignedMin128(UInt128 left, UInt128 right) => UInt128.Min(left, right);

    public static UInt128 UnsignedMax128(UInt128 left, UInt128 right) => UInt128.Max(left, right);

    public static UInt128 SignedMin128(UInt128 left, UInt128 right) => (UInt128)Int128.Min((Int128)left, (Int128)right);

    public static UInt128 SignedMax128(UInt128 left, UInt128 right) => (UInt128)Int128.Max((Int128)left, (Int128)right);

    /// <summary>The number without its sign, of which the least there is stays as it is.</summary>
    public static UInt128 Abs128(UInt128 value) => (Int128)value < 0 ? UInt128.Zero - value : value;

    // ---- Bits ----

    /// <summary><c>llvm.fshl</c> of a width up to 32: the high bits of <c>high:low</c> shifted left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FunnelShiftLeft(int high, int low, int amount, int bits)
    {
        uint mask = bits == 32 ? uint.MaxValue : (1u << bits) - 1;
        uint h = (uint)high & mask, l = (uint)low & mask;
        int count = (int)((uint)amount % (uint)bits);
        return count == 0 ? (int)h : (int)(((h << count) | (l >> (bits - count))) & mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FunnelShiftLeft64(long high, long low, long amount)
    {
        int count = (int)((ulong)amount & 63);
        return count == 0 ? high : (long)(((ulong)high << count) | ((ulong)low >> (64 - count)));
    }

    /// <summary><c>llvm.fshl</c> of 32 bits with one value for both halves: the value rotated left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RotateLeft32(int value, int amount) => (int)System.Numerics.BitOperations.RotateLeft((uint)value, amount);

    /// <summary><c>llvm.fshr</c> of 32 bits with one value for both halves: the value rotated right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RotateRight32(int value, int amount) => (int)System.Numerics.BitOperations.RotateRight((uint)value, amount);

    /// <summary><c>llvm.fshl</c> of 64 bits with one value for both halves: the value rotated left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long RotateLeft64(long value, long amount) => (long)System.Numerics.BitOperations.RotateLeft((ulong)value, (int)amount);

    /// <summary><c>llvm.fshr</c> of 64 bits with one value for both halves: the value rotated right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long RotateRight64(long value, long amount) => (long)System.Numerics.BitOperations.RotateRight((ulong)value, (int)amount);

    /// <summary><c>llvm.fshr</c> of a width up to 32: the low bits of <c>high:low</c> shifted right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FunnelShiftRight(int high, int low, int amount, int bits)
    {
        uint mask = bits == 32 ? uint.MaxValue : (1u << bits) - 1;
        uint h = (uint)high & mask, l = (uint)low & mask;
        int count = (int)((uint)amount % (uint)bits);
        return count == 0 ? (int)l : (int)(((l >> count) | (h << (bits - count))) & mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FunnelShiftRight64(long high, long low, long amount)
    {
        int count = (int)((ulong)amount & 63);
        return count == 0 ? low : (long)(((ulong)low >> count) | ((ulong)high << (64 - count)));
    }

    /// <summary><c>llvm.fshl</c> of 33 to 63 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FunnelShiftLeftPart64(long high, long low, long amount, int bits)
    {
        ulong mask = (1UL << bits) - 1, h = (ulong)high & mask, l = (ulong)low & mask;
        int count = (int)((ulong)amount % (ulong)bits);
        return count == 0 ? (long)h : (long)(((h << count) | (l >> (bits - count))) & mask);
    }

    /// <summary><c>llvm.fshr</c> of 33 to 63 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FunnelShiftRightPart64(long high, long low, long amount, int bits)
    {
        ulong mask = (1UL << bits) - 1, h = (ulong)high & mask, l = (ulong)low & mask;
        int count = (int)((ulong)amount % (ulong)bits);
        return count == 0 ? (long)l : (long)(((l >> count) | (h << (bits - count))) & mask);
    }

    /// <summary><c>llvm.fshl</c> of 65 to 128 bits. The amount has nothing above its width, the halves may.</summary>
    public static UInt128 FunnelShiftLeft128(UInt128 high, UInt128 low, UInt128 amount, int bits)
    {
        int count = (int)(amount % (UInt128)bits);
        return count == 0 ? high : (high << count) | ((low & (UInt128.MaxValue >> (128 - bits))) >> (bits - count));
    }

    /// <summary><c>llvm.fshr</c> of 65 to 128 bits. The amount has nothing above its width, the halves may.</summary>
    public static UInt128 FunnelShiftRight128(UInt128 high, UInt128 low, UInt128 amount, int bits)
    {
        int count = (int)(amount % (UInt128)bits);
        return count == 0 ? low : ((low & (UInt128.MaxValue >> (128 - bits))) >> count) | (high << (bits - count));
    }

    /// <summary>Reverses the low <paramref name="bits"/> bits of a value of 65 to 128.</summary>
    public static UInt128 BitReverse128(UInt128 value, int bits) =>
        new UInt128((ulong)BitReverse((long)(ulong)value, 64), (ulong)BitReverse((long)(ulong)(value >> 64), 64)) >> (128 - bits);

    /// <summary>The bits of a number in the opposite order: what Arm64 has an instruction for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BitReverse32(int value)
    {
        if (ArmBase.IsSupported)
        {
            return ArmBase.ReverseElementBits(value);
        }

        uint bits = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((uint)value);
        bits = ((bits >> 4) & 0x0F0F0F0F) | ((bits & 0x0F0F0F0F) << 4);
        bits = ((bits >> 2) & 0x33333333) | ((bits & 0x33333333) << 2);
        return (int)(((bits >> 1) & 0x55555555) | ((bits & 0x55555555) << 1));
    }

    /// <summary>The bits of a number of 64 bits in the opposite order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long BitReverse64(long value)
    {
        if (ArmBase.Arm64.IsSupported)
        {
            return ArmBase.Arm64.ReverseElementBits(value);
        }

        ulong bits = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ulong)value);
        bits = ((bits >> 4) & 0x0F0F0F0F0F0F0F0F) | ((bits & 0x0F0F0F0F0F0F0F0F) << 4);
        bits = ((bits >> 2) & 0x3333333333333333) | ((bits & 0x3333333333333333) << 2);
        return (long)(((bits >> 1) & 0x5555555555555555) | ((bits & 0x5555555555555555) << 1));
    }

    /// <summary>
    /// Reverses the low <paramref name="bits"/> bits of a value. (The compiler calls the two before. Assemblies that it compiled
    /// before call this.)
    /// </summary>
    public static long BitReverse(long value, int bits)
    {
        ulong v = (ulong)value, result = 0;
        for (int i = 0; i < bits; i++)
        {
            result = (result << 1) | (v & 1);
            v >>= 1;
        }

        return (long)result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Abs32(int value) => value < 0 ? -value : value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Abs64(long value) => value < 0 ? -value : value;

    /// <summary>Unsigned saturating addition of two values of a width, both zero-extended.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AddSaturateUnsigned(long left, long right, int bits)
    {
        ulong sum = (ulong)left + (ulong)right;
        if (bits == 64)
        {
            return sum < (ulong)left ? -1L : (long)sum;
        }

        ulong maximum = (1UL << bits) - 1;
        return (long)Math.Min(sum, maximum);
    }

    /// <summary>Unsigned saturating subtraction of two values, both zero-extended.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SubtractSaturateUnsigned(long left, long right) => (left - right) & -(long)((ulong)left > (ulong)right ? 1 : 0);

    /// <summary>Signed saturating addition of two values of a width, both sign-extended.</summary>
    public static long AddSaturateSigned(long left, long right, int bits)
    {
        Int128 sum = (Int128)left + right;
        Int128 maximum = (Int128.One << (bits - 1)) - 1, minimum = -(Int128.One << (bits - 1));
        return (long)Int128.Clamp(sum, minimum, maximum);
    }

    /// <summary>Signed saturating subtraction of two values of a width, both sign-extended.</summary>
    public static long SubtractSaturateSigned(long left, long right, int bits)
    {
        Int128 difference = (Int128)left - right;
        Int128 maximum = (Int128.One << (bits - 1)) - 1, minimum = -(Int128.One << (bits - 1));
        return (long)Int128.Clamp(difference, minimum, maximum);
    }

    /// <summary>
    /// The sum of two values of a width of 65 to 128 bits, both extended as their sign says, or the end of the width that
    /// it lies beyond: that of the first one's sign, since both have one.
    /// </summary>
    public static UInt128 AddSaturate128(UInt128 left, UInt128 right, int bits, int signed) =>
        AddOverflows128(left, right, bits, signed) == 0 ? left + right
        : signed == 0 ? UInt128.MaxValue >> (128 - bits)
        : EndOfWidth(left, bits);

    /// <summary>The difference of two such values, or the end of the width that it lies beyond.</summary>
    public static UInt128 SubtractSaturate128(UInt128 left, UInt128 right, int bits, int signed) =>
        SubtractOverflows128(left, right, bits, signed) == 0 ? left - right
        : signed == 0 ? UInt128.Zero
        : EndOfWidth(left, bits);

    /// <summary>The least number of a width where a number is negative, else the greatest.</summary>
    private static UInt128 EndOfWidth(UInt128 value, int bits) =>
        (Int128)value < 0 ? UInt128.MaxValue << (bits - 1) : (UInt128.One << (bits - 1)) - 1;

    /// <summary>
    /// Four unsigned shorts, each decreased by the same unsigned amount, stopping at zero. (The compiler makes a vector's
    /// subtraction of these now. Assemblies that it compiled before call this.)
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SubtractSaturate16x4(long values, int amount)
    {
        // The amount can be wider than a lane. Truncating it would leave some entries nonzero.
        var by = Vector128.NarrowWithSaturation(Vector128.Create((uint)amount), Vector128<uint>.Zero);
        var entries = Vector128.CreateScalar(values).AsUInt16();
        return Vector128.SubtractSaturate(entries, by).AsInt64().ToScalar();
    }

    // ---- Memory ----

    /// <summary>A data cache hint for a read or write. The address need not be safe to dereference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Prefetch(nint address, int locality)
    {
        // LLVM's locality is constant at each call. Higher locality requests a closer cache.
        if (Sse.IsSupported)
        {
            switch (locality)
            {
                case 0: Sse.PrefetchNonTemporal((void*)address); break;
                case 1: Sse.Prefetch2((void*)address); break;
                case 2: Sse.Prefetch1((void*)address); break;
                case 3: Sse.Prefetch0((void*)address); break;
            }
        }
    }

    /// <summary>
    /// A volatile load by a program whose pointer may not be aligned, though its type says so. The instruction that the JIT has for it on Arm64 faults
    /// at such an address, while machine code has a plain load there.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LoadVolatile16(nint address)
    {
        if (!ArmBase.IsSupported || (address & 1) == 0)
        {
            return Volatile.Read(ref *(ushort*)address);
        }

        int value = Unsafe.ReadUnaligned<ushort>((void*)address);
        Volatile.ReadBarrier();
        return value;
    }

    /// <inheritdoc cref="LoadVolatile16"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LoadVolatile32(nint address)
    {
        if (!ArmBase.IsSupported || (address & 3) == 0)
        {
            return Volatile.Read(ref *(int*)address);
        }

        int value = Unsafe.ReadUnaligned<int>((void*)address);
        Volatile.ReadBarrier();
        return value;
    }

    /// <inheritdoc cref="LoadVolatile16"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long LoadVolatile64(nint address)
    {
        if (!ArmBase.IsSupported || (address & 7) == 0)
        {
            return Volatile.Read(ref *(long*)address);
        }

        long value = Unsafe.ReadUnaligned<long>((void*)address);
        Volatile.ReadBarrier();
        return value;
    }

    /// <summary>A volatile store by a program whose pointer may not be aligned (<see cref="LoadVolatile16"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreVolatile16(nint address, int value)
    {
        if (!ArmBase.IsSupported || (address & 1) == 0)
        {
            Volatile.Write(ref *(short*)address, (short)value);
            return;
        }

        Volatile.WriteBarrier();
        Unsafe.WriteUnaligned((void*)address, (short)value);
    }

    /// <inheritdoc cref="StoreVolatile16"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreVolatile32(nint address, int value)
    {
        if (!ArmBase.IsSupported || (address & 3) == 0)
        {
            Volatile.Write(ref *(int*)address, value);
            return;
        }

        Volatile.WriteBarrier();
        Unsafe.WriteUnaligned((void*)address, value);
    }

    /// <inheritdoc cref="StoreVolatile16"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreVolatile64(nint address, long value)
    {
        if (!ArmBase.IsSupported || (address & 7) == 0)
        {
            Volatile.Write(ref *(long*)address, value);
            return;
        }

        Volatile.WriteBarrier();
        Unsafe.WriteUnaligned((void*)address, value);
    }

    /// <summary>
    /// Tells the processor that the thread waits for another one in a loop: what C code says with AArch64's <c>yield</c>,
    /// <c>wfe</c> and <c>isb</c>. It gives no time to other threads of the system, and is no instruction on a processor
    /// without one for it.
    /// </summary>
    /// <remarks>
    /// The loop looks at memory again after it, which the C compiler sees to, and the JIT would not: it knows no more
    /// than that the instruction writes no memory, and reads what the loop waits for once, before the loop. The barrier
    /// is what it does not take a load across. (It is no instruction on x64.)
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Pause()
    {
        if (ArmBase.IsSupported)
        {
            ArmBase.Yield();
        }
        else if (X86Base.IsSupported)
        {
            X86Base.Pause();
        }

        Volatile.ReadBarrier();
    }

    /// <summary>
    /// The longest run of bytes that a copy or a fill takes: what lies behind a guarded memory's addresses
    /// (<see cref="LinearMemory"/>). An address is inside those, so a run of at most this length ends in the guard
    /// at the latest, where it faults; a longer one could reach the host's own memory, and is a wild length.
    /// </summary>
    private const ulong LongestRun = 1UL << 32;

    private static Exception RunTooLong(long count) =>
        new TrapException($"a copy, a fill or a comparison of {(ulong)count} bytes: more than any memory has behind an address");

    /// <summary>
    /// The length above which a block's first byte is written before the block is cleared or copied to. The runtime
    /// checks the address of a long block before it hands it to the C library, by reading the destination's first
    /// byte (above 1024 bytes for a clear, and above 2048 or 512 for a copy on some processors). Where the block is
    /// the first thing that touches a page (a page that a kernel's allocator hands out), the page is then read
    /// before it is written: Linux gives a read the page of zeroes that all share, and the write that follows
    /// faults again for the page's own. And where it would have given a large page for the write, it has by then
    /// given the large page of zeroes, which the write breaks into small ones, each of which faults when it is
    /// written to. With the byte written first, the first access is the write.
    /// </summary>
    private const int FirstByteFirst = 512;

    /// <summary>Copies bytes; the ranges may overlap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MemoryCopy(nint destination, nint source, long count)
    {
        // One comparison in the caller for the copies there are most of, the short ones
        if ((ulong)count > FirstByteFirst)
        {
            CopyLong(destination, source, count);
            return;
        }

        NativeMemory.Copy((void*)source, (void*)destination, (nuint)count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyLong(nint destination, nint source, long count)
    {
        if ((ulong)count > LongestRun)
        {
            throw RunTooLong(count);
        }

        CopyFirstByteFirst(destination, source, count);
    }

    /// <summary>
    /// Copies bytes between addresses of the host; the ranges may overlap. For a program whose pointers are such
    /// addresses, which has no memory of its own whose end a block could be too long for.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CopyBlock(nint destination, nint source, long count)
    {
        if ((ulong)count > FirstByteFirst)
        {
            CopyLongBlock(destination, source, count);
            return;
        }

        NativeMemory.Copy((void*)source, (void*)destination, (nuint)count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyLongBlock(nint destination, nint source, long count) => CopyFirstByteFirst(destination, source, count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyFirstByteFirst(nint destination, nint source, long count)
    {
        // The first byte before the block (FirstByteFirst), unless the destination begins inside the source: that
        // byte is still to be copied from
        if ((ulong)(destination - source) >= (ulong)count)
        {
            *(byte*)destination = *(byte*)source;
        }

        NativeMemory.Copy((void*)source, (void*)destination, (nuint)count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MemoryFill(nint destination, int value, long count)
    {
        if ((ulong)count > LongestRun)
        {
            throw RunTooLong(count);
        }

        NativeMemory.Fill((void*)destination, (nuint)count, (byte)value);
    }

    /// <summary>Fills bytes at an address of the host (<see cref="CopyBlock"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FillBlock(nint destination, int value, long count) =>
        NativeMemory.Fill((void*)destination, (nuint)count, (byte)value);

    /// <summary>
    /// Compares two runs of bytes as C's <c>memcmp</c> does: by the first that differs, as numbers without a sign. All of both
    /// may be read, whichever differs.
    /// </summary>
    public static int MemoryCompare(nint left, nint right, long count)
    {
        if ((ulong)count > LongestRun)
        {
            throw RunTooLong(count);
        }

        return CompareBlocks(left, right, count);
    }

    /// <summary>Compares bytes at addresses of the host (<see cref="CopyBlock"/>).</summary>
    /// <remarks>
    /// The first byte is compared in the caller: where a program compares what is mostly different (a name with those of a list),
    /// it is in that.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareBlocks(nint left, nint right, long count)
    {
        if (count == 0)
        {
            return 0;
        }

        int first = *(byte*)left - *(byte*)right;
        return first != 0 ? first : CompareAll(left, right, count);
    }

    /// <summary>Compares a byte or more.</summary>
    /// <remarks>
    /// Most runs are short: a sort's keys, a name that is looked up. How long they are and where they differ is then as good as
    /// random to a processor, and a jump that it predicts wrongly takes longer than all of the comparison. So there is none on
    /// either below 16 bytes, but those that tell three kinds of length apart.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CompareAll(nint left, nint right, long count)
    {
        if ((ulong)count >= (ulong)Vector128<byte>.Count)
        {
            return CompareVectors(left, right, count);
        }

        if (count >= sizeof(uint))
        {
            // The first four bytes and the last four, and between them the four after the first and the four before the last
            // where there are eight or more
            nint second = (nint)((count & sizeof(ulong)) >> 1), last = (nint)count - sizeof(uint), third = last - second;
            return (Order(Eight(left, 0, second), Eight(right, 0, second)) * 2) + Order(Eight(left, third, last), Eight(right, third, last));
        }

        return Three(left, (nint)count) - Three(right, (nint)count);

        // One, two or three bytes as a number that is greater where the first that differs is: some are in it twice
        static int Three(nint from, nint count) => (*(byte*)from << 16) | (((byte*)from)[count >> 1] << 8) | ((byte*)from)[count - 1];

        static ulong Eight(nint from, nint first, nint second) =>
            Unsafe.ReadUnaligned<uint>((void*)(from + first)) | ((ulong)Unsafe.ReadUnaligned<uint>((void*)(from + second)) << 32);
    }

    /// <summary>Compares 16 bytes or more.</summary>
    private static int CompareVectors(nint left, nint right, long count)
    {
        // (.NET's own is faster from there on, which compares longer vectors)
        const int Many = 64;
        if (count >= Many)
        {
            return CompareSpans(left, right, count);
        }

        nint at = 0, last = (nint)count - Vector128<byte>.Count;
        while (Vector128.Load((byte*)left + at) == Vector128.Load((byte*)right + at))
        {
            if (at == last)
            {
                return 0;
            }

            // (the last 16 may be some of those before)
            at = Math.Min(at + Vector128<byte>.Count, last);
        }

        return (Order(Eight(left + at), Eight(right + at)) * 2) + Order(Eight(left + at + sizeof(ulong)), Eight(right + at + sizeof(ulong)));

        static ulong Eight(nint from) => Unsafe.ReadUnaligned<ulong>((void*)from);
    }

    private static int CompareSpans(nint left, nint right, long count)
    {
        for (; count > int.MaxValue; left += int.MaxValue, right += int.MaxValue, count -= int.MaxValue)
        {
            if (Compare(left, right, int.MaxValue) is not 0 and var first)
            {
                return first;
            }
        }

        return Compare(left, right, (int)count);

        static int Compare(nint left, nint right, int count) =>
            new ReadOnlySpan<byte>((void*)left, count).SequenceCompareTo(new ReadOnlySpan<byte>((void*)right, count));
    }

    /// <summary>
    /// -1, 0 or 1, as the first of eight bytes that differ says: as numbers with that in the highest place they compare so. Two
    /// of these are one without a jump, twice the first and the second.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Order(ulong left, ulong right)
    {
        (left, right) = (BinaryPrimitives.ReverseEndianness(left), BinaryPrimitives.ReverseEndianness(right));
        return (left > right ? 1 : 0) - (left < right ? 1 : 0);
    }

    // ---- The initial memory of a memory that several instances of a program run on ----

    /// <summary>
    /// Asks, for an instance that starts, whether it is the one to put the program's initial memory there. The word
    /// at <paramref name="flag"/> is 0 in a new memory, 1 while an instance copies and 2 once the memory is
    /// initialized (as the start function that wasm-ld writes for a shared memory keeps it, which hosts of such
    /// programs read). True for the first to ask, which then calls <see cref="EndSharedImage"/>; the others wait
    /// here until it has.
    /// </summary>
    public static bool BeginSharedImage(nint flag)
    {
        ref int state = ref *(int*)flag;
        if (Interlocked.CompareExchange(ref state, 1, 0) == 0)
        {
            return true;
        }

        var wait = new SpinWait();
        while (Volatile.Read(ref state) != 2)
        {
            wait.SpinOnce();
        }

        return false;
    }

    /// <summary>Says that the initial memory is there.</summary>
    public static void EndSharedImage(nint flag) => Volatile.Write(ref *(int*)flag, 2);

    /// <summary>Copies a segment of the initial memory to its place; a segment that is not there is none.</summary>
    public static void CopySegment(byte[]? segment, nint destination)
    {
        if (segment is { Length: > 0 })
        {
            Marshal.Copy(segment, 0, destination, segment.Length);
        }
    }

    /// <summary>
    /// The answer to a request for more memory, in pages of 64 KiB, of a host whose memory does not grow: the size
    /// where nothing is asked for, and -1 otherwise.
    /// </summary>
    public static long MemoryGrow(long delta, long size) => delta == 0 ? size >> 16 : -1;

    /// <summary>
    /// Asks a memory for more pages of 64 KiB: the size before in pages, or -1 where the memory does not grow so far.
    /// </summary>
    public static long MemoryGrow(long delta, LinearMemory memory) => memory.Grow(delta);

    /// <summary>
    /// Copies the image of a program's initial memory into the memory. The image is a sequence of segments, each an
    /// address and a length (64 bits each, little-endian) and the bytes.
    /// </summary>
    public static void LoadImage(nint image, long imageLength, LinearMemory memory) =>
        CopyImage(image, imageLength, (byte*)memory.Pointer, memory.Size);

    private static void CopyImage(nint image, long imageLength, byte* memory, long size)
    {
        byte* position = (byte*)image, end = position + imageLength;
        while (position < end)
        {
            long address = Unsafe.ReadUnaligned<long>(position);
            long length = Unsafe.ReadUnaligned<long>(position + 8);
            position += 16;
            if (address < 0 || length < 0 || address > size - length)
            {
                throw new TrapException($"the program's data at 0x{address:x} ({length} bytes) is outside the memory of 0x{size:x} bytes");
            }

            NativeMemory.Copy(position, memory + address, (nuint)length);
            position += length;
        }
    }

    /// <summary>
    /// Makes the data of a program whose pointers are addresses of the host: allocates it, copies its image there, and
    /// adds its address to the words of the image that are addresses. Returns the address, which stays the program's
    /// for as long as the process runs, as a library's data does, unless <see cref="ReleaseImage"/> is called.
    /// </summary>
    /// <param name="image">The image, as <see cref="LoadImage"/> takes it.</param>
    /// <param name="relocations">The offsets of the words to add the address to, 64 bits each. A word may be unaligned.</param>
    /// <param name="size">The size of the data, with what is zero and in no segment, and with the stack.</param>
    /// <param name="alignment">What the address is to be a multiple of, a power of two.</param>
    public static nint CreateImage(nint image, long imageLength, nint relocations, int relocationCount, long size, long alignment) =>
        CreateImage(image, imageLength, relocations, relocationCount, size, alignment, before: 0);

    /// <param name="before">How much is to be before the data as well, for the function table: a multiple of the alignment.</param>
    /// <inheritdoc cref="CreateImage(nint, long, nint, int, long, long)"/>
    public static nint CreateImage(nint image, long imageLength, nint relocations, int relocationCount, long size, long alignment, long before)
    {
        byte* memory = VirtualMemory.AllocateZeroed(checked((nuint)(before + size)), checked((nuint)alignment)) + before;
        CopyImage(image, imageLength, memory, size);
        for (int i = 0; i < relocationCount; i++)
        {
            byte* word = memory + Unsafe.ReadUnaligned<long>((long*)relocations + i);
            Unsafe.WriteUnaligned(word, Unsafe.ReadUnaligned<long>(word) + (long)memory);
        }

        return (nint)memory;
    }

    /// <summary>Gives the data of a program back that <see cref="CreateImage(nint, long, nint, int, long, long, long)"/> made: no code of the program is to run after that.</summary>
    /// <param name="size">The size it was made with.</param>
    public static void ReleaseImage(nint memory, long size) => ReleaseImage(memory, size, before: 0);

    /// <inheritdoc cref="ReleaseImage(nint, long)"/>
    public static void ReleaseImage(nint memory, long size, long before) => VirtualMemory.ReleaseZeroed((byte*)memory - before, (nuint)(before + size));

    /// <summary>
    /// Makes the thread-local variables of a program for the thread that calls it: a copy of what every thread's begin
    /// as, which is in the program's data with its addresses relocated, and zeros after it. Returns the copy's address,
    /// which stays the thread's until it has ended (<see cref="ThreadMemory"/>).
    /// </summary>
    /// <param name="template">What to copy.</param>
    /// <param name="size">The size of the variables, with those that are zero at first.</param>
    /// <param name="alignment">What the address is to be a multiple of, a power of two.</param>
    public static nint CreateThreadLocals(nint template, long initializedSize, long size, long alignment)
    {
        void* memory = ThreadMemory.AllocateZeroed(checked((nuint)size), checked((nuint)alignment));
        Buffer.MemoryCopy((void*)template, memory, size, initializedSize);
        return (nint)memory;
    }

    // ---- Atomic operations: the old value is returned ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicExchange32(nint address, int value) => Interlocked.Exchange(ref *(int*)address, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicExchange64(nint address, long value) => Interlocked.Exchange(ref *(long*)address, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicAdd32(nint address, int value) => Interlocked.Add(ref *(int*)address, value) - value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicAdd64(nint address, long value) => Interlocked.Add(ref *(long*)address, value) - value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicAnd32(nint address, int value) => Interlocked.And(ref *(int*)address, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicAnd64(nint address, long value) => Interlocked.And(ref *(long*)address, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicOr32(nint address, int value) => Interlocked.Or(ref *(int*)address, value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicOr64(nint address, long value) => Interlocked.Or(ref *(long*)address, value);

    public static int AtomicXor32(nint address, int value)
    {
        ref int location = ref *(int*)address;
        int current = location;
        while (true)
        {
            int found = Interlocked.CompareExchange(ref location, current ^ value, current);
            if (found == current)
            {
                return found;
            }

            current = found;
        }
    }

    public static long AtomicXor64(nint address, long value)
    {
        ref long location = ref *(long*)address;
        long current = location;
        while (true)
        {
            long found = Interlocked.CompareExchange(ref location, current ^ value, current);
            if (found == current)
            {
                return found;
            }

            current = found;
        }
    }

    /// <summary>The value found is returned; the exchange was made when it equals <paramref name="expected"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int AtomicCompareExchange32(nint address, int expected, int replacement) =>
        Interlocked.CompareExchange(ref *(int*)address, replacement, Comparand(expected));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicCompareExchange64(nint address, long expected, long replacement) =>
        Interlocked.CompareExchange(ref *(long*)address, replacement, expected);

    /// <summary>
    /// An atomic read-modify-write of an operation or a width that has no method of its own: a loop of compare and
    /// exchange. <paramref name="operation"/> is the compiler's number of the operation, <paramref name="bytes"/> the
    /// width (1, 2, 4 or 8). The old value is returned zero-extended. A floating point number is its bits here and is
    /// compared by them: NaN is not equal to itself, and the loop would not end.
    /// </summary>
    public static long AtomicReadModifyWrite(nint address, long value, int operation, int bytes)
    {
        while (true)
        {
            long current = bytes switch
            {
                1 => Volatile.Read(ref *(byte*)address),
                2 => Volatile.Read(ref *(ushort*)address),
                4 => (uint)Volatile.Read(ref *(int*)address),
                _ => Volatile.Read(ref *(long*)address),
            };
            long replacement = AtomicResult(current, value, operation, bytes);
            long found = AtomicCompareExchange(address, current, replacement, bytes);
            if (found == current)
            {
                return current;
            }
        }
    }

    /// <summary>A compare and exchange of a width of 1, 2, 4 or 8 bytes; the value found is zero-extended.</summary>
    public static long AtomicCompareExchange(nint address, long expected, long replacement, int bytes) => bytes switch
    {
        1 => Interlocked.CompareExchange(ref *(byte*)address, (byte)replacement, (byte)expected),
        2 => Interlocked.CompareExchange(ref *(ushort*)address, (ushort)replacement, (ushort)expected),
        4 => (uint)Interlocked.CompareExchange(ref *(int*)address, (int)replacement, Comparand(expected)),
        _ => Interlocked.CompareExchange(ref *(long*)address, replacement, expected),
    };

    /// <summary>
    /// The lower 32 bits of a value, to be compared by an exchange, with zeros above them in its register. An
    /// <see cref="int"/> may have anything there. x64's instruction leaves that register alone where the values are
    /// equal, and it is what was found then; but the JIT (of .NET 10.0.16 and 11.0.1) takes it for written and leaves
    /// out a zero extension that follows. Arm64's instruction always writes it.
    /// </summary>
    /// <remarks>
    /// (It is asked for the architecture, a constant for the JIT: <c>X86Base.X64.IsSupported</c> is false where a setting
    /// takes the methods for single instructions away.)
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Comparand(long expected) =>
        RuntimeInformation.ProcessArchitecture == Architecture.X64 ? (int)((ulong)(expected << 32) >> 32) : (int)expected;

    /// <summary>The numbers of <see cref="AtomicReadModifyWrite"/>'s operations.</summary>
    public const int RmwExchange = 0, RmwAdd = 1, RmwSubtract = 2, RmwAnd = 3, RmwNand = 4, RmwOr = 5, RmwXor = 6,
        RmwMax = 7, RmwMin = 8, RmwUnsignedMax = 9, RmwUnsignedMin = 10, RmwFloatAdd = 11, RmwFloatSubtract = 12,
        RmwFloatMaxNumber = 13, RmwFloatMinNumber = 14, RmwFloatMaximum = 15, RmwFloatMinimum = 16;

    /// <summary>What <see cref="AtomicReadModifyWrite"/> writes, zero-extended.</summary>
    public static long AtomicResult(long current, long value, int operation, int bytes)
    {
        if (operation >= RmwFloatAdd)
        {
            return bytes switch
            {
                2 => BitConverter.HalfToUInt16Bits(
                    Combined(BitConverter.UInt16BitsToHalf((ushort)current), BitConverter.UInt16BitsToHalf((ushort)value), operation)),
                4 => BitConverter.SingleToUInt32Bits(
                    Combined(BitConverter.UInt32BitsToSingle((uint)current), BitConverter.UInt32BitsToSingle((uint)value), operation)),
                _ => BitConverter.DoubleToInt64Bits(
                    Combined(BitConverter.Int64BitsToDouble(current), BitConverter.Int64BitsToDouble(value), operation)),
            };
        }

        int shift = 64 - (8 * bytes);
        long signedCurrent = current << shift >> shift, signedValue = value << shift >> shift;
        ulong mask = bytes == 8 ? ulong.MaxValue : (1UL << (8 * bytes)) - 1;
        ulong unsignedCurrent = (ulong)current & mask, unsignedValue = (ulong)value & mask;
        long result = operation switch
        {
            RmwExchange => value,
            RmwAdd => current + value,
            RmwSubtract => current - value,
            RmwAnd => current & value,
            RmwNand => ~(current & value),
            RmwOr => current | value,
            RmwXor => current ^ value,
            RmwMax => Math.Max(signedCurrent, signedValue),
            RmwMin => Math.Min(signedCurrent, signedValue),
            RmwUnsignedMax => (long)Math.Max(unsignedCurrent, unsignedValue),
            RmwUnsignedMin => (long)Math.Min(unsignedCurrent, unsignedValue),
            _ => throw new TrapException($"atomic operation #{operation}"),
        };
        return (long)((ulong)result & mask);
    }

    private static T Combined<T>(T current, T value, int operation) where T : struct, IBinaryFloatingPointIeee754<T> => operation switch
    {
        RmwFloatAdd => current + value,
        RmwFloatSubtract => current - value,
        RmwFloatMaxNumber => T.MaxNumber(current, value),
        RmwFloatMinNumber => T.MinNumber(current, value),
        RmwFloatMaximum => T.Max(current, value),
        RmwFloatMinimum => T.Min(current, value),
        _ => throw new TrapException($"atomic operation #{operation}"),
    };

    // ---- Waiting on a word of memory ----

    /// <summary>Waits while a 32-bit word holds a value. 0: woken, 1: the word held another value, 2: timed out.</summary>
    public static int AtomicWait32(nint address, int expected, long timeoutNanoseconds) =>
        AtomicWaiters.Wait32((int*)address, expected, timeoutNanoseconds);

    /// <summary>Wakes up to <paramref name="count"/> waiters of a word and returns how many were woken.</summary>
    public static int AtomicNotify(nint address, int count) => AtomicWaiters.Notify((void*)address, count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MemoryBarrier() => Interlocked.MemoryBarrier();

    /// <summary>
    /// A full barrier: an atomic operation that changes nothing, on a word that is the caller's instance's own. It
    /// orders what <see cref="Interlocked.MemoryBarrier"/> orders, and is not on the thread's stack beside the
    /// return address, where that one's operation is and waits for what the call stored.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FullBarrier(ref int word) => Interlocked.Or(ref word, 0);

    /// <summary>
    /// The barrier of a fence that is not sequentially consistent, in its two halves: loads before it stay before
    /// what follows, and stores after it stay after what precedes. A processor that orders its loads and stores so
    /// itself (x64) has nothing to do for either.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ReadBarrier() => Volatile.ReadBarrier();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteBarrier() => Volatile.WriteBarrier();

    // ---- 128-bit arithmetic ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Create128(long high, long low) => new((ulong)high, (ulong)low);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 ZeroExtend64To128(long value) => (ulong)value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Truncate128To64(UInt128 value) => (long)(ulong)value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Add128(UInt128 left, UInt128 right) => left + right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Subtract128(UInt128 left, UInt128 right) => left - right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Multiply128(UInt128 left, UInt128 right) => left * right;

    /// <summary>
    /// Whether the sum of two integers of <paramref name="bits"/> bits (65 to 128, extended to 128 as their sign
    /// says) does not fit that many bits.
    /// </summary>
    public static int AddOverflows128(UInt128 left, UInt128 right, int bits, int signed) =>
        Overflows(Exact(left, signed) + Exact(right, signed), bits, signed);

    public static int SubtractOverflows128(UInt128 left, UInt128 right, int bits, int signed) =>
        Overflows(Exact(left, signed) - Exact(right, signed), bits, signed);

    public static int MultiplyOverflows128(UInt128 left, UInt128 right, int bits, int signed) =>
        Overflows(Exact(left, signed) * Exact(right, signed), bits, signed);

    private static BigInteger Exact(UInt128 value, int signed) => signed != 0 ? (BigInteger)(Int128)value : (BigInteger)value;

    private static int Overflows(BigInteger exact, int bits, int signed)
    {
        var range = BigInteger.One << (signed != 0 ? bits - 1 : bits);
        return exact >= range || exact < (signed != 0 ? -range : BigInteger.Zero) ? 1 : 0;
    }

    /// <summary>
    /// A quotient of numbers of 128 bits. Long numbers are divided by a digit so, with what the digit before has left above the next: then the quotient has
    /// one word.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Divide128(UInt128 left, UInt128 right)
    {
        if ((ulong)(right >> 64) != 0)
        {
            return DivideAny128(left, right);
        }

        ulong high = (ulong)(left >> 64), low = (ulong)left, divisor = (ulong)right, upper = 0;
        if (high == 0)
        {
            // As by a small divisor where a number's digits have less than 64 bits. A processor that foresees this jump does not wait for the upper word,
            // which is the last thing that the step before computes.
            return low / divisor;
        }

        if (high >= divisor)
        {
            upper = high / divisor;
            high -= upper * divisor;
        }

        return new UInt128(upper, WideDivision.Divide(high, low, divisor));
    }

    private static UInt128 DivideAny128(UInt128 left, UInt128 right) => left / right;

    /// <inheritdoc cref="Divide128"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Remainder128(UInt128 left, UInt128 right)
    {
        if ((ulong)(right >> 64) != 0)
        {
            return RemainderOfAny128(left, right);
        }

        ulong high = (ulong)(left >> 64), low = (ulong)left, divisor = (ulong)right;
        if (high == 0)
        {
            return low % divisor;
        }

        if (high >= divisor)
        {
            high %= divisor;
        }

        return low - (WideDivision.Divide(high, low, divisor) * divisor);
    }

    private static UInt128 RemainderOfAny128(UInt128 left, UInt128 right) => left % right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 And128(UInt128 left, UInt128 right) => left & right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Or128(UInt128 left, UInt128 right) => left | right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Xor128(UInt128 left, UInt128 right) => left ^ right;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 ShiftLeft128(UInt128 value, int count) => value << count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 ShiftRight128(UInt128 value, int count) => value >> count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Load128(nint address) => Unsafe.ReadUnaligned<UInt128>((void*)address);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store128(nint address, UInt128 value) => Unsafe.WriteUnaligned((void*)address, value);

    // ---- What the processor has an instruction for ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 ReverseEndianness128(UInt128 value) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 PopCount128(UInt128 value) => UInt128.PopCount(value);

    /// <summary>The bits that are clear above the highest set one, of a value of a width with nothing above it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 LeadingZeroCount128(UInt128 value, int bits) => UInt128.LeadingZeroCount(value) - (UInt128)(128 - bits);

    /// <summary>The bits that are clear below the lowest set one, of a value of a width: that width where none is set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 TrailingZeroCount128(UInt128 value, int bits) => UInt128.Min(UInt128.TrailingZeroCount(value), (UInt128)bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ReverseEndianness16(int value) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ushort)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ReverseEndianness32(int value) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ReverseEndianness64(long value) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PopCount32(int value) => BitOperations.PopCount((uint)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long PopCount64(long value) => BitOperations.PopCount((ulong)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LeadingZeroCount32(int value) => BitOperations.LeadingZeroCount((uint)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long LeadingZeroCount64(long value) => BitOperations.LeadingZeroCount((ulong)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TrailingZeroCount32(int value) => BitOperations.TrailingZeroCount(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long TrailingZeroCount64(long value) => BitOperations.TrailingZeroCount(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int UnsignedMin32(int left, int right) => (int)Math.Min((uint)left, (uint)right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int UnsignedMax32(int left, int right) => (int)Math.Max((uint)left, (uint)right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long UnsignedMin64(long left, long right) => (long)Math.Min((ulong)left, (ulong)right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long UnsignedMax64(long left, long right) => (long)Math.Max((ulong)left, (ulong)right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SignedMin32(int left, int right) => Math.Min(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SignedMax32(int left, int right) => Math.Max(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SignedMin64(long left, long right) => Math.Min(left, right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long SignedMax64(long left, long right) => Math.Max(left, right);

    /// <summary>The high 64 bits of the product of two unsigned 64-bit integers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long MultiplyHighUnsigned64(long left, long right) => (long)Math.BigMul((ulong)left, (ulong)right, out _);

    /// <summary>The high 64 bits of the product of two signed 64-bit integers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long MultiplyHighSigned64(long left, long right) => Math.BigMul(left, right, out _);

    /// <summary>
    /// The product of two numbers of 32 bits without its lower <paramref name="bits"/> (1 to 32), where <paramref name="factor"/> is
    /// what <see cref="FactorOfCutProduct"/> made of the second.
    /// </summary>
    /// <remarks>
    /// On Arm64 the upper half of (left * 2^31) * (right * 2^(33 - bits)): the JIT makes one instruction of a widening and a shift by
    /// less than 32 (<c>sbfiz</c>), and the product needs no shift after it (<c>smulh</c>).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MultiplyAndCut(int left, long factor, int bits) =>
        ArmBase.Arm64.IsSupported ? (int)ArmBase.Arm64.MultiplyHigh((long)left << 31, factor) : (int)((left * factor) >> bits);

    /// <summary>What <see cref="MultiplyAndCut"/> multiplies by.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FactorOfCutProduct(long value, int bits) => ArmBase.Arm64.IsSupported ? value << (33 - bits) : value;

    // ---- Floating point ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Int32BitsToSingle(int value) => BitConverter.Int32BitsToSingle(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SingleToInt32Bits(float value) => BitConverter.SingleToInt32Bits(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Int64BitsToDouble(long value) => BitConverter.Int64BitsToDouble(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long DoubleToInt64Bits(double value) => BitConverter.DoubleToInt64Bits(value);

    public static float AbsF32(float value) => MathF.Abs(value);

    public static double AbsF64(double value) => Math.Abs(value);

    public static float SqrtF32(float value) => MathF.Sqrt(value);

    public static double SqrtF64(double value) => Math.Sqrt(value);

    public static float FloorF32(float value) => MathF.Floor(value);

    public static double FloorF64(double value) => Math.Floor(value);

    public static float CeilingF32(float value) => MathF.Ceiling(value);

    public static double CeilingF64(double value) => Math.Ceiling(value);

    public static float TruncateF32(float value) => MathF.Truncate(value);

    public static double TruncateF64(double value) => Math.Truncate(value);

    public static float RoundToEvenF32(float value) => MathF.Round(value, MidpointRounding.ToEven);

    public static double RoundToEvenF64(double value) => Math.Round(value, MidpointRounding.ToEven);

    public static float RoundAwayFromZeroF32(float value) => MathF.Round(value, MidpointRounding.AwayFromZero);

    public static double RoundAwayFromZeroF64(double value) => Math.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>What is left of a number without its integer, with the number's sign (<c>modf</c>): of an infinite one, zero.</summary>
    public static float FractionF32(float value) => MathF.CopySign(float.IsInfinity(value) ? 0 : value - MathF.Truncate(value), value);

    public static double FractionF64(double value) => Math.CopySign(double.IsInfinity(value) ? 0 : value - Math.Truncate(value), value);

    public static float CopySignF32(float magnitude, float sign) => MathF.CopySign(magnitude, sign);

    public static double CopySignF64(double magnitude, double sign) => Math.CopySign(magnitude, sign);

    public static float MinNumberF32(float left, float right) => float.MinNumber(left, right);

    public static double MinNumberF64(double left, double right) => double.MinNumber(left, right);

    public static float MaxNumberF32(float left, float right) => float.MaxNumber(left, right);

    public static double MaxNumberF64(double left, double right) => double.MaxNumber(left, right);

    // The lesser and the greater as IEEE 754 of 2019 has them (llvm.minimum, llvm.maximum): what is not a number
    // where either is not, and the negative zero below the other

    public static float MinimumF32(float left, float right) => float.Min(left, right);

    public static double MinimumF64(double left, double right) => double.Min(left, right);

    public static float MaximumF32(float left, float right) => float.Max(left, right);

    public static double MaximumF64(double left, double right) => double.Max(left, right);

    /// <summary>
    /// A power whose exponent is an integer (<c>llvm.powi</c>): by squaring, in the order of the function a target
    /// without the instruction calls for it (compiler-rt's <c>__powidf2</c>), so that the last digit is that one's.
    /// </summary>
    public static double PowerF64(double value, int exponent)
    {
        bool isReciprocal = exponent < 0;
        double result = 1;
        while (true)
        {
            if ((exponent & 1) != 0)
            {
                result *= value;
            }

            exponent /= 2;
            if (exponent == 0)
            {
                break;
            }

            value *= value;
        }

        return isReciprocal ? 1 / result : result;
    }

    public static float PowerF32(float value, int exponent)
    {
        bool isReciprocal = exponent < 0;
        float result = 1;
        while (true)
        {
            if ((exponent & 1) != 0)
            {
                result *= value;
            }

            exponent /= 2;
            if (exponent == 0)
            {
                break;
            }

            value *= value;
        }

        return isReciprocal ? 1 / result : result;
    }

    /// <summary>A number times a power of two (<c>llvm.ldexp</c>): exact, or rounded once where the result has fewer digits.</summary>
    public static float ScaleF32(float value, int exponent) => MathF.ScaleB(value, exponent);

    public static double ScaleF64(double value, int exponent) => Math.ScaleB(value, exponent);

    // The functions of a C library, for a program that is linked with none: the host's. A program with a library
    // calls its own (the compiler looks for them), and the last digits of these are not those of that library.

    public static float SinF32(float value) => MathF.Sin(value);

    public static double SinF64(double value) => Math.Sin(value);

    public static float CosF32(float value) => MathF.Cos(value);

    public static double CosF64(double value) => Math.Cos(value);

    public static float TanF32(float value) => MathF.Tan(value);

    public static double TanF64(double value) => Math.Tan(value);

    public static float AsinF32(float value) => MathF.Asin(value);

    public static double AsinF64(double value) => Math.Asin(value);

    public static float AcosF32(float value) => MathF.Acos(value);

    public static double AcosF64(double value) => Math.Acos(value);

    public static float AtanF32(float value) => MathF.Atan(value);

    public static double AtanF64(double value) => Math.Atan(value);

    public static float Atan2F32(float y, float x) => MathF.Atan2(y, x);

    public static double Atan2F64(double y, double x) => Math.Atan2(y, x);

    public static float SinhF32(float value) => MathF.Sinh(value);

    public static double SinhF64(double value) => Math.Sinh(value);

    public static float CoshF32(float value) => MathF.Cosh(value);

    public static double CoshF64(double value) => Math.Cosh(value);

    public static float TanhF32(float value) => MathF.Tanh(value);

    public static double TanhF64(double value) => Math.Tanh(value);

    public static float ExpF32(float value) => MathF.Exp(value);

    public static double ExpF64(double value) => Math.Exp(value);

    public static float Exp2F32(float value) => float.Exp2(value);

    public static double Exp2F64(double value) => double.Exp2(value);

    public static float Exp10F32(float value) => float.Exp10(value);

    public static double Exp10F64(double value) => double.Exp10(value);

    public static float LogF32(float value) => MathF.Log(value);

    public static double LogF64(double value) => Math.Log(value);

    public static float Log2F32(float value) => MathF.Log2(value);

    public static double Log2F64(double value) => Math.Log2(value);

    public static float Log10F32(float value) => MathF.Log10(value);

    public static double Log10F64(double value) => Math.Log10(value);

    public static float PowF32(float value, float exponent) => MathF.Pow(value, exponent);

    public static double PowF64(double value, double exponent) => Math.Pow(value, exponent);

    /// <summary>
    /// A number cut to an integer of a width up to 64 bits, sign-extended or zero-extended (<c>llvm.fptosi.sat</c>,
    /// <c>llvm.fptoui.sat</c>): one the integer has no room for is the nearest it has, and what is not a number is zero.
    /// </summary>
    public static long SaturateF64(double value, int bits, int signed)
    {
        if (signed != 0)
        {
            long integer = double.ConvertToInteger<long>(value);
            long maximum = bits >= 64 ? long.MaxValue : (1L << (bits - 1)) - 1;
            return Math.Clamp(integer, -maximum - 1, maximum);
        }

        ulong natural = double.ConvertToInteger<ulong>(value);
        return (long)Math.Min(natural, bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1);
    }

    /// <summary>The same to an integer of up to 128 bits.</summary>
    public static UInt128 SaturateWideF64(double value, int bits, int signed) =>
        SoftFloat.ToInteger<DoubleFormat>(BitConverter.DoubleToUInt64Bits(value), bits, signed != 0);

    /// <summary>
    /// Whether a number is of one of the kinds that a mask names (<c>llvm.is.fpclass</c>): a signaling and a quiet
    /// "not a number" 1 and 2; then from negative infinity to positive, a bit each for infinite, normal, subnormal
    /// and zero: 4, 8, 16, 32, 64, 128, 256, 512.
    /// </summary>
    public static int IsClassF32(float value, int mask) =>
        (SoftFloat.ClassOf<SingleFormat>(BitConverter.SingleToUInt32Bits(value)) & mask) != 0 ? 1 : 0;

    public static int IsClassF64(double value, int mask) =>
        (SoftFloat.ClassOf<DoubleFormat>(BitConverter.DoubleToUInt64Bits(value)) & mask) != 0 ? 1 : 0;

    // ---- Less, equal or greater as -1, 0 or 1 (llvm.scmp, llvm.ucmp) ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareSigned32(int left, int right) => left.CompareTo(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareUnsigned32(int left, int right) => ((uint)left).CompareTo((uint)right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareSigned64(long left, long right) => left.CompareTo(right);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareUnsigned64(long left, long right) => ((ulong)left).CompareTo((ulong)right);

    public static int CompareSigned128(UInt128 left, UInt128 right) => ((Int128)left).CompareTo((Int128)right);

    public static int CompareUnsigned128(UInt128 left, UInt128 right) => left.CompareTo(right);

    // ---- Floating point of 128 bits (fp128, a C program's long double): its bits in an integer ----
    //
    // CIL has no such number, so its arithmetic is software (SoftFloat), rounded once to the nearest.

    private static UInt128 SignF128 => UInt128.One << 127;

    public static UInt128 AddF128(UInt128 left, UInt128 right) => SoftFloat.Add<QuadFormat>(left, right);

    public static UInt128 SubtractF128(UInt128 left, UInt128 right) => SoftFloat.Subtract<QuadFormat>(left, right);

    public static UInt128 MultiplyF128(UInt128 left, UInt128 right) => SoftFloat.Multiply<QuadFormat>(left, right);

    public static UInt128 DivideF128(UInt128 left, UInt128 right) => SoftFloat.Divide<QuadFormat>(left, right);

    /// <summary><c>frem</c>, which is C's <c>fmod</c>: what is left of a division whose quotient is cut to an integer.</summary>
    public static UInt128 RemainderF128(UInt128 left, UInt128 right) => SoftFloat.Remainder<QuadFormat>(left, right);

    public static UInt128 NegateF128(UInt128 value) => value ^ SignF128;

    public static UInt128 AbsF128(UInt128 value) => value & ~SignF128;

    public static UInt128 CopySignF128(UInt128 magnitude, UInt128 sign) => (magnitude & ~SignF128) | (sign & SignF128);

    public static UInt128 FractionF128(UInt128 value) =>
        CopySignF128(AbsF128(value) == BinaryFormat<QuadFormat>.Infinity ? 0 : SubtractF128(value, TruncateF128(value)), value);

    /// <summary>
    /// Whether two numbers compare as a predicate of <c>fcmp</c> says. The predicate is its number in LLVM, which has
    /// a bit for each way two numbers compare: equal 1, greater 2, less 4, unordered 8.
    /// </summary>
    public static int CompareF128(UInt128 left, UInt128 right, int predicate) =>
        (SoftFloat.Compare<QuadFormat>(left, right) & predicate) != 0 ? 1 : 0;

    /// <summary>A product and a sum, rounded once (<c>llvm.fma</c>).</summary>
    public static UInt128 MultiplyAddF128(UInt128 left, UInt128 right, UInt128 addend) =>
        SoftFloat.MultiplyAdd<QuadFormat>(left, right, addend);

    public static UInt128 SqrtF128(UInt128 value) => SoftFloat.Sqrt<QuadFormat>(value);

    public static UInt128 FloorF128(UInt128 value) => SoftFloat.RoundToIntegral<QuadFormat>(value, Rounding.Down);

    public static UInt128 CeilingF128(UInt128 value) => SoftFloat.RoundToIntegral<QuadFormat>(value, Rounding.Up);

    public static UInt128 TruncateF128(UInt128 value) => SoftFloat.RoundToIntegral<QuadFormat>(value, Rounding.TowardZero);

    public static UInt128 RoundToEvenF128(UInt128 value) => SoftFloat.RoundToIntegral<QuadFormat>(value, Rounding.ToEven);

    public static UInt128 RoundAwayFromZeroF128(UInt128 value) => SoftFloat.RoundToIntegral<QuadFormat>(value, Rounding.AwayFromZero);

    /// <summary>The lesser of two numbers; the one that is a number where the other is not (<c>llvm.minnum</c>).</summary>
    public static UInt128 MinNumberF128(UInt128 left, UInt128 right) => SoftFloat.Compare<QuadFormat>(left, right) switch
    {
        SoftFloat.Unordered => SoftFloat.IsNaN<QuadFormat>(left) ? right : left,
        SoftFloat.Equal => left | right,                // of the two zeros, the negative one
        SoftFloat.Less => left,
        _ => right,
    };

    public static UInt128 MaxNumberF128(UInt128 left, UInt128 right) => SoftFloat.Compare<QuadFormat>(left, right) switch
    {
        SoftFloat.Unordered => SoftFloat.IsNaN<QuadFormat>(left) ? right : left,
        SoftFloat.Equal => left & right,                // of the two zeros, the one that is not negative
        SoftFloat.Greater => left,
        _ => right,
    };

    public static UInt128 MinimumF128(UInt128 left, UInt128 right) =>
        SoftFloat.Compare<QuadFormat>(left, right) == SoftFloat.Unordered ? BinaryFormat<QuadFormat>.NaN : MinNumberF128(left, right);

    public static UInt128 MaximumF128(UInt128 left, UInt128 right) =>
        SoftFloat.Compare<QuadFormat>(left, right) == SoftFloat.Unordered ? BinaryFormat<QuadFormat>.NaN : MaxNumberF128(left, right);

    public static UInt128 PowerF128(UInt128 value, int exponent)
    {
        bool isReciprocal = exponent < 0;
        UInt128 one = Int64ToF128(1), result = one;
        while (true)
        {
            if ((exponent & 1) != 0)
            {
                result = MultiplyF128(result, value);
            }

            exponent /= 2;
            if (exponent == 0)
            {
                break;
            }

            value = MultiplyF128(value, value);
        }

        return isReciprocal ? DivideF128(one, result) : result;
    }

    public static UInt128 ScaleF128(UInt128 value, int exponent) => SoftFloat.Scale<QuadFormat>(value, exponent);

    public static long SaturateF128(UInt128 value, int bits, int signed) =>
        SoftFloat.ToInt64<QuadFormat>(value, bits, signed != 0);

    public static UInt128 SaturateWideF128(UInt128 value, int bits, int signed) =>
        SoftFloat.ToInteger<QuadFormat>(value, bits, signed != 0);

    public static int IsClassF128(UInt128 value, int mask) => (SoftFloat.ClassOf<QuadFormat>(value) & mask) != 0 ? 1 : 0;

    public static UInt128 F64ToF128(double value) =>
        SoftFloat.Convert<DoubleFormat, QuadFormat>(BitConverter.DoubleToUInt64Bits(value));

    public static double F128ToF64(UInt128 value) =>
        BitConverter.UInt64BitsToDouble((ulong)SoftFloat.Convert<QuadFormat, DoubleFormat>(value));

    /// <summary>The nearest float to the number itself: by way of a double it would be rounded twice.</summary>
    public static float F128ToF32(UInt128 value) =>
        BitConverter.UInt32BitsToSingle((uint)SoftFloat.Convert<QuadFormat, SingleFormat>(value));

    public static UInt128 Int64ToF128(long value) => SoftFloat.FromInteger<QuadFormat>(value < 0, (ulong)(value < 0 ? -value : value));

    public static UInt128 UInt64ToF128(long value) => SoftFloat.FromInteger<QuadFormat>(false, (ulong)value);

    /// <summary>A signed integer of 128 bits without its sign.</summary>
    private static UInt128 MagnitudeOf(UInt128 value) => (Int128)value < 0 ? UInt128.Zero - value : value;

    public static UInt128 Int128ToF128(UInt128 value) => SoftFloat.FromInteger<QuadFormat>((Int128)value < 0, MagnitudeOf(value));

    public static UInt128 UInt128ToF128(UInt128 value) => SoftFloat.FromInteger<QuadFormat>(false, value);

    // To an integer the number is cut toward zero. One that the integer has no room for is the nearest it has, and
    // what is not a number is zero: C says nothing of either, and LLVM's saturating conversions say this.

    public static long F128ToInt64(UInt128 value) => SoftFloat.ToInt64<QuadFormat>(value, 64, isSigned: true);

    public static long F128ToUInt64(UInt128 value) => SoftFloat.ToInt64<QuadFormat>(value, 64, isSigned: false);

    public static UInt128 F128ToInt128(UInt128 value) => SoftFloat.ToInteger<QuadFormat>(value, 128, isSigned: true);

    public static UInt128 F128ToUInt128(UInt128 value) => SoftFloat.ToInteger<QuadFormat>(value, 128, isSigned: false);

    // ---- A float or a double and an integer of 128 bits: CIL converts neither ----

    public static double Int128ToF64(UInt128 value) =>
        BitConverter.UInt64BitsToDouble((ulong)SoftFloat.FromInteger<DoubleFormat>((Int128)value < 0, MagnitudeOf(value)));

    public static double UInt128ToF64(UInt128 value) =>
        BitConverter.UInt64BitsToDouble((ulong)SoftFloat.FromInteger<DoubleFormat>(false, value));

    public static float Int128ToF32(UInt128 value) =>
        BitConverter.UInt32BitsToSingle((uint)SoftFloat.FromInteger<SingleFormat>((Int128)value < 0, MagnitudeOf(value)));

    public static float UInt128ToF32(UInt128 value) =>
        BitConverter.UInt32BitsToSingle((uint)SoftFloat.FromInteger<SingleFormat>(false, value));

    public static UInt128 F64ToInt128(double value) =>
        SoftFloat.ToInteger<DoubleFormat>(BitConverter.DoubleToUInt64Bits(value), 128, isSigned: true);

    public static UInt128 F64ToUInt128(double value) =>
        SoftFloat.ToInteger<DoubleFormat>(BitConverter.DoubleToUInt64Bits(value), 128, isSigned: false);
}
