using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// What generated code calls for the operations that are no single instruction of CIL. The methods are small and
/// inlined into their callers; a pointer here is an address of the host (the memory's address already added).
/// </summary>
/// <remarks>
/// The names and signatures are the interface between the compiler and compiled assemblies: a method is added, never
/// changed, so that an assembly compiled earlier keeps running.
/// </remarks>
public static unsafe class Ops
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

    /// <summary>Loads an integer of 3, 5, 6 or 7 bytes, zero-extended.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long LoadBytes(nint address, int count)
    {
        ulong value = 0;
        Unsafe.CopyBlockUnaligned(&value, (void*)address, (uint)count);
        return (long)value;
    }

    /// <summary>Stores the low bytes of an integer: 3, 5, 6 or 7 of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreBytes(nint address, long value, int count) =>
        Unsafe.CopyBlockUnaligned((void*)address, &value, (uint)count);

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

    /// <summary>Reverses the low <paramref name="bits"/> bits of a value.</summary>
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
    public static long SubtractSaturateUnsigned(long left, long right) => (ulong)left > (ulong)right ? left - right : 0;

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

    // ---- Memory ----

    /// <summary>
    /// The longest run of bytes that a copy or a fill takes: what lies behind a guarded memory's addresses
    /// (<see cref="LinearMemory"/>). An address is inside those, so a run of at most this length ends in the guard
    /// at the latest, where it faults; a longer one could reach the host's own memory, and is a wild length.
    /// </summary>
    private const ulong LongestRun = 1UL << 32;

    private static Exception RunTooLong(long count) =>
        new TrapException($"a copy or a fill of {(ulong)count} bytes: more than any memory has behind an address");

    /// <summary>Copies bytes; the ranges may overlap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MemoryCopy(nint destination, nint source, long count)
    {
        if ((ulong)count > LongestRun)
        {
            throw RunTooLong(count);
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
    public static void LoadImage(nint image, long imageLength, LinearMemory memory)
    {
        byte* position = (byte*)image, end = position + imageLength;
        while (position < end)
        {
            long address = Unsafe.ReadUnaligned<long>(position);
            long length = Unsafe.ReadUnaligned<long>(position + 8);
            position += 16;
            if (address < 0 || length < 0 || address > memory.Size - length)
            {
                throw new TrapException($"the program's data at 0x{address:x} ({length} bytes) is outside the memory of 0x{memory.Size:x} bytes");
            }

            NativeMemory.Copy(position, (byte*)memory.Pointer + address, (nuint)length);
            position += length;
        }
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
        Interlocked.CompareExchange(ref *(int*)address, replacement, expected);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long AtomicCompareExchange64(nint address, long expected, long replacement) =>
        Interlocked.CompareExchange(ref *(long*)address, replacement, expected);

    /// <summary>
    /// An atomic read-modify-write of an operation or a width that has no method of its own: a loop of compare and
    /// exchange. <paramref name="operation"/> is the compiler's number of the operation, <paramref name="bytes"/> the
    /// width (1, 2, 4 or 8). The old value is returned zero-extended.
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
            long replacement = Apply(operation, current, value, bytes);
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
        4 => (uint)Interlocked.CompareExchange(ref *(int*)address, (int)replacement, (int)expected),
        _ => Interlocked.CompareExchange(ref *(long*)address, replacement, expected),
    };

    /// <summary>The numbers of <see cref="AtomicReadModifyWrite"/>'s operations.</summary>
    public const int RmwExchange = 0, RmwAdd = 1, RmwSubtract = 2, RmwAnd = 3, RmwNand = 4, RmwOr = 5, RmwXor = 6,
        RmwMax = 7, RmwMin = 8, RmwUnsignedMax = 9, RmwUnsignedMin = 10;

    private static long Apply(int operation, long current, long value, int bytes)
    {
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

    public static UInt128 Divide128(UInt128 left, UInt128 right) => left / right;

    public static UInt128 Remainder128(UInt128 left, UInt128 right) => left % right;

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

    public static float CopySignF32(float magnitude, float sign) => MathF.CopySign(magnitude, sign);

    public static double CopySignF64(double magnitude, double sign) => Math.CopySign(magnitude, sign);

    public static float MinNumberF32(float left, float right) => float.MinNumber(left, right);

    public static double MinNumberF64(double left, double right) => double.MinNumber(left, right);

    public static float MaxNumberF32(float left, float right) => float.MaxNumber(left, right);

    public static double MaxNumberF64(double left, double right) => double.MaxNumber(left, right);
}
