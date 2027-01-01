using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A place of 32 bits that is widened to 64 in its own block, and is used as it is too, is held only once (<c>WidenedWhereMade</c>), if that costs nothing.
/// </summary>
public unsafe class WidenedWhereMadeTests
{
    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{functions}}
            """), "wide.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>
    /// Takes a place from a table, and if it is not below a limit, notes it and loads from there: a candidate of a compressor's match finder. What needs 32 bits takes the
    /// place, or the lower half of what it is widened to. Some more numbers are held all the time.
    /// </summary>
    private static string Candidate(string name, string place, bool takesLowerHalf, int more = 0)
    {
        string Lower(string half) => takesLowerHalf ? $"{half} = trunc i64 %wide to i32" : "";
        string Half(string half) => takesLowerHalf ? half : "%place";
        string parameters = string.Concat(Enumerable.Range(0, more).Select(static i => $", i32 %more{i}"));
        string sums = string.Concat(Enumerable.Range(0, more).Select(static i => $"%sum{i + 1} = xor i32 %sum{i}, %more{i}\n  "));
        return $$"""
            define i32 @{{name}}(ptr %table, i64 %at, i32 %limit, ptr %base, ptr %to{{parameters}}) {
              br label %start
            start:
              %p = getelementptr i32, ptr %table, i64 %at
              %loaded = load i32, ptr %p, align 4
              {{place}}
              %wide = zext i32 %place to i64
              %q = getelementptr i8, ptr %base, i64 %wide
              {{Lower("%first")}}
              %below = icmp ult i32 {{Half("%first")}}, %limit
              br i1 %below, label %none, label %some
            some:
              {{Lower("%second")}}
              store i32 {{Half("%second")}}, ptr %to, align 4
              %found = load i8, ptr %q, align 1
              %is = icmp eq i8 %found, 0
              br i1 %is, label %none, label %again
            again:
              %r = getelementptr i16, ptr %base, i64 %wide
              %two = load i16, ptr %r, align 1
              %number = zext i16 %two to i32
              br label %none
            none:
              %sum0 = phi i32 [ -1, %start ], [ 0, %some ], [ %number, %again ]
              {{sums}}ret i32 %sum{{more}}
            }
            """;
    }

    [Theory]
    [InlineData("%place = or i32 %loaded, 0", false)]
    [InlineData("%place = and i32 %loaded, 7", true)]
    [InlineData("%place = and i32 %loaded, -8", false)]
    [InlineData("%place = add i32 %loaded, 1", false)]
    [InlineData("", true)]
    public void APlaceIsHeldOnceWhereTheJitKnowsItsUpperHalf(string place, bool isHeldOnce)
    {
        string Named(string code) => place.Length > 0 ? code : code.Replace("%loaded", "%place", StringComparison.Ordinal);
        using var program = Build(Named(Candidate("halves", place, true)) + "\n" + Named(Candidate("whole", place, false)));
        Assert.Equal(isHeldOnce, MethodCode.Of(program, "halves").SequenceEqual(MethodCode.Of(program, "whole")));

        uint[] table = [2, 5, 9];
        byte[] bytes = [0, 0, 0, 7, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22];
        fixed (uint* from = table)
        fixed (byte* at = bytes)
        {
            for (int i = 0; i < table.Length; i++)
            {
                uint expected = place switch
                {
                    _ when place.Contains("add") => table[i] + 1,
                    _ when place.Contains(", 7") => table[i] & 7,
                    _ when place.Contains("-8") => table[i] & ~7u,
                    _ => table[i],
                };
                foreach (string function in (string[])["halves", "whole"])
                {
                    uint noted = 77;
                    int result = program.Call<int>(function, (nint)from, (long)i, 3, (nint)at, (nint)(&noted));
                    Assert.Equal(expected < 3 ? (-1, 77u) : (bytes[expected] == 0 ? 0 : bytes[2 * expected] | (bytes[(2 * expected) + 1] << 8), expected), (result, noted));
                }
            }
        }
    }

    /// <summary>The upper half of a place is 0 and not its sign: the limit is compared without one, and the address is 2 GiB and more behind the base.</summary>
    [Fact]
    public void APlaceHasNoSign()
    {
        using var program = Build(Candidate("whole", "%place = and i32 %loaded, -1", false) + "\n" + Candidate("loaded", "", false).Replace("%loaded", "%place", StringComparison.Ordinal));
        uint far = 0x9000_0000;

        // (the second load would be as many bytes further on once more, and is not made after a 0)
        byte[] bytes = [1, 0, 1];
        fixed (byte* at = bytes)
        {
            foreach (string function in (string[])["whole", "loaded"])
            {
                uint noted = 0;
                Assert.Equal(0, program.Call<int>(function, (nint)(&far), 0L, 3, (nint)at - (nint)far + 1, (nint)(&noted)));
                Assert.Equal(far, noted);
                Assert.Equal(-1, program.Call<int>(function, (nint)(&far), 0L, -1, (nint)at, (nint)(&noted)));
            }
        }
    }

    /// <summary>Where the registers are not enough for what is held besides, this saves none, and changes which values are in the frame.</summary>
    [Theory]
    [InlineData(8, true)]
    [InlineData(16, false)]
    public void APlaceIsLeftWhereMuchElseIsHeld(int more, bool isHeldOnce)
    {
        const string Place = "%place = and i32 %loaded, 7";
        using var program = Build(Candidate("halves", Place, true, more) + "\n" + Candidate("whole", Place, false, more));
        Assert.Equal(isHeldOnce, MethodCode.Of(program, "halves").SequenceEqual(MethodCode.Of(program, "whole")));
    }
}
