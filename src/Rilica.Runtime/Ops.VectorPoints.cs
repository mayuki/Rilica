using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Rilica.Runtime;

/// <content>
/// Points of three or four elements that are read into a vector for each element of a point, or written from such: the
/// colours of an image. A processor of Arm64 has one instruction for it (<c>ld3</c>, <c>st3</c>, <c>ld4</c>, <c>st4</c>),
/// others put the elements in their places by a few steps, which are as many as there have to be with x64's.
/// </content>
/// <remarks>
/// All are vectors of bytes, whatever the elements are, and a size says how many bytes an element has: 1, 2 or 4. With
/// <c>isHalf</c> each vector has 64 bits, which are the lower half of what is given or made; nothing is said of the upper.
/// Both are constants, so that the JIT leaves nothing of the choices between them.
/// </remarks>
public static unsafe partial class Ops
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorLoadPoints(
        nint address, out Vector128<byte> second, out Vector128<byte> third, [ConstantExpected] int size, [ConstantExpected] bool isHalf)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            switch (size)
            {
                case 1 when isHalf:
                {
                    var (one, two, three) = AdvSimd.Load3xVector64AndUnzip((byte*)address);
                    (second, third) = (two.ToVector128Unsafe(), three.ToVector128Unsafe());
                    return one.ToVector128Unsafe();
                }

                case 1:
                {
                    var (one, two, three) = AdvSimd.Arm64.Load3xVector128AndUnzip((byte*)address);
                    (second, third) = (two, three);
                    return one;
                }

                case 2 when isHalf:
                {
                    var (one, two, three) = AdvSimd.Load3xVector64AndUnzip((ushort*)address);
                    (second, third) = (two.ToVector128Unsafe().AsByte(), three.ToVector128Unsafe().AsByte());
                    return one.ToVector128Unsafe().AsByte();
                }

                case 2:
                {
                    var (one, two, three) = AdvSimd.Arm64.Load3xVector128AndUnzip((ushort*)address);
                    (second, third) = (two.AsByte(), three.AsByte());
                    return one.AsByte();
                }

                default:
                {
                    if (isHalf)
                    {
                        var (low, middle, high) = AdvSimd.Load3xVector64AndUnzip((uint*)address);
                        (second, third) = (middle.ToVector128Unsafe().AsByte(), high.ToVector128Unsafe().AsByte());
                        return low.ToVector128Unsafe().AsByte();
                    }

                    var (one, two, three) = AdvSimd.Arm64.Load3xVector128AndUnzip((uint*)address);
                    (second, third) = (two.AsByte(), three.AsByte());
                    return one.AsByte();
                }
            }
        }

        // The places of an element of the points are others in each of the vectors: they are chosen by place and permuted once
        Vector128<byte> a = Vector128.Load((byte*)address), b, c;
        Vector128<byte> firsts = EachThird(size, 0), seconds = EachThird(size, 1), thirds = EachThird(size, 2);
        if (isHalf)
        {
            b = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>((byte*)address + 16)).AsByte();
            c = b;
            second = Vector128.ConditionalSelect(seconds, a, b);
            third = Vector128.ConditionalSelect(thirds, a, b);
            a = Vector128.ConditionalSelect(firsts, a, b);
        }
        else
        {
            b = Vector128.Load((byte*)address + 16);
            c = Vector128.Load((byte*)address + 32);

            // (sixteen bytes are one place more of the three, or two with two bytes each)
            second = Vector128.ConditionalSelect(seconds, a, Vector128.ConditionalSelect(size == 2 ? thirds : firsts, b, c));
            third = Vector128.ConditionalSelect(thirds, a, Vector128.ConditionalSelect(size == 2 ? firsts : seconds, b, c));
            a = Vector128.ConditionalSelect(firsts, a, Vector128.ConditionalSelect(size == 2 ? seconds : thirds, b, c));
        }

        switch (size)
        {
            case 1:
                second = Vector128.Shuffle(second, Vector128.Create((byte)1, 4, 7, 10, 13, 0, 3, 6, 9, 12, 15, 2, 5, 8, 11, 14));
                third = Vector128.Shuffle(third, Vector128.Create((byte)2, 5, 8, 11, 14, 1, 4, 7, 10, 13, 0, 3, 6, 9, 12, 15));
                return Vector128.Shuffle(a, Vector128.Create((byte)0, 3, 6, 9, 12, 15, 2, 5, 8, 11, 14, 1, 4, 7, 10, 13));

            case 2:
                second = Vector128.Shuffle(second, Vector128.Create((byte)2, 3, 8, 9, 14, 15, 4, 5, 10, 11, 0, 1, 6, 7, 12, 13));
                third = Vector128.Shuffle(third, Vector128.Create((byte)4, 5, 10, 11, 0, 1, 6, 7, 12, 13, 2, 3, 8, 9, 14, 15));
                return Vector128.Shuffle(a, Vector128.Create((byte)0, 1, 6, 7, 12, 13, 2, 3, 8, 9, 14, 15, 4, 5, 10, 11));

            default:
                second = Vector128.Shuffle(second.AsUInt32(), Vector128.Create(1u, 0, 3, 2)).AsByte();
                third = Vector128.Shuffle(third.AsUInt32(), Vector128.Create(2u, 1, 0, 3)).AsByte();
                return Vector128.Shuffle(a.AsUInt32(), Vector128.Create(0u, 3, 2, 1)).AsByte();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> VectorLoadPoints(
        nint address,
        out Vector128<byte> second,
        out Vector128<byte> third,
        out Vector128<byte> fourth,
        [ConstantExpected] int size,
        [ConstantExpected] bool isHalf)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            switch (size)
            {
                case 1 when isHalf:
                {
                    var (one, two, three, four) = AdvSimd.Load4xVector64AndUnzip((byte*)address);
                    (second, third, fourth) = (two.ToVector128Unsafe(), three.ToVector128Unsafe(), four.ToVector128Unsafe());
                    return one.ToVector128Unsafe();
                }

                case 1:
                {
                    var (one, two, three, four) = AdvSimd.Arm64.Load4xVector128AndUnzip((byte*)address);
                    (second, third, fourth) = (two, three, four);
                    return one;
                }

                case 2 when isHalf:
                {
                    var (one, two, three, four) = AdvSimd.Load4xVector64AndUnzip((ushort*)address);
                    (second, third, fourth) = (two.ToVector128Unsafe().AsByte(), three.ToVector128Unsafe().AsByte(), four.ToVector128Unsafe().AsByte());
                    return one.ToVector128Unsafe().AsByte();
                }

                case 2:
                {
                    var (one, two, three, four) = AdvSimd.Arm64.Load4xVector128AndUnzip((ushort*)address);
                    (second, third, fourth) = (two.AsByte(), three.AsByte(), four.AsByte());
                    return one.AsByte();
                }

                default:
                {
                    if (isHalf)
                    {
                        var (first, next, other, last) = AdvSimd.Load4xVector64AndUnzip((uint*)address);
                        (second, third, fourth) = (next.ToVector128Unsafe().AsByte(), other.ToVector128Unsafe().AsByte(), last.ToVector128Unsafe().AsByte());
                        return first.ToVector128Unsafe().AsByte();
                    }

                    var (one, two, three, four) = AdvSimd.Arm64.Load4xVector128AndUnzip((uint*)address);
                    (second, third, fourth) = (two.AsByte(), three.AsByte(), four.AsByte());
                    return one.AsByte();
                }
            }
        }

        // Those of one element of a point next to each other in each vector, and then those as numbers of 32 bits and of 64
        Vector128<byte> a = InFours(Vector128.Load((byte*)address), size), b = InFours(Vector128.Load((byte*)address + 16), size);
        Vector128<uint> low = VectorZipLow(a.AsUInt32(), b.AsUInt32()), high = VectorZipHigh(a.AsUInt32(), b.AsUInt32()), nextLow = low, nextHigh = high;
        if (isHalf)
        {
            second = VectorZipHigh(low.AsUInt64(), low.AsUInt64()).AsByte();
            third = high.AsByte();
            fourth = VectorZipHigh(high.AsUInt64(), high.AsUInt64()).AsByte();
            return low.AsByte();
        }

        Vector128<byte> c = InFours(Vector128.Load((byte*)address + 32), size), d = InFours(Vector128.Load((byte*)address + 48), size);
        (nextLow, nextHigh) = (VectorZipLow(c.AsUInt32(), d.AsUInt32()), VectorZipHigh(c.AsUInt32(), d.AsUInt32()));
        second = VectorZipHigh(low.AsUInt64(), nextLow.AsUInt64()).AsByte();
        third = VectorZipLow(high.AsUInt64(), nextHigh.AsUInt64()).AsByte();
        fourth = VectorZipHigh(high.AsUInt64(), nextHigh.AsUInt64()).AsByte();
        return VectorZipLow(low.AsUInt64(), nextLow.AsUInt64()).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStorePoints(
        nint address, Vector128<byte> first, Vector128<byte> second, Vector128<byte> third, [ConstantExpected] int size, [ConstantExpected] bool isHalf)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            switch (size)
            {
                case 1 when isHalf:
                    AdvSimd.StoreVectorAndZip((byte*)address, (first.GetLower(), second.GetLower(), third.GetLower()));
                    break;
                case 1:
                    AdvSimd.Arm64.StoreVectorAndZip((byte*)address, (first, second, third));
                    break;
                case 2 when isHalf:
                    AdvSimd.StoreVectorAndZip((ushort*)address, (first.AsUInt16().GetLower(), second.AsUInt16().GetLower(), third.AsUInt16().GetLower()));
                    break;
                case 2:
                    AdvSimd.Arm64.StoreVectorAndZip((ushort*)address, (first.AsUInt16(), second.AsUInt16(), third.AsUInt16()));
                    break;
                default:
                    if (isHalf)
                    {
                        AdvSimd.StoreVectorAndZip((uint*)address, (first.AsUInt32().GetLower(), second.AsUInt32().GetLower(), third.AsUInt32().GetLower()));
                    }
                    else
                    {
                        AdvSimd.Arm64.StoreVectorAndZip((uint*)address, (first.AsUInt32(), second.AsUInt32(), third.AsUInt32()));
                    }

                    break;
            }

            return;
        }

        // An element is at the same place of a vector for all of those to be made, so one permutation is enough
        switch (size)
        {
            case 1:
                first = Vector128.Shuffle(first, Vector128.Create((byte)0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10, 5));
                second = Vector128.Shuffle(second, Vector128.Create((byte)5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10));
                third = Vector128.Shuffle(third, Vector128.Create((byte)10, 5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15));
                break;
            case 2:
                first = Vector128.Shuffle(first, Vector128.Create((byte)0, 1, 6, 7, 12, 13, 2, 3, 8, 9, 14, 15, 4, 5, 10, 11));
                second = Vector128.Shuffle(second, Vector128.Create((byte)10, 11, 0, 1, 6, 7, 12, 13, 2, 3, 8, 9, 14, 15, 4, 5));
                third = Vector128.Shuffle(third, Vector128.Create((byte)4, 5, 10, 11, 0, 1, 6, 7, 12, 13, 2, 3, 8, 9, 14, 15));
                break;
            default:
                first = Vector128.Shuffle(first.AsUInt32(), Vector128.Create(0u, 3, 2, 1)).AsByte();
                second = Vector128.Shuffle(second.AsUInt32(), Vector128.Create(1u, 0, 3, 2)).AsByte();
                third = Vector128.Shuffle(third.AsUInt32(), Vector128.Create(2u, 1, 0, 3)).AsByte();
                break;
        }

        Vector128<byte> firsts = EachThird(size, 0), seconds = EachThird(size, 1), thirds = EachThird(size, 2);
        Vector128.ConditionalSelect(firsts, first, Vector128.ConditionalSelect(seconds, second, third)).Store((byte*)address);
        var next = size == 2
            ? Vector128.ConditionalSelect(seconds, first, Vector128.ConditionalSelect(thirds, second, third))
            : Vector128.ConditionalSelect(thirds, first, Vector128.ConditionalSelect(firsts, second, third));
        if (isHalf)
        {
            Unsafe.WriteUnaligned((byte*)address + 16, next.AsUInt64().ToScalar());
            return;
        }

        next.Store((byte*)address + 16);
        (size == 2
            ? Vector128.ConditionalSelect(thirds, first, Vector128.ConditionalSelect(firsts, second, third))
            : Vector128.ConditionalSelect(seconds, first, Vector128.ConditionalSelect(thirds, second, third))).Store((byte*)address + 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStorePoints(
        nint address,
        Vector128<byte> first,
        Vector128<byte> second,
        Vector128<byte> third,
        Vector128<byte> fourth,
        [ConstantExpected] int size,
        [ConstantExpected] bool isHalf)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            switch (size)
            {
                case 1 when isHalf:
                    AdvSimd.StoreVectorAndZip((byte*)address, (first.GetLower(), second.GetLower(), third.GetLower(), fourth.GetLower()));
                    break;
                case 1:
                    AdvSimd.Arm64.StoreVectorAndZip((byte*)address, (first, second, third, fourth));
                    break;
                case 2 when isHalf:
                    AdvSimd.StoreVectorAndZip(
                        (ushort*)address, (first.AsUInt16().GetLower(), second.AsUInt16().GetLower(), third.AsUInt16().GetLower(), fourth.AsUInt16().GetLower()));
                    break;
                case 2:
                    AdvSimd.Arm64.StoreVectorAndZip((ushort*)address, (first.AsUInt16(), second.AsUInt16(), third.AsUInt16(), fourth.AsUInt16()));
                    break;
                default:
                    if (isHalf)
                    {
                        AdvSimd.StoreVectorAndZip(
                            (uint*)address, (first.AsUInt32().GetLower(), second.AsUInt32().GetLower(), third.AsUInt32().GetLower(), fourth.AsUInt32().GetLower()));
                    }
                    else
                    {
                        AdvSimd.Arm64.StoreVectorAndZip((uint*)address, (first.AsUInt32(), second.AsUInt32(), third.AsUInt32(), fourth.AsUInt32()));
                    }

                    break;
            }

            return;
        }

        Vector128<byte> low = InTurns(first, second, size, isUpper: false), otherLow = InTurns(third, fourth, size, isUpper: false);
        InTurns(low, otherLow, 2 * size, isUpper: false).Store((byte*)address);
        InTurns(low, otherLow, 2 * size, isUpper: true).Store((byte*)address + 16);
        if (!isHalf)
        {
            Vector128<byte> high = InTurns(first, second, size, isUpper: true), otherHigh = InTurns(third, fourth, size, isUpper: true);
            InTurns(high, otherHigh, 2 * size, isUpper: false).Store((byte*)address + 32);
            InTurns(high, otherHigh, 2 * size, isUpper: true).Store((byte*)address + 48);
        }
    }

    /// <summary>One point of three elements, from the same place of three vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStorePoint(
        nint address, Vector128<byte> first, Vector128<byte> second, Vector128<byte> third, [ConstantExpected(Max = (byte)15)] byte index)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            AdvSimd.Arm64.StoreSelectedScalar((byte*)address, (first, second, third), index);
        }
        else
        {
            VectorStoreElement(address, first, index);
            VectorStoreElement(address + sizeof(byte), second, index);
            VectorStoreElement(address + (2 * sizeof(byte)), third, index);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStorePoint(
        nint address, Vector128<ushort> first, Vector128<ushort> second, Vector128<ushort> third, [ConstantExpected(Max = (byte)7)] byte index)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            AdvSimd.Arm64.StoreSelectedScalar((ushort*)address, (first, second, third), index);
        }
        else
        {
            VectorStoreElement(address, first, index);
            VectorStoreElement(address + sizeof(ushort), second, index);
            VectorStoreElement(address + (2 * sizeof(ushort)), third, index);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void VectorStorePoint(
        nint address, Vector128<uint> first, Vector128<uint> second, Vector128<uint> third, [ConstantExpected(Max = (byte)3)] byte index)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            AdvSimd.Arm64.StoreSelectedScalar((uint*)address, (first, second, third), index);
        }
        else
        {
            VectorStoreElement(address, first, index);
            VectorStoreElement(address + sizeof(uint), second, index);
            VectorStoreElement(address + (2 * sizeof(uint)), third, index);
        }
    }

    /// <summary>All ones for each third element of so many bytes, from one of the first three on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> EachThird(int size, int from) => (size, from) switch
    {
        (1, 0) => Vector128.Create((byte)255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255),
        (1, 1) => Vector128.Create((byte)0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0),
        (1, _) => Vector128.Create((byte)0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0),
        (2, 0) => Vector128.Create((ushort)0xFFFF, 0, 0, 0xFFFF, 0, 0, 0xFFFF, 0).AsByte(),
        (2, 1) => Vector128.Create((ushort)0, 0xFFFF, 0, 0, 0xFFFF, 0, 0, 0xFFFF).AsByte(),
        (2, _) => Vector128.Create((ushort)0, 0, 0xFFFF, 0, 0, 0xFFFF, 0, 0).AsByte(),
        (_, 0) => Vector128.Create(~0u, 0, 0, ~0u).AsByte(),
        (_, 1) => Vector128.Create(0u, ~0u, 0, 0).AsByte(),
        _ => Vector128.Create(0u, 0, ~0u, 0).AsByte(),
    };

    /// <summary>The elements of so many bytes, each fourth one next to each other.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> InFours(Vector128<byte> points, int size) => size switch
    {
        1 => Vector128.Shuffle(points, Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15)),
        2 => Vector128.Shuffle(points, Vector128.Create((byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15)),
        _ => points,
    };

    /// <summary>Elements of so many bytes of one vector and of another in turns, those of the lower halves or of the upper.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> InTurns(Vector128<byte> first, Vector128<byte> second, int size, bool isUpper) => size switch
    {
        1 => isUpper ? VectorZipHigh(first, second) : VectorZipLow(first, second),
        2 => (isUpper ? VectorZipHigh(first.AsUInt16(), second.AsUInt16()) : VectorZipLow(first.AsUInt16(), second.AsUInt16())).AsByte(),
        4 => (isUpper ? VectorZipHigh(first.AsUInt32(), second.AsUInt32()) : VectorZipLow(first.AsUInt32(), second.AsUInt32())).AsByte(),
        _ => (isUpper ? VectorZipHigh(first.AsUInt64(), second.AsUInt64()) : VectorZipLow(first.AsUInt64(), second.AsUInt64())).AsByte(),
    };
}
