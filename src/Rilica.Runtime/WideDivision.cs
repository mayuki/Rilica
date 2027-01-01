using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <summary>Divisions of 128 bits by 64 whose quotient has 64 bits: a step of a long number's division by a digit.</summary>
internal static class WideDivision
{
    /// <summary>
    /// Whether to divide with x64's instruction. .NET marks it as an experiment, which a later version may drop, and a program that is compiled today may
    /// run on that one: so it is tried first.
    /// </summary>
    private static readonly bool s_hasInstruction = X86Base.X64.IsSupported && IsInstructionThere();

    /// <summary>The quotient of <c>high:low</c> by a divisor above <paramref name="high"/>. What is left is <c>low - quotient * divisor</c>.</summary>
    /// <param name="isNormalized">Whether the divisor is known to have its highest bit set.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Divide(ulong high, ulong low, ulong divisor, bool isNormalized = false) =>
        s_hasInstruction ? DivideByInstruction(high, low, divisor)
        : isNormalized ? DivideByNormalized(high, low, divisor)
        : DivideInSteps(high, low, divisor);

    /// <summary>
    /// The same with x64's instruction. .NET's own <see cref="UInt128"/> takes it too, but in .NET 11 hands quotient and remainder on in memory where the
    /// JIT does not inline it, which takes longer than the division itself.
    /// </summary>
    /// <remarks>Nothing else is in here: where .NET lacks the instruction, only a call of this method fails.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong DivideByInstruction(ulong high, ulong low, ulong divisor) =>
#pragma warning disable SYSLIB5004 // X86Base.DivRem is for evaluation purposes only
        X86Base.X64.DivRem(low, high, divisor).Quotient;
#pragma warning restore SYSLIB5004

    private static bool IsInstructionThere()
    {
        try
        {
            return Try() == 1;
        }
        catch (MissingMethodException)
        {
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static ulong Try() => DivideByInstruction(0, 1, 1);
    }

    /// <summary>The same with divisions of 64 bits by 64: as on paper, with digits of 32 bits.</summary>
    internal static ulong DivideInSteps(ulong high, ulong low, ulong divisor)
    {
        if (divisor >> 32 == 0)
        {
            // By one digit: each quotient is right
            ulong first = (high << 32) | (low >> 32), digit = first / divisor;
            return (digit << 32) | ((((first - (digit * divisor)) << 32) | (uint)low) / divisor);
        }

        int places = BitOperations.LeadingZeroCount(divisor);
        return DivideByNormalized((high << places) | (low >> 1 >> (63 - places)), low << places, divisor << places);
    }

    /// <summary>By two digits of 32 bits, of which the first has its highest bit set: each quotient by that is as much as it should be, or one or two more.</summary>
    internal static ulong DivideByNormalized(ulong high, ulong low, ulong divisor)
    {
        ulong upper = Step(high, low >> 32, divisor);
        return (upper << 32) + Step(((high << 32) | (low >> 32)) - (upper * divisor), (uint)low, divisor);

        static ulong Step(ulong high, ulong next, ulong divisor)
        {
            ulong first = divisor >> 32, second = (uint)divisor, quotient = high / first, left = high - (quotient * first);
            while (quotient >> 32 != 0 || quotient * second > ((left << 32) | next))
            {
                quotient--;
                left += first;
                if (left >> 32 != 0)
                {
                    break;
                }
            }

            return quotient;
        }
    }
}
