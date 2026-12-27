using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

/// <content>
/// One element of a vector read from memory, or written there. A processor of x64 takes the memory as an operand of the
/// instruction that puts an element into a vector, which is what the JIT makes of <c>WithElement</c> and
/// <c>GetElement</c>. One for Arm has instructions of their own, without which the element goes through a register for
/// scalars.
/// </content>
public static unsafe partial class Ops
{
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
            *(byte*)address = vector.GetElement(index);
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
            Unsafe.WriteUnaligned((void*)address, vector.GetElement(index));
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
            Unsafe.WriteUnaligned((void*)address, vector.GetElement(index));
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
            Unsafe.WriteUnaligned((void*)address, vector.GetElement(index));
        }
    }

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
