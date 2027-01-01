using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A place of 32 bits that is used with 64 behind a jump is widened where it is made (<c>WidenedWhereMade</c>), if that costs nothing there.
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
    /// Takes a place from a table, and if it is not below a limit, notes it and loads from there: a candidate of a compressor's match finder. The place is widened where it
    /// is made, or where it is used, in one block or in two.
    /// </summary>
    private static string Candidate(string name, string place, bool isWideAtOnce)
    {
        string first = isWideAtOnce ? "%first" : "%second", third = isWideAtOnce ? "%first" : "%third";
        return $$"""
            define i32 @{{name}}(ptr %table, i64 %at, i32 %limit, ptr %base, ptr %to) {
              %p = getelementptr i32, ptr %table, i64 %at
              %loaded = load i32, ptr %p, align 4
              {{place}}
              {{(isWideAtOnce ? "%first = zext i32 %place to i64" : "")}}
              %below = icmp ult i32 %place, %limit
              br i1 %below, label %none, label %some
            some:
              store i32 %place, ptr %to, align 4
              {{(isWideAtOnce ? "" : "%second = zext i32 %place to i64")}}
              %q = getelementptr i8, ptr %base, i64 {{first}}
              %found = load i8, ptr %q, align 1
              %is = icmp eq i8 %found, 0
              br i1 %is, label %none, label %again
            again:
              {{(isWideAtOnce ? "" : "%third = zext i32 %place to i64")}}
              %r = getelementptr i16, ptr %base, i64 {{third}}
              %two = load i16, ptr %r, align 1
              %number = zext i16 %two to i32
              br label %none
            none:
              %result = phi i32 [ -1, %0 ], [ 0, %some ], [ %number, %again ]
              ret i32 %result
            }
            """;
    }

    [Theory]
    [InlineData("%place = or i32 %loaded, 0", false)]
    [InlineData("%place = and i32 %loaded, 7", true)]
    [InlineData("%place = and i32 %loaded, -8", false)]
    [InlineData("%place = add i32 %loaded, 1", false)]
    [InlineData("", true)]
    public void APlaceIsWidenedOnceWhereTheJitKnowsIt(string place, bool isWideAtOnce)
    {
        string Named(string code) => place.Length > 0 ? code : code.Replace("%loaded", "%place", StringComparison.Ordinal);
        using var program = Build(Named(Candidate("once", place, true)) + "\n" + Named(Candidate("apart", place, false)));
        Assert.Equal(isWideAtOnce, MethodCode.Of(program, "once").SequenceEqual(MethodCode.Of(program, "apart")));

        uint[] table = [2, 5, 9, 0xFFFF_FFFF];
        byte[] bytes = [0, 0, 0, 7, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22];
        uint noted;
        fixed (uint* from = table)
        fixed (byte* at = bytes)
        {
            for (int i = 0; i < 3; i++)
            {
                uint expected = place switch
                {
                    _ when place.Contains("add") => table[i] + 1,
                    _ when place.Contains(", 7") => table[i] & 7,
                    _ when place.Contains("-8") => table[i] & ~7u,
                    _ => table[i],
                };
                foreach (string function in (string[])["once", "apart"])
                {
                    noted = 77;
                    int result = program.Call<int>(function, (nint)from, (long)i, 3, (nint)at, (nint)(&noted));
                    Assert.Equal(expected < 3 ? (-1, 77u) : (bytes[expected] == 0 ? 0 : bytes[2 * expected] | (bytes[(2 * expected) + 1] << 8), expected), (result, noted));
                }
            }

            // (and with no sign: 4 GiB less one behind the base, which is not there)
            Assert.Equal(-1, program.Call<int>("once", (nint)from, 0L, -1, (nint)at, (nint)(&noted)));
        }
    }
}
