using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A number narrower than what holds it is extended where an operation looks at the bits above its width, and not where they
/// are known to be zeros: also of a number that a loop carries, whichever of several ways it was given on.
/// </summary>
public class NarrowNumberTests
{
    private const string Functions = """
        target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm32-unknown-unknown"

        @text = internal constant [16 x i8] c"\F0b\F1\F0\F0c\FF\FFzz\F0\F0\F0\F0\F0\00"

        ; How many bytes are what the greatest byte before them is. The byte is a phi of the inner block, whose value is the
        ; loop's phi, whose value is that again
        define i32 @clean(i32 %first) {
        entry:
          %start = load i8, ptr @text, align 1
          br label %loop
        loop:
          %i = phi i32 [ %first, %entry ], [ %next, %joined ]
          %greatest = phi i8 [ %start, %entry ], [ %greater, %joined ]
          %count = phi i32 [ 0, %entry ], [ %counted, %joined ]
          %place = getelementptr inbounds i8, ptr @text, i32 %i
          %byte = load i8, ptr %place, align 1
          %same = icmp eq i8 %byte, %greatest
          %one = zext i1 %same to i32
          %counted = add i32 %count, %one
          %is = icmp ugt i8 %byte, %greatest
          br i1 %is, label %take, label %joined
        take:
          br label %joined
        joined:
          %greater = phi i8 [ %byte, %take ], [ %greatest, %loop ]
          %next = add i32 %i, 1
          %ends = icmp eq i32 %next, 15
          br i1 %ends, label %done, label %loop
        done:
          %last = zext i8 %greater to i32
          %high = shl i32 %last, 8
          %r = or i32 %high, %counted
          ret i32 %r
        }

        ; The same byte, and one way on which it is a sum: that has a bit above the width
        define i32 @unclean(i32 %first) {
        entry:
          %start = load i8, ptr @text, align 1
          br label %loop
        loop:
          %i = phi i32 [ %first, %entry ], [ %next, %joined ]
          %greatest = phi i8 [ %start, %entry ], [ %greater, %joined ]
          %count = phi i32 [ 0, %entry ], [ %counted, %joined ]
          %place = getelementptr inbounds i8, ptr @text, i32 %i
          %byte = load i8, ptr %place, align 1
          %same = icmp eq i8 %byte, %greatest
          %one = zext i1 %same to i32
          %counted = add i32 %count, %one
          %is = icmp ugt i8 %byte, %greatest
          br i1 %is, label %take, label %joined
        take:
          %sum = add i8 %byte, 32
          br label %joined
        joined:
          %greater = phi i8 [ %sum, %take ], [ %greatest, %loop ]
          %next = add i32 %i, 1
          %ends = icmp eq i32 %next, 15
          br i1 %ends, label %done, label %loop
        done:
          %last = zext i8 %greater to i32
          %high = shl i32 %last, 8
          %r = or i32 %high, %counted
          ret i32 %r
        }

        ; A negative constant, and the upper byte of a number
        define i32 @chosen(i32 %x) {
          %upper = lshr i32 %x, 24
          %byte = trunc i32 %upper to i8
          %is = icmp eq i8 %byte, 0
          br i1 %is, label %none, label %end
        none:
          br label %end
        end:
          %r8 = phi i8 [ -2, %none ], [ %byte, %0 ]
          %r = zext i8 %r8 to i32
          ret i32 %r
        }

        ; Whether a number is less than zero, in each way to ask, of a sum with bits above its width
        define i32 @signs(i32 %x) {
          %cut8 = trunc i32 %x to i8
          %a = add i8 %cut8, 100
          %cut16 = trunc i32 %x to i16
          %b = add i16 %cut16, 30000
          %is1 = icmp slt i8 %a, 0
          br i1 %is1, label %first, label %second
        first:
          br label %second
        second:
          %r1 = phi i32 [ 1, %first ], [ 0, %0 ]
          %is2 = icmp sgt i16 %b, -1
          br i1 %is2, label %third, label %fourth
        third:
          %r2 = or i32 %r1, 2
          br label %fourth
        fourth:
          %r3 = phi i32 [ %r2, %third ], [ %r1, %second ]
          %is3 = icmp sge i8 %a, 0
          br i1 %is3, label %fifth, label %sixth
        fifth:
          %r4 = or i32 %r3, 4
          br label %sixth
        sixth:
          %r5 = phi i32 [ %r4, %fifth ], [ %r3, %fourth ]
          %is4 = icmp sle i16 %b, -1
          br i1 %is4, label %seventh, label %end
        seventh:
          %r6 = or i32 %r5, 8
          br label %end
        end:
          %r = phi i32 [ %r6, %seventh ], [ %r5, %sixth ]
          ret i32 %r
        }
        """;

    private static readonly byte[] s_text = [0xF0, (byte)'b', 0xF1, 0xF0, 0xF0, (byte)'c', 0xFF, 0xFF, (byte)'z', (byte)'z', 0xF0, 0xF0, 0xF0, 0xF0, 0xF0];

