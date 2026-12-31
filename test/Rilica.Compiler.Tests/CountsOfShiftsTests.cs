using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The count of a shift is not cut off from the number that it is the lower part of, where the processor takes no more than that itself.
/// </summary>
public class CountsOfShiftsTests
{
    private static CompiledProgram Build(string body) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{body}}
            """), "counts.ll")]);

    private static long Shifted(string op, int bits, long number, int count) => (op, bits) switch
    {
        ("shl", 32) => (uint)number << count,
        ("lshr", 32) => (uint)number >> count,
        ("ashr", 32) => (uint)((int)number >> count),
        ("shl", _) => number << count,
        ("lshr", _) => number >>> count,
        _ => number >> count,
    };

    /// <summary>How many times a method cuts a number to 8 or 16 bits.</summary>
    private static int Cuts(CompiledProgram program) =>
        MethodCode.Of(program, "run").Count(static op => op == OpCodes.Conv_U1 || op == OpCodes.Conv_U2);

    [Theory]
    [InlineData(64, "%c = and i64 %entry, 255")]
    [InlineData(64, "%c = and i64 %entry, 127")]
    [InlineData(64, "%c = and i64 %entry, 4294967295")]
    [InlineData(64, "%lower = trunc i64 %entry to i32\n%byte = and i32 %lower, 255\n%c = zext nneg i32 %byte to i64")]
    [InlineData(64, "%byte = trunc i64 %entry to i8\n%c = zext i8 %byte to i64")]
    [InlineData(64, "%half = trunc i64 %entry to i16\n%byte = and i16 %half, 255\n%c = zext i16 %byte to i64")]
    [InlineData(32, "%lower = trunc i64 %entry to i32\n%c = and i32 %lower, 255")]
    [InlineData(32, "%byte = trunc i64 %entry to i8\n%c = zext i8 %byte to i32")]
    [InlineData(32, "%byte = and i64 %entry, 31\n%c = trunc i64 %byte to i32")]
    [InlineData(64, "%c = and i64 %entry, 63")]
    public void AShiftTakesTheWholeNumber(int bits, string count)
    {
        foreach (string op in (string[])["shl", "lshr", "ashr"])
        {
            using var program = Build($$"""
                define i64 @run(i64 %number, i64 %entry) {
                  %n = {{(bits == 64 ? "add i64 %number, 0" : "trunc i64 %number to i32")}}
                  {{count}}
                  %s = {{op}} i{{bits}} %n, %c
                  %r = {{(bits == 64 ? "add i64 %s, 0" : "zext i32 %s to i64")}}
                  ret i64 %r
                }
                """);
            foreach (long number in (long[])[-1, 0x123456789ABCDEF0, -0x7654321012345678])
            {
                for (int by = 0; by < bits; by++)
                {
                    // (what cuts off 7 bits has 0 in the eighth, and what cuts off 32 bits has 0 in all but the lowest)
                    long entry = (count.Contains("4294967295", StringComparison.Ordinal) ? 0x7F3455AB_00000000 : 0x7F3455AB_CDEF1200) | (long)by;
                    Assert.Equal(Shifted(op, bits, number, by), program.Call<long>("run", number, entry));
                }
            }

            // (one more is there for the JIT, which leaves out one that keeps the lower 5 or 6 bits)
            Assert.Equal(0, Cuts(program));
            Assert.Equal(1, MethodCode.Of(program, "run").CountOf(OpCodes.And));
        }
    }

    [Theory]

    // The count has fewer bits than may count, or some of them are missing, or something is added to it
    [InlineData("%lower = trunc i64 %entry to i32\n%byte = and i32 %lower, 15\n%c = zext i32 %byte to i64")]
    [InlineData("%c = and i64 %entry, 248")]
    [InlineData("%byte = trunc i64 %entry to i8\n%more = add i8 %byte, 3\n%c = zext i8 %more to i64")]

    // Something else takes the byte, which is there then
    [InlineData("%byte = trunc i64 %entry to i8\n%c = zext i8 %byte to i64\nstore volatile i64 %c, ptr @kept")]
    [InlineData("%lower = trunc i64 %entry to i32\n%byte = and i32 %lower, 255\nstore volatile i32 %byte, ptr @kept\n%c = zext i32 %byte to i64")]
    public void ACountHasTheBitsThatItHad(string count)
    {
        using var program = Build($$"""
            @kept = internal global i64 0
            define i64 @run(i64 %number, i64 %entry) {
              {{count}}
              %s = lshr i64 %number, %c
              ret i64 %s
            }
            """);
        for (int by = 0; by < 56; by++)
        {
            int expected = count.Contains("15", StringComparison.Ordinal) ? by & 15 : count.Contains("248", StringComparison.Ordinal) ? by & 248 : count.Contains("add", StringComparison.Ordinal) ? by + 3 : by;
            Assert.Equal(long.MaxValue >> expected, program.Call<long>("run", long.MaxValue, 0x1200L | (long)by));
        }

        Assert.Equal(1, Cuts(program) + MethodCode.Of(program, "run").CountOf(OpCodes.And));
    }

    /// <summary>In a block that no way leads to, a number may be made of itself.</summary>
    [Fact]
    public void CodeThatIsNotReachedMayCutOffWhatIsMadeOfItself()
    {
        using var program = Build("""
            define i32 @run(i32 %number) {
              ret i32 42
            never:
              %a = and i32 %b, 255
              %b = and i32 %a, 127
              %s = shl i32 %number, %a
              ret i32 %s
            }
            """);
        Assert.Equal(42, program.Call<int>("run", 1));
    }

    /// <summary>One count for several shifts, one of them in another block, each of which has the whole number.</summary>
    [Fact]
    public void SeveralShiftsHaveOneCount()
    {
        using var program = Build("""
            define i64 @run(i64 %number, i64 %entry) {
              %lower = trunc i64 %entry to i32
              %byte = and i32 %lower, 255
              %c = zext i32 %byte to i64
              %mask = shl i64 -1, %c
              %other = xor i64 %mask, -1
              %bits = and i64 %number, %other
              %is = icmp slt i64 %entry, 0
              br i1 %is, label %yes, label %no
            yes:
              %rest = lshr i64 %number, %c
              %sum = add i64 %rest, %bits
              ret i64 %sum
            no:
              ret i64 %bits
            }
            """);
        const long Number = 0x123456789ABCDEF0;
        for (int by = 0; by < 64; by++)
        {
            long bits = Number & ((1L << by) - 1);
            Assert.Equal(bits, program.Call<long>("run", Number, 0x7700L | (long)by));
            Assert.Equal(bits + (Number >>> by), program.Call<long>("run", Number, long.MinValue | 0x7700L | (long)by));
        }

        Assert.Equal(0, Cuts(program));
    }
}
