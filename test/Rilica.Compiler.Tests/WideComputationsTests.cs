using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Numbers of 32 bits that a loop widens are computed in 64 bits (<c>WideComputations</c>), if none can be larger than what 32 bits hold and that saves instructions.
/// </summary>
public unsafe class WideComputationsTests
{
    private static readonly uint[] s_numbers = [0, 1, 7, 8, 255, 0x1234, 0xFFFF, 0x1_0000, 0x7FFF_FFFF, 0x8000_0000, 0xFFFF_FFF8, 0xFFFF_FFFF, 0x0F0F_0F0F, 0xDEAD_BEEF, 3, 0x8000_0001];

    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            @masks = internal constant [33 x i32] [{{string.Join(", ", Enumerable.Range(0, 33).Select(static bits => $"i32 {(1L << bits) - 1}"))}}]

            declare i32 @llvm.bswap.i32(i32)

            {{functions}}
            """), "wide.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>
    /// A loop over numbers: <c>%x</c> is one, <c>%y</c> the second byte of it, and <c>%kept</c> what the turn before left, in <c>%left</c>. What is done with them gives <c>%n</c>,
    /// which is widened and summed up.
    /// </summary>
    private static string Loop(string each, string left = "%n", string atLast = "") => $$"""
        define i64 @run(ptr %numbers, i64 %count, i32 %given, ptr %to) {
        entry:
          br label %loop
        loop:
          %i = phi i64 [ 0, %entry ], [ %next, %last ]
          %sum = phi i64 [ 0, %entry ], [ %added, %last ]
          %kept = phi i32 [ 0, %entry ], [ {{left}}, %last ]
          %p = getelementptr i32, ptr %numbers, i64 %i
          %x = load i32, ptr %p, align 4
          %q = getelementptr i8, ptr %p, i64 1
          %b = load i8, ptr %q, align 1
          %y = zext i8 %b to i32
          {{each}}
          %wide = zext i32 %n to i64
          %odd = xor i64 %wide, 1
          br label %last
        last:
          {{atLast}}
          %tripled = mul i64 %sum, 3
          %added = add i64 %tripled, %odd
          %next = add i64 %i, 1
          %ends = icmp eq i64 %next, %count
          br i1 %ends, label %done, label %loop
        done:
          ret i64 %added
        }
        """;

    /// <summary>Runs the loop over the numbers, and gives what the last turn stored too.</summary>
    private static uint Check(CompiledProgram program, Func<uint, uint, uint, ulong, uint> each)
    {
        ulong sum = 0;
        uint kept = 0;
        foreach (uint x in s_numbers)
        {
            kept = each(x, (byte)(x >> 8), kept, sum);
            sum = (sum * 3) + (kept ^ 1UL);
        }

        uint stored = 0;
        fixed (uint* numbers = s_numbers)
        {
            Assert.Equal(sum, (ulong)program.Call<long>("run", (nint)numbers, (long)s_numbers.Length, unchecked((int)0x9000_0000), (nint)(&stored)));
        }

        return stored;
    }

    /// <summary>How many times a number is widened that is no constant and has not just been loaded.</summary>
    private static int WidenedAfterwards(CompiledProgram program)
    {
        var code = MethodCode.Of(program, "run");
        return code.Index().Count(at => at.Item == OpCodes.Conv_U8 && code[at.Index - 1] != OpCodes.Ldind_U1 && code[at.Index - 1] != OpCodes.Ldind_I4 &&
            !code[at.Index - 1].Name!.StartsWith("ldc.", StringComparison.Ordinal));
    }

    public static TheoryData<string, bool, Func<uint, uint, uint, ulong, uint>> Computations => new()
    {
        { "%n = add i32 %y, 7", true, static (_, y, _, _) => y + 7 },
        { "%n = add i32 %x, 7", false, static (x, _, _, _) => x + 7 },
        { "%n = add i32 %y, -1", false, static (_, y, _, _) => y - 1 },
        { "%s = lshr i32 %x, 1\n%n = add i32 %s, -2147483648", true, static (x, _, _, _) => (x >> 1) + 0x8000_0000 },
        { "%s = lshr i32 %x, 1\n%n = add i32 %s, -2147483647", false, static (x, _, _, _) => (x >> 1) + 0x8000_0001 },
        { "%s = lshr i32 %x, 16\n%n = mul i32 %s, 65537", true, static (x, _, _, _) => (x >> 16) * 65537 },
        { "%s = lshr i32 %x, 16\n%n = mul i32 %s, 65538", false, static (x, _, _, _) => (x >> 16) * 65538 },
        { "%s = lshr i32 %x, 4\n%n = shl i32 %s, 4", true, static (x, _, _, _) => x & ~15u },
        { "%s = lshr i32 %x, 4\n%n = shl i32 %s, 5", false, static (x, _, _, _) => x >> 4 << 5 },
        { "%n = lshr i32 %x, 3", true, static (x, _, _, _) => x >> 3 },
        { "%n = ashr i32 %x, 3", false, static (x, _, _, _) => (uint)((int)x >> 3) },
        { "%n = sub i32 %y, 3", false, static (_, y, _, _) => y - 3 },
        { "%n = and i32 %x, %y", true, static (x, y, _, _) => x & y },
        { "%n = and i32 %x, 4095", true, static (x, _, _, _) => x & 4095 },
        { "%n = and i32 %x, -8", true, static (x, _, _, _) => x & ~7u },
        { "%n = or i32 %x, -2147483648", true, static (x, _, _, _) => x | 0x8000_0000 },
        { "%n = xor i32 %x, -1", true, static (x, _, _, _) => ~x },
        { "%c = icmp slt i32 %x, 100\n%n = select i1 %c, i32 %x, i32 %y", true, static (x, y, _, _) => (int)x < 100 ? x : y },
        { "%c = icmp ult i32 %x, 100\n%n = select i1 %c, i32 %x, i32 undef", true, static (x, _, _, _) => x < 100 ? x : 0 },

        // A count that a mask keeps small, and one that nothing does
        { "%m = add i32 %kept, %y\n%n = and i32 %m, 7", true, static (_, y, kept, _) => (kept + y) & 7 },
        { "%n = add i32 %kept, %y", false, static (_, y, kept, _) => kept + y },

        // What had 64 bits before
        { "%h = lshr i64 %sum, 40\n%t = trunc i64 %h to i32\n%n = add i32 %t, 1", true, static (_, _, _, sum) => (uint)(sum >> 40) + 1 },
        { "%h = lshr i64 %sum, 32\n%t = trunc i64 %h to i32\n%n = or i32 %t, 1", true, static (_, _, _, sum) => (uint)(sum >> 32) | 1 },
        { "%h = lshr i64 %sum, 31\n%t = trunc i64 %h to i32\n%n = or i32 %t, 1", false, static (_, _, _, sum) => (uint)(sum >> 31) | 1 },
        { "%s = lshr i32 %x, 2\n%u = zext i32 %s to i64\n%t = trunc i64 %u to i32\n%n = add i32 %t, 1", true, static (x, _, _, _) => (x >> 2) + 1 },

        // What would have to be widened instead
        { "%s = call i32 @llvm.bswap.i32(i32 %x)\n%n = lshr i32 %s, 1", false, static (x, _, _, _) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(x) >> 1 },
        { "%n = or i32 %x, %given", false, static (x, _, _, _) => x | 0x9000_0000 },
    };

    [Theory]
    [MemberData(nameof(Computations))]
    public void ANumberIsComputedWideIfItStaysSmall(string each, bool isWide, Func<uint, uint, uint, ulong, uint> expected)
    {
        using var program = Build(Loop(each));
        Check(program, expected);

        Assert.Equal(isWide ? 0 : 1, WidenedAfterwards(program));
    }

    /// <summary>An access to an element widens its index itself on Arm64: nothing is gained there, but for an address that is held, or an entry of which a part is read.</summary>
    [Theory]
    [InlineData("i32", "", false)]
    [InlineData("i64", "", true)]
    [InlineData("i32", "%h = getelementptr i8, ptr %e, i64 4\nstore ptr %h, ptr %to, align 8", true)]
    [InlineData("i32", "%m = mul i64 %j, %j\nstore i64 %m, ptr %to, align 8", true)]
    public void AnIndexIsWidenedByTheAccess(string element, string other, bool isWide)
    {
        using var program = Build(Loop($"""
            %s = lshr i32 %x, 28
            %j = zext i32 %s to i64
            %e = getelementptr {element}, ptr @masks, i64 %j
            {other}
            %n = load i32, ptr %e, align 4
            """));
        ulong stored = 0, sum = 0;
        foreach (uint x in s_numbers)
        {
            sum = (sum * 3) + ((uint)((1UL << (int)((x >> 28) * (element == "i32" ? 1u : 2u))) - 1) ^ 1UL);
        }

        fixed (uint* numbers = s_numbers)
        {
            Assert.Equal(sum, (ulong)program.Call<long>("run", (nint)numbers, (long)s_numbers.Length, 0, (nint)(&stored)));
        }

        Assert.Equal(isWide ? 0 : 1, MethodCode.Of(program, "run").CountOf(OpCodes.Shr_Un, OpCodes.Conv_U8));
    }

    /// <summary>What needs 32 bits takes the lower half: a store, a comparison with the sign, a call, and a number that could get too large.</summary>
    [Theory]
    [InlineData("%r = sub i32 %n, 10", 0x7FFF_FFFF)]
    [InlineData("%c = icmp slt i32 %n, 0\n%r = select i1 %c, i32 -3, i32 4", 0xFFFF_FFFD)]
    [InlineData("%r = call i32 @llvm.bswap.i32(i32 %n)", 0x0900_0080)]
    [InlineData("%s = mul i32 %n, 3\n%r = ashr i32 %s, 1", 0xC000_000D)]
    public void WhatElseTakesTheNumberHasItsLowerHalf(string other, uint last)
    {
        // (the last number is 0x80000009 then)
        using var program = Build(Loop($"%n = or i32 %x, 9\n{other}\nstore i32 %r, ptr %to, align 4"));
        Assert.Equal(last, Check(program, static (x, _, _, _) => x | 9));
        Assert.Equal(0, WidenedAfterwards(program));
    }

    /// <summary>So are as many of the lowest bits of a number as a table of the program has a mask for, which are one operation.</summary>
    [Fact]
    public void TheLowestBitsByATableAreTakenWide()
    {
        string narrow = Loop("""
            %c = and i32 %y, 31
            %j = zext i32 %c to i64
            %e = getelementptr i32, ptr @masks, i64 %j
            %m = load i32, ptr %e, align 4
            %n = and i32 %x, %m
            """, "0");
        string wide = narrow.Replace("%n = and i32 %x, %m", "%x64 = zext i32 %x to i64\n%m64 = zext i32 %m to i64", StringComparison.Ordinal).Replace(
            "%wide = zext i32 %n to i64", "%wide = and i64 %x64, %m64", StringComparison.Ordinal);
        using var program = Build(narrow + "\n" + wide.Replace("@run", "@whole", StringComparison.Ordinal));
        Check(program, static (x, y, _, _) => x & (uint)((1UL << (int)(y & 31)) - 1));
        Assert.Equal(MethodCode.Of(program, "whole"), MethodCode.Of(program, "run"));
    }

    /// <summary>A mask that keeps the highest bits has ones above them: x64 has no constant of 32 bits for zeros there, and the number has them itself.</summary>
    [Fact]
    public void AMaskOfTheHighestBitsHasItsSign()
    {
        string narrow = Loop("%n = and i32 %x, -8", "0");
        string wide = narrow.Replace("%n = and i32 %x, -8", "%x64 = zext i32 %x to i64", StringComparison.Ordinal).Replace("%wide = zext i32 %n to i64", "%wide = and i64 %x64, -8", StringComparison.Ordinal);
        using var program = Build(narrow + "\n" + wide.Replace("@run", "@whole", StringComparison.Ordinal));
        Check(program, static (x, _, _, _) => x & ~7u);
        Assert.Equal(MethodCode.Of(program, "whole"), MethodCode.Of(program, "run"));
    }

    /// <summary>Of two constants none has zeros above that take the other's sign away. (Clang computes such a mask itself, other programs may not.)</summary>
    [Fact]
    public void TwoConstantsHaveNoSign()
    {
        using var program = Build(Loop("%n = and i32 -1, -2"));
        Check(program, static (_, _, _, _) => 0xFFFF_FFFE);
    }

    /// <summary>A constant whose value the linker knows first has to be widened as any other number.</summary>
    [Fact]
    public void AnAddressIsNoNumberThatIsKnown()
    {
        using var program = Build(Loop("%n = or i32 %x, ptrtoint (ptr @place to i32)") + "\n@place = global i32 0\n");
        uint address = (uint)(program.Base + program.AddressOf("place"));
        Check(program, (x, _, _, _) => x | address);
    }

    /// <summary>
    /// The number of a function in 32 bits, as <c>call_indirect</c> of WebAssembly with 64-bit addresses takes it, is the lower half of an address of the host: the other half is
    /// put back where the number is widened for the call, so that is left there.
    /// </summary>
    [Fact]
    public void TheLowerHalfOfAFunctionsAddressIsWidenedForTheCall()
    {
        static string Call(int i, string of) => $"""
              %w{i} = zext i32 %f to i64
              %p{i} = inttoptr i64 %w{i} to ptr
              %r{i} = call i32 %p{i}(i32 {of})
            """;
        using var program = Build($$"""
            define internal i32 @one(i32 %x) {
              %y = add i32 %x, 1
              ret i32 %y
            }
            define internal i32 @two(i32 %x) {
              %y = mul i32 %x, 3
              ret i32 %y
            }
            define i32 @run(i32 %count) {
            entry:
              br label %loop
            loop:
              %i = phi i32 [ 0, %entry ], [ %next, %last ]
              %sum = phi i32 [ 0, %entry ], [ %r3, %last ]
              %odd = and i32 %i, 1
              %is = icmp eq i32 %odd, 0
              br i1 %is, label %even, label %other
            even:
              %a = ptrtoint ptr @one to i64
              %f1 = trunc i64 %a to i32
              br label %last
            other:
              %b = ptrtoint ptr @two to i64
              %f2 = trunc i64 %b to i32
              br label %last
            last:
              %f = phi i32 [ %f1, %even ], [ %f2, %other ]
            {{Call(1, "%sum")}}
            {{Call(2, "%r1")}}
            {{Call(3, "%r2")}}
              %next = add i32 %i, 1
              %ends = icmp eq i32 %next, %count
              br i1 %ends, label %done, label %loop
            done:
              ret i32 %r3
            }
            """);
        Assert.Equal(((3 * 27) + 3) * 27, program.Call<int>("run", 4));
    }

    /// <summary>Without a loop, nothing is gained that is worth other registers, however often the number is widened.</summary>
    [Fact]
    public void WhatRunsOnceIsLeft()
    {
        using var program = Build("""
            define i64 @run(ptr %p) {
              %x = load i32, ptr %p, align 4
              %n = lshr i32 %x, 3
              %wide = zext i32 %n to i64
              %odd = xor i64 %wide, 1
              %m = lshr i32 %n, 1
              %more = zext i32 %m to i64
              %both = mul i64 %odd, %more
              ret i64 %both
            }
            """);
        uint x = uint.MaxValue;
        Assert.Equal(((x >> 3) ^ 1L) * (x >> 4), program.Call<long>("run", (nint)(&x)));
        Assert.Equal(2, WidenedAfterwards(program));
    }

    /// <summary>Another phi that takes a number needs a copy of the lower half in each turn, which is no better than a widening.</summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("%other = phi i32 [ %x, %loop ]\nstore i32 %other, ptr %to, align 4", false)]
    public void ACopyForAnotherPhiCostsAsMuch(string atLast, bool isWide)
    {
        using var program = Build(Loop("%n = or i32 %kept, 8", "%x", atLast));
        uint before = 0;
        uint stored = Check(program, (x, _, _, _) => (before, before = x).Item1 | 8);
        Assert.Equal(isWide ? 0 : s_numbers[^1], stored);
        Assert.Equal(isWide ? 0 : 1, WidenedAfterwards(program));
    }

    /// <summary>A byte that is needed with 32 and with 64 bits is widened once, as it is loaded.</summary>
    [Fact]
    public void AByteIsHeldOnce()
    {
        static string Bytes(string name, bool isHeldOnce)
        {
            string Of32(string half) => isHeldOnce ? $"{half} = trunc i64 %z to i32" : "";
            return $$"""
                define i64 @{{name}}(ptr %p, i64 %count, i32 %limit) {
                entry:
                  br label %loop
                loop:
                  %i = phi i64 [ 0, %entry ], [ %next, %last ]
                  %sum = phi i64 [ 0, %entry ], [ %added, %last ]
                  %q = getelementptr i8, ptr %p, i64 %i
                  %b = load i8, ptr %q, align 1
                  {{(isHeldOnce ? "%z = zext i8 %b to i64" : "%y = zext i8 %b to i32")}}
                  {{Of32("%y")}}
                  %is = icmp slt i32 %y, %limit
                  br i1 %is, label %some, label %last
                some:
                  {{(isHeldOnce ? "" : "%z = zext i8 %b to i64")}}
                  {{Of32("%half")}}
                  %less = sub i32 {{(isHeldOnce ? "%half" : "%y")}}, %limit
                  %signed = sext i32 %less to i64
                  %both = mul i64 %signed, %z
                  br label %last
                last:
                  %more = phi i64 [ 1, %loop ], [ %both, %some ]
                  %added = add i64 %sum, %more
                  %next = add i64 %i, 1
                  %ends = icmp eq i64 %next, %count
                  br i1 %ends, label %done, label %loop
                done:
                  ret i64 %added
                }
                """;
        }

        using var program = Build(Bytes("run", false) + "\n" + Bytes("whole", true));
        Assert.Equal(MethodCode.Of(program, "whole"), MethodCode.Of(program, "run"));

        byte[] bytes = [0, 1, 127, 128, 200, 255];
        fixed (byte* p = bytes)
        {
            foreach (string name in (string[])["run", "whole"])
            {
                Assert.Equal(bytes.Sum(static b => b < 150 ? (b - 150L) * b : 1), program.Call<long>(name, (nint)p, (long)bytes.Length, 150));
            }
        }
    }
}
