using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A branch on a comparison is the instruction that compares and jumps: no truth value is made of the comparison
/// to be tested, none is turned around for a jump the other way, and a branch whose true target follows is one
/// jump, to the other target. So is a branch on whether a compare and exchange exchanged or an operation
/// overflowed, which are truth values as they are. (The JIT makes the same code of the longer forms: these are a
/// twentieth less CIL for a kernel. What the exchange is on one processor it does not make of the longer form.)
/// </summary>
public class CompareJumpTests
{
    private const string Header =
        """
        target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm64-unknown-unknown"

        declare { i64, i1 } @llvm.uadd.with.overflow.i64(i64, i64)

        """;

    private static readonly string[] s_predicates = ["eq", "ne", "ugt", "uge", "ult", "ule", "sgt", "sge", "slt", "sle"];

    private static readonly OpCode[] s_comparisons = [OpCodes.Ceq, OpCodes.Cgt, OpCodes.Cgt_Un, OpCodes.Clt, OpCodes.Clt_Un];

    private static string Functions()
    {
        var ir = new StringBuilder(Header);
        foreach (string predicate in s_predicates)
        {
            // Of two numbers of 64 bits, with the true target next and with the false one next; and of two of 8 bits
            // that come with whatever is above them
            ir.AppendLine(
                $$"""
                define i32 @wide_{{predicate}}(i64 %a, i64 %b) {
                entry:
                  %c = icmp {{predicate}} i64 %a, %b
                  br i1 %c, label %yes, label %no
                yes:
                  ret i32 1
                no:
                  ret i32 0
                }

                define i32 @turned_{{predicate}}(i64 %a, i64 %b) {
                entry:
                  %c = icmp {{predicate}} i64 %a, %b
                  br i1 %c, label %yes, label %no
                no:
                  ret i32 0
                yes:
                  ret i32 1
                }

                define i32 @narrow_{{predicate}}(i32 %a, i32 %b) {
                entry:
                  %x = trunc i32 %a to i8
                  %y = trunc i32 %b to i8
                  %c = icmp {{predicate}} i8 %x, %y
                  br i1 %c, label %yes, label %no
                yes:
                  ret i32 1
                no:
                  ret i32 0
                }

                """);
        }

        ir.AppendLine(
            """
            define i32 @nothing(i64 %a) {
            entry:
              %c = icmp eq i64 %a, 0
              br i1 %c, label %yes, label %no
            yes:
              ret i32 5
            no:
              ret i32 7
            }

            define i32 @something(ptr %p) {
            entry:
              %c = icmp ne ptr %p, null
              br i1 %c, label %yes, label %no
            yes:
              ret i32 5
            no:
              ret i32 7
            }

            ; The block that the true way leads to follows, and the other way passes over it
            define i64 @passed_over(i64 %a, ptr %p) {
            entry:
              %c = icmp sgt i64 %a, 3
              br i1 %c, label %then, label %join
            then:
              store i64 %a, ptr %p
              br label %join
            join:
              %r = load i64, ptr %p
              ret i64 %r
            }

            ; A lock taken where it is free: whether the exchange happened decides
            define i32 @take(ptr %p, i64 %me) {
            entry:
              %pair = cmpxchg ptr %p, i64 0, i64 %me seq_cst seq_cst
              %ok = extractvalue { i64, i1 } %pair, 1
              br i1 %ok, label %taken, label %busy
            taken:
              ret i32 1
            busy:
              %found = extractvalue { i64, i1 } %pair, 0
              %low = trunc i64 %found to i32
              ret i32 %low
            }

            define i64 @sum(i64 %a, i64 %b) {
            entry:
              %pair = call { i64, i1 } @llvm.uadd.with.overflow.i64(i64 %a, i64 %b)
              %over = extractvalue { i64, i1 } %pair, 1
              br i1 %over, label %most, label %fits
            most:
              ret i64 -1
            fits:
              %r = extractvalue { i64, i1 } %pair, 0
              ret i64 %r
            }

            ; A truth value that is one of two truth values, by the way that led here
            define i32 @either_flag(ptr %p, i64 %a, i64 %b) {
            entry:
              %first = cmpxchg ptr %p, i64 %a, i64 9 seq_cst seq_cst
              %ok = extractvalue { i64, i1 } %first, 1
              br i1 %ok, label %join, label %again
            again:
              %second = cmpxchg ptr %p, i64 %b, i64 9 seq_cst seq_cst
              %ok2 = extractvalue { i64, i1 } %second, 1
              br label %join
            join:
              %any = phi i1 [ %ok, %entry ], [ %ok2, %again ]
              br i1 %any, label %yes, label %no
            yes:
              ret i32 1
            no:
              ret i32 0
            }
            """);
        return ir.ToString();
    }

