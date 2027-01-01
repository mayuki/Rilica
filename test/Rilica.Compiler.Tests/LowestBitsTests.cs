using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>As many of the lowest bits of a number as another number says are taken by one operation (<c>bzhi</c> of x64), whether the program computes a mask or looks one up.</summary>
public class LowestBitsTests
{
    private static readonly long[] s_numbers = [-1, 0, 1, 0x123456789ABCDEF0, -0x7654321012345678];

    private static CompiledProgram Build(string body, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{body}}
            """), "lowest.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>A table of masks: of no bits, of one, and so on.</summary>
    private static string Masks(int bits, int count, int wrongAt = -1) =>
        $"[{count} x i{bits}] [{string.Join(", ", Enumerable.Range(0, count).Select(i => $"i{bits} {(1L << i) - (i == wrongAt ? 2 : 1)}"))}]";

    private static int Operations(CompiledProgram program) => MethodCode.CallsOf(program, "run").Count(static name => name == "LowestBits");

    private static void Check(CompiledProgram program, int bits, int most)
    {
        foreach (long number in s_numbers)
        {
            for (int count = 0; count <= most; count++)
            {
                ulong mask = count == 64 ? ulong.MaxValue : (1UL << count) - 1;
                Assert.Equal((long)((ulong)number & mask & (ulong.MaxValue >> (64 - bits))), program.Call<long>("run", number, (long)count));
            }
        }
    }

    [Theory]
    [InlineData(64, "%ones = shl nsw i64 -1, %count\n%mask = xor i64 %ones, -1\n%r = and i64 %number, %mask")]
    [InlineData(64, "%ones = shl nsw i64 -1, %count\n%mask = xor i64 %ones, -1\n%r = and i64 %mask, %number")]
    [InlineData(64, "%one = shl nuw i64 1, %count\n%mask = add i64 %one, -1\n%r = and i64 %number, %mask")]
    [InlineData(32, "%ones = shl nsw i32 -1, %n\n%mask = xor i32 %ones, -1\n%cut = and i32 %x, %mask\n%r = zext i32 %cut to i64")]
    [InlineData(32, "%one = shl nuw i32 1, %n\n%mask = add i32 %one, -1\n%cut = and i32 %mask, %x\n%r = zext i32 %cut to i64")]
    [InlineData(32, "%ones = shl nsw i32 -1, %n\n%mask = xor i32 %ones, -1\n%wide = zext nneg i32 %mask to i64\n%r = and i64 %number, %wide")]
    public void AMaskIsNotComputed(int bits, string code)
    {
        foreach (var model in (AddressModel[])[AddressModel.Host, AddressModel.Isolated])
        {
            using var program = Build($$"""
                define i64 @run(i64 %number, i64 %count) {
                  %x = trunc i64 %number to i32
                  %n = trunc i64 %count to i32
                  {{code}}
                  ret i64 %r
                }
                """, model);
            Assert.Equal(1, Operations(program));
            Check(program, bits, bits - 1);
        }
    }

    /// <summary>Where there is no such instruction, it would be computed or looked up in each round otherwise (zlib's <c>inflate_fast</c>).</summary>
    [Theory]
    [InlineData("%ones = shl nsw i64 -1, %count\n%mask = xor i64 %ones, -1", "")]
    [InlineData("%place = getelementptr inbounds nuw i64, ptr @masks, i64 %count\n%mask = load i64, ptr %place, align 8", "")]
    [InlineData("%place = getelementptr inbounds nuw i32, ptr @narrow, i64 %count\n%half = load i32, ptr %place, align 4", "%mask = zext i32 %half to i64")]
    public void AMaskFromBeforeALoopIsNotMadeAnew(string before, string within)
    {
        using var program = Build($$"""
            @masks = constant {{Masks(64, 33)}}, align 8
            @narrow = constant {{Masks(32, 33)}}, align 4

