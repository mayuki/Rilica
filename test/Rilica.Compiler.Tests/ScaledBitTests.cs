using System.Buffers.Binary;
using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Some bits of a number at another place: a part of 8, 16 or 32 bits that is shifted to the left, and an index into a table that is a part
/// of a number (<c>EmitCutAndShift</c> and <c>EmitScaledBits</c>).
/// </summary>
public unsafe class ScaledBitTests
{
    private static readonly ulong[] s_numbers =
        [0, 1, 0x7F, 0x80, 0xFF, 0x100, 0x7FFF, 0x8000, 0xFFFF, 0x7FFF_FFFF, 0x8000_0000, 0xFFFF_FFFF, 0x1_0000_0000, 0x0123_4567_89AB_CDEF, 0xFEDC_BA98_7654_3210, long.MaxValue, 1UL << 63, ulong.MaxValue];

    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                    target triple = "aarch64-unknown-linux-musl"

                    {functions}
                    """),
                "bits.ll"),
        ],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    [Theory]
    [InlineData(64, 1, 0x1FFFFFFFEUL, true)]
    [InlineData(64, 31, 0x7FFFFFFF80000000UL, true)]
    [InlineData(64, 1, 0x1FEUL, true)]
    [InlineData(64, 8, 0xFFFF00UL, true)]
    [InlineData(64, 8, 0xFFFFFFUL, true)]
    [InlineData(64, 1, 0xFFFFFFFEUL, false)]
    [InlineData(64, 33, 0xFFFFFFFE00000000UL, false)]
    [InlineData(64, 4, 0xFE0UL, false)]
    [InlineData(32, 1, 0x1FEUL, true)]
    [InlineData(32, 16, 0xFFFF0000UL, true)]
    [InlineData(32, 24, 0xFF000000UL, true)]
    [InlineData(32, 17, 0xFFFE0000UL, false)]
    public void ANumberCutAndShiftedIsAConversionAndAShift(int bits, int by, ulong mask, bool isConversion)
    {
        using var program = Build(
            $$"""
            define i{{bits}} @run(i{{bits}} %x) {
              %s = shl i{{bits}} %x, {{by}}
              %r = and i{{bits}} %s, {{(bits == 64 ? (long)mask : (int)mask)}}
              ret i{{bits}} %r
            }
            """);
        foreach (ulong x in s_numbers)
        {
            if (bits == 64)
            {
                Assert.Equal((x << by) & mask, (ulong)(long)program.Call("run", (long)x)!);
            }
            else
            {
                Assert.Equal(((uint)x << by) & (uint)mask, (uint)(int)program.Call("run", (int)x)!);
            }
        }

        Assert.Equal(!isConversion, MethodCode.Of(program, "run").Contains(OpCodes.And));
    }

    /// <summary>The third of several tables, or an entry of one that is read and written: the bits go to where the size of an entry puts them, once.</summary>
    [Theory]
    [InlineData(16, 0, 255)]
    [InlineData(16, 8, 255)]
    [InlineData(16, 1, 255)]
    [InlineData(32, 0, 255)]
    [InlineData(32, 8, 255)]
    [InlineData(32, 16, 255)]
    [InlineData(32, 24, 255)]
    [InlineData(32, 1, 255)]
    [InlineData(32, 5, 127)]
    [InlineData(32, 0, 511)]
    [InlineData(64, 0, 255)]
    [InlineData(64, 8, 255)]
    [InlineData(64, 24, 254)]
    [InlineData(64, 2, 511)]
    public void AnEntryOfATableIsFoundByBitsOfANumber(int size, int by, int mask)
    {
        string Look(string of, string index) => $$"""
              %h = lshr {{of}} %x, {{by}}
              %m = and {{of}} {{(by == 0 ? "%x" : "%h")}}, {{mask}}
            {{(of == "i64" ? "" : $"  %i = zext nneg {of} %m to i64")}}
              %p = getelementptr inbounds i{{size}}, ptr {{index}}, i64 {{(of == "i64" ? "%m" : "%i")}}
              %v = load i{{size}}, ptr %p, align {{size / 8}}
            """;
        string tables = $"[3 x [512 x i{size}]]";
        using var program = Build(
            string.Concat(new[] { "i32", "i64" }.Select(of => $$"""
                define i{{size}} @global_{{of}}({{of}} %x) {
                {{Look(of, $"getelementptr inbounds ({tables}, ptr @tables, i64 0, i64 2, i64 0)")}}
                  ret i{{size}} %v
                }

                define i{{size}} @given_{{of}}({{of}} %x, ptr %t) {
                  %third = getelementptr i8, ptr %t, i64 {{2 * 512 * size / 8}}
                {{Look(of, "%third")}}
                  ret i{{size}} %v
                }

                define i{{size}} @first_{{of}}({{of}} %x, ptr %t) {
                {{Look(of, "%t")}}
                  ret i{{size}} %v
                }

                define i{{size}} @count_{{of}}({{of}} %x, ptr %t) {
                {{Look(of, "%t")}}
                  %more = add i{{size}} %v, 1
                  store i{{size}} %more, ptr %p, align {{size / 8}}
                  ret i{{size}} %v
                }

                """)) +
            $$"""
            @tables = global {{tables}} zeroinitializer, align 8

            define ptr @where() {
              ret ptr @tables
            }
            """);
        byte* tablesAt = (byte*)(nint)program.Call("where")!;
        int bytes = size / 8;
        Span<byte> entry = stackalloc byte[8];
        for (int i = 0; i < 3 * 512; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(entry, Entry(i));
            entry[..bytes].CopyTo(new Span<byte>(tablesAt + (i * bytes), bytes));
        }

        foreach (ulong x in s_numbers)
        {
            Check("i32", (int)x, (int)((uint)x >> by) & mask);
            Check("i64", (long)x, (int)(x >> by) & mask);
        }

        // (a number times the size of an entry is what is left for the others, which is a part of an address on every processor)
        bool isOnce = (1 << by) >= bytes;
        Assert.All(["global_i32", "given_i32", "count_i32", "global_i64", "given_i64", "count_i64"], name => Assert.Equal(!isOnce, MethodCode.Of(program, name).Contains(OpCodes.Mul)));

        // (an entry that is only loaded, of a table at no constant distance, is scaled by the access, but for bits that are in place already)
        bool isInPlace = by > 0 && 1 << by == bytes;
        Assert.All(["first_i32", "first_i64"], name => Assert.Equal((!isInPlace, !isInPlace && by > 0), (MethodCode.Of(program, name).Contains(OpCodes.Mul), MethodCode.Of(program, name).Contains(OpCodes.Shr_Un))));

        void Check(string of, object x, int index)
        {
            Assert.Equal(Cut(Entry(1024 + index)), Cut(program.Call($"first_{of}", x, (nint)(tablesAt + (1024 * bytes)))));
            Assert.Equal(Cut(Entry(1024 + index)), Cut(program.Call($"global_{of}", x)));
            Assert.Equal(Cut(Entry(1024 + index)), Cut(program.Call($"given_{of}", x, (nint)tablesAt)));
            long before = Cut(program.Call($"count_{of}", x, (nint)tablesAt));
            Assert.Equal(Cut(before + 1), Cut(program.Call($"count_{of}", x, (nint)tablesAt)));
        }

        long Cut(object? value) => size switch { 16 => (short)Convert.ToInt64(value), 32 => (int)Convert.ToInt64(value), _ => Convert.ToInt64(value) };

        static long Entry(int i) => (i * 0x9E3779B97F4A7C1L) ^ i;
    }
}
