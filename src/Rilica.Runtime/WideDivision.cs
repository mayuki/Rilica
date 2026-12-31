using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace Rilica.Runtime;

/// <summary>Divisions of 128 bits by 64 whose quotient has 64 bits: a step of a long number's division by a digit.</summary>
internal static class WideDivision
{
    /// <summary>The quotient of <c>high:low</c> by a divisor above <paramref name="high"/>, and what is left.</summary>
    /// <remarks>
    /// x64 has an instruction, which .NET has as an experiment (its own <see cref="UInt128"/> takes it). In .NET 11 that hands quotient and remainder
    /// on in memory, which takes longer than the division itself.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Divide(ulong high, ulong low, ulong divisor, out ulong rest)
    {
        ulong quotient;
#pragma warning disable SYSLIB5004 // X86Base.DivRem is for evaluation purposes only
        if (X86Base.X64.IsSupported)
        {
            (quotient, rest) = X86Base.X64.DivRem(low, high, divisor);
            return quotient;
        }
#pragma warning restore SYSLIB5004

        quotient = DivideInSteps(high, low, divisor);
        rest = low - (quotient * divisor);
        return quotient;
    }

    /// <summary>The same with divisions of 64 bits by 64: as on paper, with digits of 32 bits.</summary>
    internal static ulong DivideInSteps(ulong high, ulong low, ulong divisor)
    {
        if (high == 0)
        {
            return low / divisor;
        }

        if (divisor >> 32 == 0)
        {
            // By one digit: each quotient is right
            ulong first = (high << 32) | (low >> 32), digit = first / divisor;
            return (digit << 32) | ((((first - (digit * divisor)) << 32) | (uint)low) / divisor);
        }

        // By two, of which the first has its highest bit set then: each quotient by that is as much as it should be, or one or two more
        int places = BitOperations.LeadingZeroCount(divisor);
        divisor <<= places;
        high = (high << places) | (low >> 1 >> (63 - places));
        low <<= places;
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