            define i64 @run(i64 %number, i64 %count) {
            entry:
              {{before}}
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %rest = phi i64 [ %number, %entry ], [ %less, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
              {{within}}
              %bits = and i64 %rest, %mask
              %more = add i64 %sum, %bits
              %less = lshr i64 %rest, 1
              %next = add nuw nsw i64 %i, 1
              %end = icmp eq i64 %next, 3
              br i1 %end, label %done, label %loop
            done:
              ret i64 %more
            }
            """);

        // (the number, how many bits, and the mask, not the table of the masks)
        var operation = Assert.Single(MethodCode.MethodsOf(program, "run"), static called => called.Name == "LowestBits");
        Assert.Equal([typeof(long), typeof(long), typeof(long)], operation.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.Equal(0x78 + 0x3C + 0x1E, program.Call<long>("run", 0x12345678L, 7L));
    }

    [Theory]
    [InlineData(32, 32, "getelementptr inbounds nuw i32, ptr @masks, i64 %count")]
    [InlineData(32, 33, "getelementptr inbounds nuw [4 x i8], ptr @masks, i64 %count")]
    [InlineData(32, 17, "getelementptr inbounds [17 x i32], ptr @masks, i64 0, i64 %count")]
    [InlineData(64, 33, "getelementptr inbounds nuw i64, ptr @masks, i64 %count")]
    public void AMaskIsNotLookedUp(int size, int masks, string entry)
    {
        foreach (bool isOfAnother in (bool[])[false, true])
        {
            string cut = size == 64 ? "%r = and i64 %mask, %number" : "%wide = zext i32 %mask to i64\n%r = and i64 %number, %wide";
            using var program = CompiledProgram.Build(
                [
                    .. ((string[])[$"@masks = {(isOfAnother ? $"external constant [{masks} x i{size}]" : $"constant {Masks(size, masks)}")}, align 8", .. isOfAnother ? (string[])[$"@masks = constant {Masks(size, masks)}, align 8"] : []])
                        .Select((table, i) => ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
                            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                            target triple = "aarch64-unknown-linux-musl"
                            {{table}}
                            {{(i > 0 ? "" : $$"""
                            define i64 @run(i64 %number, i64 %count) {
                              %entry = {{entry}}
                              %mask = load i{{size}}, ptr %entry, align 4
                              {{cut}}
                              ret i64 %r
                            }
                            """)}}
                            """), $"lowest{i}.ll")),
                ],
                new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
            Assert.Equal(1, Operations(program));
            Check(program, 64, masks - 1);
        }
    }

    /// <summary>The JIT leaves out what cuts the count of a shift, but .NET 10's only if it is in no local.</summary>
    [Theory]
    [InlineData("%n = and i64 %count, 63\n%ones = shl nsw i64 -1, %n")]
    [InlineData("%half = trunc i64 %count to i32\n%cut = and i32 %half, 63\n%n = zext nneg i32 %cut to i64\n%ones = shl nsw i64 -1, %n")]
    [InlineData("%byte = trunc i64 %count to i8\n%n = zext i8 %byte to i64\n%ones = shl nsw i64 -1, %n")]
    public void ACountThatIsCutIsInNoLocal(string code)
    {
        using var program = Build($$"""
            define i64 @run(i64 %number, i64 %count) {
              {{code}}
              %mask = xor i64 %ones, -1
              %r = and i64 %number, %mask
              ret i64 %r
            }
            """);
        Assert.Equal(1, Operations(program));
        Assert.Empty(MethodCode.LocalsOf(program, "run").Written);
        Check(program, 64, 63);
        if (!code.Contains("i8", StringComparison.Ordinal))
        {
            Assert.Equal(0x78, program.Call<long>("run", 0x12345678L, 64L + 7));
        }
    }

    [Fact]
    public void ACountWithOtherUsesIsNotComputedTwice()
    {
        using var program = Build("""
            define i64 @run(i64 %number, i64 %count) {
              %n = and i64 %count, 63
              %ones = shl nsw i64 -1, %n
              %mask = xor i64 %ones, -1
              %cut = and i64 %number, %mask
              %r = add i64 %cut, %n
              ret i64 %r
            }
            """);
        Assert.Equal(1, Operations(program));
        Assert.Single(MethodCode.Of(program, "run"), static op => op == OpCodes.And);
        Assert.Equal(0x78 + 7, program.Call<long>("run", 0x12345678L, 64L + 7));
    }

    /// <summary>A table that masks are looked up in by each round of a loop has its address from before the loop, as other tables have (<see cref="TablesBeforeLoopsTests"/>).</summary>
    [Fact]
    public void TheTableOfALoopIsFoundBeforeIt()
    {
        using var program = Build($$"""
            @masks = constant {{Masks(64, 33)}}, align 8

            define i64 @run(i64 %number, i64 %count) {
            entry:
              br label %loop
            loop:
              %n = phi i64 [ %count, %entry ], [ %next, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
              %place = getelementptr inbounds nuw i64, ptr @masks, i64 %n
              %mask = load i64, ptr %place, align 8
              %bits = and i64 %number, %mask
              %more = add i64 %sum, %bits
              %next = add nsw i64 %n, -1
              %end = icmp eq i64 %n, 0
              br i1 %end, label %done, label %loop
            done:
              ret i64 %more
            }
            """);
        Assert.Equal(1, Operations(program));

        // (the code asks for the processor where the address is computed, and twice where it is used)
        Assert.Equal(3, MethodCode.CallsOf(program, "run").Count(static name => name == "get_IsSupported"));
        Assert.Equal(0x78 + 0x38 + 0x18 + 8, program.Call<long>("run", 0x12345678L, 7L));
    }

    [Fact]
    public void AMaskIsNotLookedUpForThirtyTwoBits()
    {
        using var program = Build($$"""
            @masks = internal unnamed_addr constant {{Masks(32, 33)}}, align 4
            define i64 @run(i64 %number, i64 %count) {
              %x = trunc i64 %number to i32
              %entry = getelementptr inbounds nuw i32, ptr @masks, i64 %count
              %mask = load i32, ptr %entry, align 4
              %cut = and i32 %mask, %x
              %r = zext i32 %cut to i64
              ret i64 %r
            }
            """);
        Assert.Equal(1, Operations(program));
        Check(program, 32, 32);
    }

    [Theory]
    [InlineData("internal constant", 32, 5, 0, "load")]
    [InlineData("internal constant", 32, -1, 1, "load")]
    [InlineData("internal constant", 32, -1, 0, "load volatile")]
    [InlineData("internal constant", 40, -1, 0, "load")]
    [InlineData("global", 32, -1, 0, "load")]
    public void AnotherTableIsRead(string kind, int masks, int wrongAt, int first, string load)
    {
        // (a wrong mask, one that does not begin at the first entry, a volatile one, one with entries past 32 bits, one that the program may write)
        using var program = Build($$"""
            @masks = {{kind}} {{Masks(64, masks, wrongAt)}}, align 8
            define i64 @run(i64 %number, i64 %count) {
              %table = getelementptr inbounds i64, ptr @masks, i64 {{first}}
              %entry = getelementptr inbounds i64, ptr %table, i64 %count
              %mask = {{load}} i64, ptr %entry, align 8
              %r = and i64 %number, %mask
              ret i64 %r
            }
            """);
        Assert.Equal(0, Operations(program));
        foreach (int count in (int[])[0, 1, 5, 6, 30])
        {
            long mask = (1L << (count + first)) - (count + first == wrongAt ? 2 : 1);
            Assert.Equal(-1 & mask, program.Call<long>("run", -1L, (long)count));
        }
    }

    [Theory]
    [InlineData("%ones = shl i64 -2, %count\n%mask = xor i64 %ones, -1\n%r = and i64 %number, %mask")]
    [InlineData("%one = shl i64 2, %count\n%mask = add i64 %one, -1\n%r = and i64 %number, %mask")]
    [InlineData("%one = shl i64 1, %count\n%mask = add i64 %one, -2\n%r = and i64 %number, %mask")]
    [InlineData("%ones = shl i64 -1, %count\n%mask = xor i64 %ones, 1\n%r = and i64 %number, %mask")]
    public void AnotherMaskIsComputed(string code)
    {
        using var program = Build($$"""
            define i64 @run(i64 %number, i64 %count) {
              {{code}}
              ret i64 %r
            }
            """);
        Assert.Equal(0, Operations(program));
    }

    [Fact]
    public void AMaskIsStillComputedForWhatElseTakesIt()
    {
        using var program = Build("""
            define i64 @run(i64 %number, i64 %count) {
              %ones = shl nsw i64 -1, %count
              %mask = xor i64 %ones, -1
              %cut = and i64 %number, %mask
              %r = add i64 %cut, %mask
              ret i64 %r
            }
            """);
        Assert.Equal(1, Operations(program));
        Assert.Equal((0x1234 & 0xff) + 0xff, program.Call<long>("run", 0x1234L, 8L));
    }
}