    private static CompiledProgram Build(bool atomics = false) =>
        CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(Functions()), "jumps.ll")],
            new CompiledProgram.Options { Compile = options => options.Atomics = atomics });

    private static int Jumps(OpCode[] code) => code.Count(static op => op.FlowControl == FlowControl.Cond_Branch);

    private static int Comparisons(OpCode[] code) => s_comparisons.Sum(op => code.CountOf(op));

    /// <summary>How often a value is cut to its lowest bit, as a truth value with anything above it is before a test.</summary>
    private static int Masks(OpCode[] code) => code.CountOf(OpCodes.Ldc_I4_1, OpCodes.And);

    private static bool Holds(string predicate, long a, long b) => predicate switch
    {
        "eq" => a == b,
        "ne" => a != b,
        "ugt" => (ulong)a > (ulong)b,
        "uge" => (ulong)a >= (ulong)b,
        "ult" => (ulong)a < (ulong)b,
        "ule" => (ulong)a <= (ulong)b,
        "sgt" => a > b,
        "sge" => a >= b,
        "slt" => a < b,
        _ => a <= b,
    };

    public static TheoryData<string> Predicates() => [.. s_predicates];

    [Theory]
    [MemberData(nameof(Predicates))]
    public void ABranchOnAComparisonComparesAndJumps(string predicate)
    {
        using var program = Build();
        long[] values = [0, 1, -1, 2, long.MaxValue, long.MinValue, 0x1_0000_0000, -0x1_0000_0000];
        foreach (string function in (string[])["wide_", "turned_"])
        {
            var code = MethodCode.Of(program, function + predicate);
            Assert.Equal(1, Jumps(code));
            Assert.Equal(0, Comparisons(code));
            foreach (long a in values)
            {
                foreach (long b in values)
                {
                    Assert.Equal(Holds(predicate, a, b) ? 1 : 0, program.Call<int>(function + predicate, a, b));
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Predicates))]
    public void TheNumbersOfANarrowComparisonAreExtendedAsItReadsThem(string predicate)
    {
        using var program = Build();
        var code = MethodCode.Of(program, "narrow_" + predicate);
        Assert.Equal(1, Jumps(code));
        Assert.Equal(0, Comparisons(code));

        // The bits above the eight are not the numbers': 0x180 is -128 signed and 128 unsigned
        int[] values = [0, 1, 0x7F, 0x80, 0xFF, 0x100, 0x180, 0x1FF, -1, 0x7F00];
        bool signed = predicate[0] == 's';
        foreach (int a in values)
        {
            foreach (int b in values)
            {
                long x = signed ? (sbyte)a : (byte)a, y = signed ? (sbyte)b : (byte)b;
                Assert.Equal(Holds(predicate, x, y) ? 1 : 0, program.Call<int>("narrow_" + predicate, a, b));
            }
        }
    }

    [Fact]
    public void AComparisonWithZeroIsTheJumpOnAValue()
    {
        using var program = Build();
        foreach (string function in (string[])["nothing", "something"])
        {
            var code = MethodCode.Of(program, function);
            Assert.Equal(1, Jumps(code));
            Assert.Equal(0, Comparisons(code));

            // Nothing is compared with: the argument is all that is loaded before the jump
            int jump = Array.FindIndex(code, static op => op.FlowControl == FlowControl.Cond_Branch);
            Assert.Equal([OpCodes.Ldarg_0], code[..jump]);
            Assert.Contains(code[jump], (OpCode[])[OpCodes.Brtrue_S, OpCodes.Brfalse_S]);
        }

        Assert.Equal(5, program.Call<int>("nothing", 0L));
        Assert.Equal(7, program.Call<int>("nothing", 1L << 40));
        Assert.Equal(7, program.Call<int>("something", 0L));
        Assert.Equal(5, program.Call<int>("something", 0x40000L));
    }

    [Fact]
    public void ABranchWhoseTrueTargetFollowsIsOneJump()
    {
        using var program = Build();
        var code = MethodCode.Of(program, "passed_over");
        Assert.Equal(1, Jumps(code));
        Assert.Equal(0, code.CountOf(OpCodes.Br) + code.CountOf(OpCodes.Br_S));

        const long address = 0x40000;
        program.Memory.WriteInt64(address, 2);
        Assert.Equal(2L, program.Call<long>("passed_over", 3L, address));
        Assert.Equal(4L, program.Call<long>("passed_over", 4L, address));
        Assert.Equal(4L, program.Call<long>("passed_over", -5L, address));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhetherAnExchangeHappenedIsATruthValueAsItIs(bool atomics)
    {
        using var program = Build(atomics);
        var code = MethodCode.Of(program, "take");

        // Nothing masks it before it is tested; and on one processor, where the exchange is a load, a comparison and
        // a store, the comparison is a jump and what it found is a constant on either way
        Assert.Equal(0, Masks(code));
        if (!atomics)
        {
            Assert.Equal(0, Comparisons(code));
            Assert.Equal(2, Jumps(code));
        }

        const long address = 0x40000;
        program.Memory.WriteInt64(address, 0);
        Assert.Equal(1, program.Call<int>("take", address, 77L));
        Assert.Equal(77L, program.Memory.ReadInt64(address));
        Assert.Equal(77, program.Call<int>("take", address, 88L));
        Assert.Equal(77L, program.Memory.ReadInt64(address));
    }

    [Fact]
    public void WhetherAnOperationOverflowedIsATruthValueAsItIs()
    {
        using var program = Build();
        Assert.Equal(0, Masks(MethodCode.Of(program, "sum")));
        Assert.Equal(5L, program.Call<long>("sum", 2L, 3L));
        Assert.Equal(-1L, program.Call<long>("sum", -1L, 1L));
        Assert.Equal(-1L, program.Call<long>("sum", long.MinValue, long.MinValue));
        Assert.Equal(-2L, program.Call<long>("sum", long.MaxValue, long.MaxValue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneOfSeveralTruthValuesIsATruthValue(bool atomics)
    {
        using var program = Build(atomics);
        Assert.Equal(0, Masks(MethodCode.Of(program, "either_flag")));

        const long address = 0x40000;
        (long Held, long A, long B, int Expected)[] cases = [(1, 1, 2, 1), (2, 1, 2, 1), (3, 1, 2, 0), (9, 9, 9, 1)];
        foreach (var (held, a, b, expected) in cases)
        {
            program.Memory.WriteInt64(address, held);
            Assert.Equal(expected, program.Call<int>("either_flag", address, a, b));
            Assert.Equal(expected == 1 ? 9L : held, program.Memory.ReadInt64(address));
        }
    }
}
