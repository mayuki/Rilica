using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Products of two numbers of 32 bits without their lower bits, in a loop where one of the two stays the same: that one is
/// prepared once, and what is left of a turn is a product of which Arm64 keeps the upper half.
/// </summary>
public class CutProductTests
{
    private static readonly int[] s_values = [0, 1, -1, 2, 77, -32768, 32767, 65535, 65536, -65537, 123456789, -987654321, int.MaxValue, int.MinValue];

    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "cut.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>
    /// A loop over the numbers at %p. Each turn computes %v from its number %a, or from %s, which is made of the turn before, and
    /// %b, which is the same in all turns.
    /// </summary>
    private static string Loop(string turn, string before = "%b = sext i32 %k to i64") => $$"""
        define i32 @run(ptr %p, i64 %n, i32 %k) {
        entry:
          {{before.ReplaceLineEndings("\n  ")}}
          br label %loop
        loop:
          %i = phi i64 [ 0, %entry ], [ %j, %loop ]
          %s = phi i32 [ %k, %entry ], [ %t, %loop ]
          %place = getelementptr i32, ptr %p, i64 %i
          %a = load i32, ptr %place
          {{turn.ReplaceLineEndings("\n  ")}}
          %t = add i32 %v, %a
          %j = add i64 %i, 1
          %again = icmp ult i64 %j, %n
          br i1 %again, label %loop, label %done
        done:
          ret i32 %t
        }
        """;

    private static unsafe void HasResults(CompiledProgram program, Func<int, int, int, int> value)
    {
        foreach (int k in s_values)
        {
            fixed (int* p = s_values)
            {
                for (long n = 1; n <= s_values.Length; n++)
                {
                    int expected = k;
                    for (int i = 0; i < n; i++)
                    {
                        expected = value(expected, s_values[i], k) + s_values[i];
                    }

                    Assert.Equal(expected, program.Call<int>("run", (nint)p, n, k));
                }
            }
        }
    }

