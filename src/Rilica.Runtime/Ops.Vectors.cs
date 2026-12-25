using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Rilica.Runtime;

/// <content>
/// The operations of vectors that no method of <c>System.Runtime.Intrinsics</c> does. The generated code keeps the
/// vectors in locals and passes their addresses; an element's kind is the compiler's number of it (0 to 3: an
/// unsigned integer of 8, 16, 32 and 64 bits; 4: a float; 5: a double), an operation is the compiler's number of
/// it, and a count is the number of elements the vector of the program has, which may be fewer than the local has.
/// </content>
public static unsafe partial class Ops
{
    private const int LaneSingle = 4, LaneDouble = 5;

    private static int LaneBits(int lane) => lane switch { 0 => 8, 1 => 16, 2 or LaneSingle => 32, _ => 64 };

    private static ulong ReadLane(nint vector, int lane, int index) => lane switch
    {
        0 => ((byte*)vector)[index],
        1 => ((ushort*)vector)[index],
        2 or LaneSingle => ((uint*)vector)[index],
        _ => ((ulong*)vector)[index],
    };

    private static void WriteLane(nint vector, int lane, int index, ulong value)
    {
        switch (lane)
        {
            case 0:
                ((byte*)vector)[index] = (byte)value;
                break;
            case 1:
                ((ushort*)vector)[index] = (ushort)value;
                break;
            case 2 or LaneSingle:
                ((uint*)vector)[index] = (uint)value;
                break;
            default:
                ((ulong*)vector)[index] = value;
                break;
        }
    }

    private static long SignExtend(ulong value, int bits) => (long)(value << (64 - bits)) >> (64 - bits);

    /// <summary>
    /// An operation of two vectors, element by element: the divisions and remainders of integers (0 to 3: unsigned
    /// and signed quotient, unsigned and signed remainder), the shifts by a count of each element's own (4 to 6:
    /// left, right, right with the sign; a count of all the bits or more shifts every bit out) and the remainder of
    /// floating point numbers (7).
    /// </summary>
    public static void VectorBinary(nint left, nint right, nint result, int operation, int lane, int count)
    {
        int bits = LaneBits(lane);
        for (int i = 0; i < count; i++)
        {
            ulong a = ReadLane(left, lane, i), b = ReadLane(right, lane, i);
            ulong value = operation switch
            {
                0 => a / b,
                1 => (ulong)(SignExtend(a, bits) / SignExtend(b, bits)),
                2 => a % b,
                3 => (ulong)(SignExtend(a, bits) % SignExtend(b, bits)),
                4 => b >= (ulong)bits ? 0 : a << (int)b,
                5 => b >= (ulong)bits ? 0 : a >> (int)b,
                6 => (ulong)(SignExtend(a, bits) >> (int)Math.Min(b, (ulong)bits - 1)),
                7 when lane == LaneSingle => BitConverter.SingleToUInt32Bits(
                    BitConverter.UInt32BitsToSingle((uint)a) % BitConverter.UInt32BitsToSingle((uint)b)),
                7 => BitConverter.DoubleToUInt64Bits(BitConverter.UInt64BitsToDouble(a) % BitConverter.UInt64BitsToDouble(b)),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };
            WriteLane(result, lane, i, value);
        }
    }

