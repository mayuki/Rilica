using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <content>
/// One element of a vector read from memory, or written there. A processor of x64 takes the memory as an operand of the
/// instruction that puts an element into a vector, which is what the JIT makes of <c>WithElement</c> and
/// <c>GetElement</c>. One for Arm has instructions of their own, without which the element goes through a register for
/// scalars.
/// </content>
public static unsafe partial class Ops
{
    // ---- The first element, of a vector whose others are not defined. On Arm64 it goes to all of them: an instruction that sets one element (`ins`, which is what
    // the JIT makes of CreateScalarUnsafe) leaves the others, and so waits for what the register had before ----

    /// <summary>A number of up to 32 bits as the first element, of which only as many bits are taken as an element has.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<T> VectorOfFirst<T>(int value) where T : unmanaged =>
        (AdvSimd.IsSupported ? AdvSimd.DuplicateToVector128(value) : Vector128.CreateScalarUnsafe(value)).As<int, T>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorLoadFirst8(nint address) =>
        AdvSimd.IsSupported ? AdvSimd.LoadAndReplicateToVector128((byte*)address).AsUInt32() : Vector128.CreateScalarUnsafe((uint)*(byte*)address);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorLoadFirst16(nint address) =>
        AdvSimd.IsSupported ? AdvSimd.LoadAndReplicateToVector128((ushort*)address).AsUInt32() : Vector128.CreateScalarUnsafe((uint)Unsafe.ReadUnaligned<ushort>((void*)address));

    // ---- One of several ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorLoadElement(Vector128<byte> vector, nint address, [ConstantExpected(Max = (byte)15)] byte index) =>
        AdvSimd.IsSupported ? AdvSimd.LoadAndInsertScalar(vector, index, (byte*)address) : vector.WithElement(index, *(byte*)address);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> VectorLoadElement(Vector128<ushort> vector, nint address, [ConstantExpected(Max = (byte)7)] byte index) =>
        AdvSimd.IsSupported ? AdvSimd.LoadAndInsertScalar(vector, index, (ushort*)address) : vector.WithElement(index, Unsafe.ReadUnaligned<ushort>((void*)address));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> VectorLoadElement(Vector128<uint> vector, nint address, [ConstantExpected(Max = (byte)3)] byte index) =>
        AdvSimd.IsSupported ? AdvSimd.LoadAndInsertScalar(vector, index, (uint*)address) : vector.WithElement(index, Unsafe.ReadUnaligned<uint>((void*)address));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> VectorLoadElement(Vector128<ulong> vector, nint address, [ConstantExpected(Max = (byte)1)] byte index) =>
        AdvSimd.IsSupported ? AdvSimd.LoadAndInsertScalar(vector, index, (ulong*)address) : vector.WithElement(index, Unsafe.ReadUnaligned<ulong>((void*)address));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStoreElement(nint address, Vector128<byte> vector, [ConstantExpected(Max = (byte)15)] byte index)
    {
        if (AdvSimd.IsSupported)
        {
            AdvSimd.StoreSelectedScalar((byte*)address, vector, index);
        }
        else
        {
            *(byte*)address = Sse41.IsSupported ? Sse41.Extract(vector, index) : index == 0 ? VectorFirst(vector) : vector.GetElement(index);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStoreElement(nint address, Vector128<ushort> vector, [ConstantExpected(Max = (byte)7)] byte index)
    {
        if (AdvSimd.IsSupported)
        {
            AdvSimd.StoreSelectedScalar((ushort*)address, vector, index);
        }
        else
        {
            Unsafe.WriteUnaligned((void*)address, Sse2.IsSupported ? Sse2.Extract(vector, index) : vector.GetElement(index));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStoreElement(nint address, Vector128<uint> vector, [ConstantExpected(Max = (byte)3)] byte index)
    {
        if (AdvSimd.IsSupported)
        {
            AdvSimd.StoreSelectedScalar((uint*)address, vector, index);
        }
        else
        {
            Unsafe.WriteUnaligned((void*)address, index == 0 ? VectorFirst(vector) : vector.GetElement(index));
        }
    }

    /// <summary>The first is the lower half of the vector, which is stored as one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStoreElement(nint address, Vector128<ulong> vector, [ConstantExpected(Max = (byte)1)] byte index)
    {
        if (AdvSimd.IsSupported && index == 0)
        {
            AdvSimd.Store((ulong*)address, vector.GetLower());
        }
        else if (AdvSimd.IsSupported)
        {
            AdvSimd.StoreSelectedScalar((ulong*)address, vector, index);
        }
        else
        {
            Unsafe.WriteUnaligned((void*)address, index == 0 ? VectorFirst(vector) : vector.GetElement(index));
        }
    }

    // The first element, which is what is in a register of floating point as well. (The JIT of .NET 10 moves the bits of one that
    // CreateScalarUnsafe made a vector of by the instruction for integers, "mov rax, xmm0", if ToScalar or GetElement asks for
    // them: it takes the vector, of which there is no instruction, for one in memory. .NET 11 does not. What is asked for by an
    // instruction of x64 is not taken together with the vector, and is the same instruction as theirs. Its code is
    // genBaseIntrinsic of hwintrinsiccodegenxarch.cpp and IsContainableHWIntrinsicOp of lowerxarch.cpp.)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte VectorFirst(Vector128<byte> vector) => Sse2.IsSupported ? (byte)Sse2.ConvertToInt32(vector.AsInt32()) : vector.ToScalar();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static sbyte VectorFirst(Vector128<sbyte> vector) => Sse2.IsSupported ? (sbyte)Sse2.ConvertToInt32(vector.AsInt32()) : vector.ToScalar();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort VectorFirst(Vector128<ushort> vector) => Sse2.IsSupported ? (ushort)Sse2.ConvertToInt32(vector.AsInt32()) : vector.ToScalar();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short VectorFirst(Vector128<short> vector) => Sse2.IsSupported ? (short)Sse2.ConvertToInt32(vector.AsInt32()) : vector.ToScalar();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint VectorFirst(Vector128<uint> vector) => Sse2.IsSupported ? Sse2.ConvertToUInt32(vector) : vector.ToScalar();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong VectorFirst(Vector128<ulong> vector) => Sse2.X64.IsSupported ? Sse2.X64.ConvertToUInt64(vector) : vector.ToScalar();

    /// <summary>
    /// An element by an index that is not a constant, and is one of the vector's: read from memory, as <c>GetElement</c> does,
    /// which is <c>ToScalar</c> where the JIT finds the index to be 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T VectorElement<T>(Vector128<T> vector, int index)
        where T : unmanaged => Unsafe.Add(ref Unsafe.As<Vector128<T>, T>(ref vector), index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T VectorElement<T>(Vector256<T> vector, int index)
        where T : unmanaged => Unsafe.Add(ref Unsafe.As<Vector256<T>, T>(ref vector), index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T VectorElement<T>(Vector512<T> vector, int index)
        where T : unmanaged => Unsafe.Add(ref Unsafe.As<Vector512<T>, T>(ref vector), index);

    /// <summary>Stores the lower halves of two vectors one after the other, by one instruction: what reads both after it has not to wait for two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStoreHalves(nint address, Vector128<ulong> first, Vector128<ulong> second)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            AdvSimd.Arm64.StorePair((ulong*)address, first.GetLower(), second.GetLower());
        }
        else
        {
            VectorZipLow(first, second).Store((ulong*)address);
        }
    }
}
