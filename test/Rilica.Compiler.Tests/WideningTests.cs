using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The lower part of a number is widened as one, where LLVM has two shifts, or a sum and a comparison that ask whether a number of 64 bits is
/// one of 32.
/// </summary>
public class WideningTests
{
    private static readonly long[] s_values =
    [
        0, 1, -1, 77, int.MaxValue, int.MaxValue - 1L, int.MaxValue + 1L, int.MinValue, int.MinValue + 1L, int.MinValue - 1L, uint.MaxValue, uint.MaxValue + 1L, -(1L << 32),
        1L << 40, long.MaxValue, long.MinValue, long.MinValue + int.MaxValue, long.MaxValue - int.MaxValue,
    ];

    private static CompiledProgram Build(string body) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define i64 @run(i64 %a, i64 %b) {
              %x = add i64 %a, %b
              {{body.ReplaceLineEndings("\n  ")}}
              ret i64 %r
            }
            """), "widening.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    [Theory]
    [InlineData("add i64 %x, 2147483648", "icmp ult i64 %s, 4294967296", true)]
    [InlineData("add nsw i64 %x, 2147483648", "icmp samesign ult i64 %s, 4294967296", true)]
    [InlineData("add i64 %x, 2147483648", "icmp ugt i64 %s, 4294967295", false)]
    [InlineData("add i64 %x, -2147483648", "icmp ult i64 %s, -4294967296", false)]
    [InlineData("add i64 %x, -2147483648", "icmp ugt i64 %s, -4294967297", true)]
    public void TheLowerHalfIsWidened(string sum, string compare, bool fits)
    {
        // (as a number, and as what a branch goes by)
        using var number = Build($"%s = {sum}\n%c = {compare}\n%r = zext i1 %c to i64");
        using var way = Build($"%s = {sum}\n%c = {compare}\nbr i1 %c, label %yes, label %no\nyes:\nret i64 1\nno:\n%r = phi i64 [ 0, %0 ]");
        foreach (var program in (CompiledProgram[])[number, way])
        {
            // (%x is the one sum that is left)
            var code = MethodCode.Of(program, "run");
            Assert.Equal(1, code.CountOf(OpCodes.Add));
            Assert.Equal(1, code.CountOf(OpCodes.Conv_I4));
            foreach (long x in s_values)
            {
                if (sum.Contains("nsw") && x is < int.MinValue or > long.MaxValue - (1L << 31))
                {
                    // (the sum overflows or is of another sign than what it is compared with, so that LLVM says nothing of the result)
                    continue;
                }

                Assert.Equal((x == (int)x) == fits ? 1 : 0, program.Call<long>("run", x - 5, 5L));
            }
        }
    }

    [Theory]
    [InlineData("add i64 %x, 2147483648", "icmp ult i64 %s, 4294967295", 1L << 31, uint.MaxValue)]
    [InlineData("add i64 %x, 1073741824", "icmp ult i64 %s, 4294967296", 1L << 30, 1UL << 32)]
    [InlineData("add i64 %x, 32768", "icmp ult i64 %s, 65536", 1L << 15, 1UL << 16)]
    [InlineData("add i64 %x, -2147483648", "icmp ult i64 %s, 4294967296", -1L << 31, 1UL << 32)]
    public void OtherRangesAreAskedAsTheyAre(string sum, string compare, long moved, ulong limit)
    {
        using var program = Build($"%s = {sum}\n%c = {compare}\n%r = zext i1 %c to i64");
        Assert.Equal(2, MethodCode.Of(program, "run").CountOf(OpCodes.Add));
        foreach (long x in (long[])[.. s_values, -32768, -32769, 32767, 32768, (1L << 31) + 5, 3L << 31])
        {
            Assert.Equal((ulong)(x + moved) < limit ? 1 : 0, program.Call<long>("run", x - 5, 5L));
        }
    }

    /// <summary>What a pass takes out of a function that it has changed is not what a call only calls.</summary>
    [Fact]
    public void APointerOutOfAVectorIsCalled()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"
                @both = global <2 x ptr> <ptr @twice, ptr @next>
                define i64 @twice(i64 %x) {
                  %r = shl i64 %x, 1
                  ret i64 %r
                }
                define i64 @next(i64 %x) {
                  %r = add i64 %x, 1
                  ret i64 %r
                }
                define i64 @run(i64 %x) {
                  %functions = load <2 x ptr>, ptr @both
                  %up = shl i64 %x, 32
                  %low = ashr i64 %up, 32
                  %second = extractelement <2 x ptr> %functions, i64 1
                  %r = call i64 %second(i64 %low)
                  ret i64 %r
                }
                """), "called.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        Assert.Equal(-6L, program.Call<long>("run", 0x1_FFFF_FFF9));
    }

    [Fact]
    public void ASumThatIsNeededElsewhereIsStillThere()
    {
        using var program = Build("%s = add i64 %x, 2147483648\n%c = icmp ult i64 %s, 4294967296\n%r = select i1 %c, i64 %s, i64 %x");
        foreach (long x in s_values)
        {
            Assert.Equal(x == (int)x ? x + (1L << 31) : x, program.Call<long>("run", x - 5, 5L));
        }
    }

    [Theory]
    [InlineData(64, 32, 32)]
    [InlineData(64, 32, 28)]
    [InlineData(64, 32, 0)]
    [InlineData(64, 48, 48)]
    [InlineData(64, 48, 45)]
    [InlineData(64, 56, 56)]
    [InlineData(32, 16, 16)]
    [InlineData(32, 16, 15)]
    [InlineData(32, 24, 24)]
    public void TwoShiftsAreAWidening(int width, int up, int down)
    {
        using var program = BuildShifts(width, up, down);
        var code = MethodCode.Of(program, "run");
        Assert.Equal(0, code.CountOf(OpCodes.Shr));
        Assert.Equal(up == down ? 0 : 1, code.CountOf(OpCodes.Shl));
        ShiftAsWritten(program, width, up, down);
    }

    [Theory]
    [InlineData(64, 32, 33)]
    [InlineData(64, 31, 31)]
    [InlineData(64, 40, 40)]
    [InlineData(32, 16, 24)]
    [InlineData(32, 1, 1)]
    public void OtherShiftsAreAsTheyWere(int width, int up, int down)
    {
        using var program = BuildShifts(width, up, down);
        Assert.Equal(1, MethodCode.Of(program, "run").CountOf(OpCodes.Shr));
        ShiftAsWritten(program, width, up, down);
    }

    /// <summary>Two shifts of %x, or of its lower half.</summary>
    private static CompiledProgram BuildShifts(int width, int up, int down) => Build(width == 64
        ? $"%s = shl i64 %x, {up}\n%r = ashr i64 %s, {down}"
        : $"%n = trunc i64 %x to i32\n%s = shl i32 %n, {up}\n%t = ashr i32 %s, {down}\n%r = zext i32 %t to i64");

    private static void ShiftAsWritten(CompiledProgram program, int width, int up, int down)
    {
        foreach (long x in (long[])[.. s_values, 127, 128, -128, -129, 255, 32767, 32768, -32768, -32769, 65535, 0x1234_5678_9ABC_DEF0, -0x1234_5678_9ABC_DEF0])
        {
            Assert.Equal(width == 64 ? x << up >> down : (uint)((int)x << up >> down), program.Call<long>("run", x - 5, 5L));
        }
    }

    [Fact]
    public void AShiftThatIsNeededElsewhereIsStillThere()
    {
        using var program = Build("%s = shl i64 %x, 32\n%t = ashr exact i64 %s, 32\n%r = xor i64 %s, %t");
        foreach (long x in s_values)
        {
            Assert.Equal((x << 32) ^ (int)x, program.Call<long>("run", x - 5, 5L));
        }
    }
}