    /// <summary>
    /// An operation of one vector, element by element: the number of bits set (0), of zeros above the highest bit set
    /// (1) and below the lowest (2), the bytes in the opposite order (3), the bits in the opposite order (4), and the
    /// nearest whole number, the one further from zero of two that are as near (5).
    /// </summary>
    public static void VectorUnary(nint vector, nint result, int operation, int lane, int count)
    {
        int bits = LaneBits(lane);
        for (int i = 0; i < count; i++)
        {
            ulong a = ReadLane(vector, lane, i);
            ulong value;
            switch (operation)
            {
                case 0:
                    value = (ulong)BitOperations.PopCount(a);
                    break;
                case 1:
                    value = (ulong)(BitOperations.LeadingZeroCount(a) - (64 - bits));
                    break;
                case 2:
                    value = a == 0 ? (ulong)bits : (ulong)BitOperations.TrailingZeroCount(a);
                    break;
                case 3:
                    value = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(a) >> (64 - bits);
                    break;
                case 4:
                    value = 0;
                    for (int bit = 0; bit < bits; bit++)
                    {
                        value |= ((a >> bit) & 1) << (bits - 1 - bit);
                    }

                    break;
                case 5 when lane == LaneSingle:
                    value = BitConverter.SingleToUInt32Bits(MathF.Round(BitConverter.UInt32BitsToSingle((uint)a), MidpointRounding.AwayFromZero));
                    break;
                case 5:
                    value = BitConverter.DoubleToUInt64Bits(Math.Round(BitConverter.UInt64BitsToDouble(a), MidpointRounding.AwayFromZero));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }

            WriteLane(result, lane, i, value);
        }
    }

    /// <summary>
    /// The elements of a vector of integers as one: their sum (0), product (1), the bits all have (2), any has (3) or
    /// an odd number of them has (4), and the greatest and the least, as signed (5, 6) and as unsigned numbers (7, 8).
    /// The result has zeros above the element's width.
    /// </summary>
    public static long VectorReduce(nint vector, int operation, int lane, int count)
    {
        int bits = LaneBits(lane);
        ulong result = ReadLane(vector, lane, 0);
        for (int i = 1; i < count; i++)
        {
            ulong a = ReadLane(vector, lane, i);
            result = operation switch
            {
                0 => result + a,
                1 => result * a,
                2 => result & a,
                3 => result | a,
                4 => result ^ a,
                5 => SignExtend(a, bits) > SignExtend(result, bits) ? a : result,
                6 => SignExtend(a, bits) < SignExtend(result, bits) ? a : result,
                7 => Math.Max(result, a),
                8 => Math.Min(result, a),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };
        }

        return (long)(bits == 64 ? result : result & ((1UL << bits) - 1));
    }

    /// <summary>
    /// The elements of a vector of floating point numbers as one, taken in their order: their sum (0) and product
    /// (1), which begin with a number given, and the greatest (2) and the least (3), where what is not a number is
    /// passed over. A sum of floats is rounded to a float after every element.
    /// </summary>
    public static double VectorReduceFloat(nint vector, double start, int operation, int lane, int count)
    {
        if (lane == LaneSingle)
        {
            var elements = (float*)vector;
            float result = operation >= 2 ? elements[0] : (float)start;
            for (int i = operation >= 2 ? 1 : 0; i < count; i++)
            {
                result = operation switch
                {
                    0 => result + elements[i],
                    1 => result * elements[i],
                    2 => float.MaxNumber(result, elements[i]),
                    _ => float.MinNumber(result, elements[i]),
                };
            }

            return result;
        }
        else
        {
            var elements = (double*)vector;
            double result = operation >= 2 ? elements[0] : start;
            for (int i = operation >= 2 ? 1 : 0; i < count; i++)
            {
                result = operation switch
                {
                    0 => result + elements[i],
                    1 => result * elements[i],
                    2 => double.MaxNumber(result, elements[i]),
                    _ => double.MinNumber(result, elements[i]),
                };
            }

            return result;
        }
    }

    /// <summary>The integers of 64 bits of a vector as floats, each rounded once.</summary>
    public static void VectorInt64ToSingle(nint vector, nint result, int signed, int count)
    {
        for (int i = 0; i < count; i++)
        {
            ((float*)result)[i] = signed != 0 ? ((long*)vector)[i] : ((ulong*)vector)[i];
        }
    }

    /// <summary>The bits of a vector of 128 bits as an integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 VectorToInt128(Vector128<ulong> vector) => new(vector.GetElement(1), vector.GetElement(0));

    /// <summary>The bits of an integer of 128 bits as a vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> Int128ToVector(UInt128 value) => Vector128.Create((ulong)value, (ulong)(value >> 64));
}