    /// <summary>Checks in how many loops each factor is prepared, and each product computed.</summary>
    private static void AreMadeIn(CompiledProgram program, int[] factors, int[] products)
    {
        Assert.Equal(factors, MethodCode.LoopsAroundCalls(program, "run", "FactorOfCutProduct"));
        Assert.Equal(products, MethodCode.LoopsAroundCalls(program, "run", "MultiplyAndCut"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    public void AFactorThatStaysIsPreparedBeforeTheLoop(int bits)
    {
        // The product of each turn is made of the one before, as in a filter; the factor is on either side, and the shift of either kind
        foreach (string turn in (string[])["%m = mul i64 %w, %b\n%h = ashr i64 %m, #", "%m = mul nsw i64 %b, %w\n%h = lshr i64 %m, #"])
        {
            using var program = Build(Loop("%w = sext i32 %s to i64\n" + turn.Replace("#", $"{bits}", StringComparison.Ordinal) + "\n%v = trunc i64 %h to i32"));
            AreMadeIn(program, [0], [1]);
            HasResults(program, (s, _, k) => (int)(((long)s * k) >> bits));
        }
    }

    [Theory]
    [InlineData("%c = trunc i32 %k to i16\n%b = sext i16 %c to i64")]
    [InlineData("%c = zext i32 %k to i64\n%d = shl i64 %c, 48\n%b = ashr i64 %d, 48")]
    [InlineData("%c = shl i32 %k, 16\n%d = ashr exact i32 %c, 16\n%b = sext i32 %d to i64")]
    public void AFactorMayHaveFewerBits(string before)
    {
        using var program = Build(Loop("%w = sext i32 %s to i64\n%m = mul nsw i64 %w, %b\n%h = lshr i64 %m, 16\n%v = trunc i64 %h to i32", before));
        AreMadeIn(program, [0], [1]);
        HasResults(program, static (s, _, k) => (int)(((long)s * (short)k) >> 16));
    }

    [Fact]
    public void AFactorIsPreparedOnceForEachNumberOfBits()
    {
        using var program = Build(Loop("""
            %w = sext i32 %s to i64
            %m = mul i64 %w, %b
            %h = lshr i64 %m, 16
            %x = trunc i64 %h to i32
            %y = xor i32 %x, %a
            %z = sext i32 %y to i64
            %mz = mul i64 %z, %b
            %hz = lshr i64 %mz, 16
            %q = trunc i64 %hz to i32
            %r = add i32 %q, 5
            %u = sext i32 %r to i64
            %mu = mul i64 %u, %b
            %hu = lshr i64 %mu, 20
            %v = trunc i64 %hu to i32
            """));
        AreMadeIn(program, [0, 0], [1, 1, 1]);
        HasResults(program, static (s, a, k) => (int)(((long)((int)(((long)((int)(((long)s * k) >> 16) ^ a) * k) >> 16) + 5) * k) >> 20));
    }

    /// <summary>What is left as it is, and why.</summary>
    public static TheoryData<string, string, Func<int, int, int, int>> Others => new()
    {
        // Two that change: smull widens both
        { "%w = sext i32 %s to i64\n%x = sext i32 %a to i64\n%m = mul i64 %w, %x\n%h = lshr i64 %m, 16\n%v = trunc i64 %h to i32", "", static (s, a, _) => (int)(((long)s * a) >> 16) },
        // A number that its load widens
        { "%w = sext i32 %a1 to i64\n%m = mul i64 %w, %b\n%h = lshr i64 %m, 16\n%v = trunc i64 %h to i32", "%a1 = load i32, ptr %place", static (_, a, k) => (int)(((long)a * k) >> 16) },
        // More bits than one of 32 can give, and none
        { "%w = sext i32 %s to i64\n%m = mul i64 %w, %b\n%h = ashr i64 %m, 33\n%v = trunc i64 %h to i32", "", static (s, _, k) => (int)(((long)s * k) >> 33) },
        { "%w = sext i32 %s to i64\n%m = mul i64 %w, %b\n%v = trunc i64 %m to i32", "", static (s, _, k) => s * k },
        // Numbers without a sign
        { "%w = zext i32 %s to i64\n%m = mul i64 %w, %b\n%h = lshr i64 %m, 16\n%v = trunc i64 %h to i32", "", static (s, _, k) => (int)(((uint)s * (long)k) >> 16) },
        // The whole product is needed too, or what the shift leaves
        { "%w = sext i32 %s to i64\n%m = mul i64 %w, %b\n%h = lshr i64 %m, 16\n%x = trunc i64 %h to i32\n%l = trunc i64 %m to i32\n%v = xor i32 %x, %l", "", static (s, _, k) => (int)(((long)s * k) >> 16) ^ (s * k) },
        {
            "%w = sext i32 %s to i64\n%m = mul i64 %w, %b\n%h = lshr i64 %m, 16\n%x = trunc i64 %h to i32\n%g = lshr i64 %h, 16\n%l = trunc i64 %g to i32\n%v = xor i32 %x, %l", "",
            static (s, _, k) => (int)(((long)s * k) >> 16) ^ (int)((ulong)((long)s * k) >> 32)
        },
    };

    [Theory]
    [MemberData(nameof(Others))]
    public void OtherProductsStay(string turn, string first, Func<int, int, int, int> value)
    {
        using var program = Build(Loop(first + "\n" + turn));
        AreMadeIn(program, [], []);
        HasResults(program, value);
    }

    [Fact]
    public void AProductOutsideOfALoopStays()
    {
        using var program = Build("""
            define i32 @run(i32 %a, i32 %k) {
              %w = sext i32 %a to i64
              %b = sext i32 %k to i64
              %m = mul i64 %w, %b
              %h = lshr i64 %m, 16
              %v = trunc i64 %h to i32
              ret i32 %v
            }
            """);
        AreMadeIn(program, [], []);
        Assert.Equal(unchecked((int)((123456789L * -987654321) >> 16)), program.Call<int>("run", 123456789, -987654321));
    }

    [Fact]
    public unsafe void AFactorOfAnOuterLoopIsPreparedThere()
    {
        const string Rows = """
            define i32 @run(ptr %p, i64 %n, i32 %k) {
            entry:
              br label %row
            row:
              %r = phi i64 [ 0, %entry ], [ %r1, %end ]
              %s0 = phi i32 [ %k, %entry ], [ %t, %end ]
              %place = getelementptr i32, ptr %p, i64 %r
              %c = load i32, ptr %place
              %b = sext i32 %c to i64
              br label %loop
            loop:
              %i = phi i64 [ 0, %row ], [ %j, %loop ]
              %s = phi i32 [ %s0, %row ], [ %t, %loop ]
              %w = sext i32 %s to i64
              %m = mul nsw i64 %w, %b
              %h = lshr i64 %m, 16
              %v = trunc i64 %h to i32
              %t = add i32 %v, 3
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, 4
              br i1 %again, label %loop, label %end
            end:
              %r1 = add i64 %r, 1
              %more = icmp ult i64 %r1, %n
              br i1 %more, label %row, label %done
            done:
              ret i32 %t
            }
            """;
        using var program = Build(Rows);
        AreMadeIn(program, [1], [2]);
        int expected = 99;
        foreach (int value in s_values)
        {
            for (int i = 0; i < 4; i++)
            {
                expected = (int)(((long)expected * value) >> 16) + 3;
            }
        }

        fixed (int* p = s_values)
        {
            Assert.Equal(expected, program.Call<int>("run", (nint)p, (long)s_values.Length, 99));
        }
    }
}
