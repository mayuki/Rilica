using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Rilica.Runtime;

/// <content>
/// Floating point numbers of 16 bits (<c>half</c>, which C calls <c>_Float16</c> and <c>__fp16</c>). CIL has none, so that one
/// is its bits, as an integer whose bits above them are any. All that is done here is to make floats of them and back: what is
/// computed of such numbers is computed of floats and rounded (<c>Rilica.Compiler.FunctionLowering</c>). What is not a number
/// keeps its sign and its first digits, and becomes a quiet one, as AArch64's <c>fcvt</c> has it.
/// </content>
/// <remarks>
/// The vectors have a number in the lower 16 bits of each element of 32. The processors have instructions for these
/// conversions, and .NET has no methods for those (its own <see cref="Half"/> does without them, too).
/// </remarks>
public static unsafe partial class Ops
{
    // The bits of a half where a float has its own: its digits, and its exponent, which is counted from another number
    private const int HalfDigits = 13, HalfBias = (127 - 15) << 23, HalfInfinity = 0x7C00 << HalfDigits, LeastHalf = 0x0400 << HalfDigits;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float HalfToSingle(int value) => (float)BitConverter.UInt16BitsToHalf((ushort)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SingleToHalf(float value) => BitConverter.HalfToUInt16Bits((Half)value);

    /// <summary>The nearest half to the number itself: by way of a float it would be rounded twice.</summary>
    public static int DoubleToHalf(double value) => BitConverter.HalfToUInt16Bits((Half)value);

    public static int F128ToHalf(UInt128 value) => (int)(uint)SoftFloat.Convert(value, BinaryFormat.Quad, BinaryFormat.Half);

    public static int IsClassF16(int value, int mask) => (SoftFloat.ClassOf((ushort)value, BinaryFormat.Half) & mask) != 0 ? 1 : 0;

    // ---- Several at once ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> HalvesToSingles(Vector128<uint> value)
    {
        var size = ((value & Vector128.Create(0x7FFFu)) << HalfDigits).AsInt32();

        // A number with fewer digits than the others is what is left of 2^-14 with those digits without it
        var least = Vector128.Create(LeastHalf + HalfBias);
        var small = ((size + least).AsSingle() - least.AsSingle()).AsInt32();

        // The greatest exponent is that of what is infinite and of what is no number, of which the first digit says that it is quiet
        var isNoNumber = Vector128.GreaterThan(size, Vector128.Create(HalfInfinity)) & Vector128.Create(1 << 22);
        var others = size + Vector128.Create(HalfBias) + (Vector128.GreaterThan(size, Vector128.Create(HalfInfinity - 1)) & Vector128.Create(HalfBias));
        var made = Vector128.ConditionalSelect(Vector128.LessThan(size, Vector128.Create(LeastHalf)), small, others | isNoNumber);
        return (made.AsUInt32() | ((value & Vector128.Create(0x8000u)) << 16)).AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> HalvesToSingles(Vector256<uint> value)
    {
        if (!Vector256.IsHardwareAccelerated)
        {
            return Vector256.Create(HalvesToSingles(value.GetLower()), HalvesToSingles(value.GetUpper()));
        }

        var size = ((value & Vector256.Create(0x7FFFu)) << HalfDigits).AsInt32();
        var least = Vector256.Create(LeastHalf + HalfBias);
        var small = ((size + least).AsSingle() - least.AsSingle()).AsInt32();
        var isNoNumber = Vector256.GreaterThan(size, Vector256.Create(HalfInfinity)) & Vector256.Create(1 << 22);
        var others = size + Vector256.Create(HalfBias) + (Vector256.GreaterThan(size, Vector256.Create(HalfInfinity - 1)) & Vector256.Create(HalfBias));
        var made = Vector256.ConditionalSelect(Vector256.LessThan(size, Vector256.Create(LeastHalf)), small, others | isNoNumber);
        return (made.AsUInt32() | ((value & Vector256.Create(0x8000u)) << 16)).AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> HalvesToSingles(Vector512<uint> value)
    {
        if (!Vector512.IsHardwareAccelerated)
        {
            return Vector512.Create(HalvesToSingles(value.GetLower()), HalvesToSingles(value.GetUpper()));
        }

        var size = ((value & Vector512.Create(0x7FFFu)) << HalfDigits).AsInt32();
        var least = Vector512.Create(LeastHalf + HalfBias);
        var small = ((size + least).AsSingle() - least.AsSingle()).AsInt32();
        var isNoNumber = Vector512.GreaterThan(size, Vector512.Create(HalfInfinity)) & Vector512.Create(1 << 22);
        var others = size + Vector512.Create(HalfBias) + (Vector512.GreaterThan(size, Vector512.Create(HalfInfinity - 1)) & Vector512.Create(HalfBias));
        var made = Vector512.ConditionalSelect(Vector512.LessThan(size, Vector512.Create(LeastHalf)), small, others | isNoNumber);
        return (made.AsUInt32() | ((value & Vector512.Create(0x8000u)) << 16)).AsSingle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> SinglesToHalves(Vector128<float> value)
    {
        var size = value.AsInt32() & Vector128.Create(int.MaxValue);

        // Beside a half of 1 a float has as many digits as the least halves, and the sum is rounded to them
        var half = Vector128.Create(0.5f);
        var small = (size.AsSingle() + half).AsInt32() - half.AsInt32();

        // Of the others the digits that are cut off are rounded by adding just less than their half, and one more where the last
        // digit that is kept is odd. (A carry is one of the exponent, up to that of an infinite number)
        var isOdd = (size >> HalfDigits) & Vector128<int>.One;
        var others = (size + isOdd + Vector128.Create((1 << (HalfDigits - 1)) - 1 - HalfBias)) >> HalfDigits;
        var made = Vector128.ConditionalSelect(Vector128.LessThan(size, Vector128.Create(LeastHalf + HalfBias)), small, others);

        // From 2^16 on all are infinite, but for what is no number
        var digits = ((size >> HalfDigits) & Vector128.Create(0x3FF)) | Vector128.Create(0x200);
        var most = Vector128.Create(0x7C00) | (digits & Vector128.GreaterThan(size, Vector128.Create(0x7F800000)));
        made = Vector128.ConditionalSelect(Vector128.LessThan(size, Vector128.Create((127 + 16) << 23)), made, most);
        return made.AsUInt32() | ((value.AsUInt32() >> 16) & Vector128.Create(0x8000u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<uint> SinglesToHalves(Vector256<float> value)
    {
        if (!Vector256.IsHardwareAccelerated)
        {
            return Vector256.Create(SinglesToHalves(value.GetLower()), SinglesToHalves(value.GetUpper()));
        }

        var size = value.AsInt32() & Vector256.Create(int.MaxValue);
        var half = Vector256.Create(0.5f);
        var small = (size.AsSingle() + half).AsInt32() - half.AsInt32();
        var isOdd = (size >> HalfDigits) & Vector256<int>.One;
        var others = (size + isOdd + Vector256.Create((1 << (HalfDigits - 1)) - 1 - HalfBias)) >> HalfDigits;
        var made = Vector256.ConditionalSelect(Vector256.LessThan(size, Vector256.Create(LeastHalf + HalfBias)), small, others);
        var digits = ((size >> HalfDigits) & Vector256.Create(0x3FF)) | Vector256.Create(0x200);
        var most = Vector256.Create(0x7C00) | (digits & Vector256.GreaterThan(size, Vector256.Create(0x7F800000)));
        made = Vector256.ConditionalSelect(Vector256.LessThan(size, Vector256.Create((127 + 16) << 23)), made, most);
        return made.AsUInt32() | ((value.AsUInt32() >> 16) & Vector256.Create(0x8000u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> SinglesToHalves(Vector512<float> value)
    {
        if (!Vector512.IsHardwareAccelerated)
        {
            return Vector512.Create(SinglesToHalves(value.GetLower()), SinglesToHalves(value.GetUpper()));
        }

        var size = value.AsInt32() & Vector512.Create(int.MaxValue);
        var half = Vector512.Create(0.5f);
        var small = (size.AsSingle() + half).AsInt32() - half.AsInt32();
        var isOdd = (size >> HalfDigits) & Vector512<int>.One;
        var others = (size + isOdd + Vector512.Create((1 << (HalfDigits - 1)) - 1 - HalfBias)) >> HalfDigits;
        var made = Vector512.ConditionalSelect(Vector512.LessThan(size, Vector512.Create(LeastHalf + HalfBias)), small, others);
        var digits = ((size >> HalfDigits) & Vector512.Create(0x3FF)) | Vector512.Create(0x200);
        var most = Vector512.Create(0x7C00) | (digits & Vector512.GreaterThan(size, Vector512.Create(0x7F800000)));
        made = Vector512.ConditionalSelect(Vector512.LessThan(size, Vector512.Create((127 + 16) << 23)), made, most);
        return made.AsUInt32() | ((value.AsUInt32() >> 16) & Vector512.Create(0x8000u));
    }
}