    private static CompiledProgram Build() => CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Functions), "narrow.ll")]);

    private static int Count(int first, int added)
    {
        byte greatest = s_text[0];
        int count = 0;
        foreach (byte value in s_text.AsSpan(first))
        {
            count += value == greatest ? 1 : 0;
            greatest = value > greatest ? unchecked((byte)(value + added)) : greatest;
        }

        return (greatest << 8) | count;
    }

    [Fact]
    public void AByteThatALoopCarriesIsNotExtendedAgain()
    {
        using var program = Build();
        Assert.DoesNotContain(OpCodes.Conv_U1, MethodCode.Of(program, "clean"));
        for (int first = 0; first < s_text.Length; first++)
        {
            Assert.Equal(Count(first, 0), program.Call<int>("clean", first));
        }
    }

    [Fact]
    public void AByteThatMayHaveMoreBitsIsExtended()
    {
        using var program = Build();
        Assert.Contains(OpCodes.Conv_U1, MethodCode.Of(program, "unclean"));
        for (int first = 0; first < s_text.Length; first++)
        {
            Assert.Equal(Count(first, 32), program.Call<int>("unclean", first));
        }
    }

    [Fact]
    public void AConstantAndTheUpperByteOfANumberAreNotExtended()
    {
        using var program = Build();
        Assert.DoesNotContain(OpCodes.Conv_U1, MethodCode.Of(program, "chosen"));
        Assert.Equal(0xFE, program.Call<int>("chosen", 0x00FF_FFFF));
        Assert.Equal(0x80, program.Call<int>("chosen", unchecked((int)0x8012_3456)));
        Assert.Equal(1, program.Call<int>("chosen", 0x0100_0000));
    }

    [Fact]
    public void TheSignOfANumberIsOneBitOfIt()
    {
        using var program = Build();
        var code = MethodCode.Of(program, "signs");
        Assert.DoesNotContain(OpCodes.Conv_I1, code);
        Assert.DoesNotContain(OpCodes.Conv_I2, code);
        foreach (int x in (int[])[0, 27, 28, 100, 155, 156, 255, 2767, 2768, 35535, 35536, 65535, -1, int.MinValue, int.MaxValue, 0x1234_5678])
        {
            sbyte a = unchecked((sbyte)(x + 100));
            short b = unchecked((short)(x + 30000));
            Assert.Equal((a < 0 ? 1 : 4) + (b < 0 ? 8 : 2), program.Call<int>("signs", x));
        }
    }

    /// <summary>A comparison gives 0 or 1, of which all bits are what is below zero of it. A condition that is a cut number may have more bits.</summary>
    [Theory]
    [InlineData("icmp ult i64 %x, %y", true)]
    [InlineData("or i1 %less, %same", true)]
    [InlineData("xor i1 %less, true", true)]
    [InlineData("trunc i64 %x to i1", false)]
    public void AllBitsOfAConditionAreANegation(string condition, bool isNegated)
    {
        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(
            $$"""
            target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
            target triple = "wasm32-unknown-unknown"

            define i64 @long(i64 %x, i64 %y) {
              %less = icmp ult i64 %x, %y
              %same = icmp eq i64 %x, %y
              %c = {{condition}}
              %r = sext i1 %c to i64
              ret i64 %r
            }

            define i32 @int(i64 %x, i64 %y) {
              %less = icmp ult i64 %x, %y
              %same = icmp eq i64 %x, %y
              %c = {{condition}}
              %r = sext i1 %c to i32
              ret i32 %r
            }

            define i128 @wide(i64 %x, i64 %y) {
              %less = icmp ult i64 %x, %y
              %same = icmp eq i64 %x, %y
              %c = {{condition}}
              %r = sext i1 %c to i128
              ret i128 %r
            }

            define i32 @short(i64 %x, i64 %y) {
              %less = icmp ult i64 %x, %y
              %same = icmp eq i64 %x, %y
              %c = {{condition}}
              %s = sext i1 %c to i16
              %r = zext i16 %s to i32
              ret i32 %r
            }
            """), "conditions.ll")]);

        foreach (string function in (string[])["long", "int"])
        {
            var code = MethodCode.Of(program, function);
            Assert.Equal(isNegated, code.Contains(OpCodes.Neg));
            Assert.Equal(!isNegated, code.Contains(OpCodes.Shr));
        }

        foreach (var (x, y) in ((long, long)[])[(0, 0), (0, 1), (1, 0), (3, 3), (6, -1), (-1, 6), (long.MinValue, long.MaxValue), (7, long.MinValue)])
        {
            bool holds = condition[..4] switch { "icmp" => (ulong)x < (ulong)y, "or i" => (ulong)x <= (ulong)y, "xor " => (ulong)x >= (ulong)y, _ => (x & 1) != 0 };
            Assert.Equal(holds ? -1 : 0, program.Call<long>("long", x, y));
            Assert.Equal(holds ? -1 : 0, program.Call<int>("int", x, y));
            Assert.Equal(holds ? UInt128.MaxValue : 0, program.Call<UInt128>("wide", x, y));
            Assert.Equal(holds ? 0xFFFF : 0, program.Call<int>("short", x, y));
        }
    }
}
