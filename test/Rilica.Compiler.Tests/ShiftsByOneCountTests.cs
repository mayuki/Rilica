using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Shifts of all elements of a vector by one count that is not a constant: the results, that the count stays in a register for vectors, and that it is
/// negated for a shift to the right (<c>ShiftsByOneCount</c>) where the count is, and not in the loop that shifts.
/// </summary>
public unsafe class ShiftsByOneCountTests
{
    /// <summary>A function that shifts the elements of a row of vectors by <c>%by</c>, which it puts into a vector before the loop.</summary>
    private static CompiledProgram Build(string shift, int bits, int count) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define void @run(ptr %from, ptr %to, i64 %n, i64 %number) {
            entry:
              %by = {{(bits == 64 ? "add i64 %number, 0" : $"trunc i64 %number to i{bits}")}}
              %one = insertelement <{{count}} x i{{bits}}> poison, i{{bits}} %by, i64 0
              %all = shufflevector <{{count}} x i{{bits}}> %one, <{{count}} x i{{bits}}> poison, <{{count}} x i32> zeroinitializer
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %p = getelementptr <{{count}} x i{{bits}}>, ptr %from, i64 %i
              %q = getelementptr <{{count}} x i{{bits}}>, ptr %to, i64 %i
              %v = load <{{count}} x i{{bits}}>, ptr %p, align 1
              %s = {{shift}} <{{count}} x i{{bits}}> %v, %all
              store <{{count}} x i{{bits}}> %s, ptr %q, align 1
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              ret void
            }
            """), "shifts.ll")],
        new CompiledProgram.Options
        {
            Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host),
            Compile = options => options.WidestVector = Math.Max(128, bits * count),
        });

    public static TheoryData<string, int, int> Shapes
    {
        get
        {
            var shapes = new TheoryData<string, int, int>();
            foreach (string shift in (string[])["shl", "lshr", "ashr"])
            {
                foreach (int bits in (int[])[8, 16, 32, 64])
                {
                    foreach (int all in (int[])[32, 64, 128, 256, 512])
                    {
                        if (all > bits)
                        {
                            shapes.Add(shift, bits, all / bits);
                        }
                    }
                }
            }

            return shapes;
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EachElementIsShifted(string shift, int bits, int count)
    {
        using var program = Build(shift, bits, count);
        Assert.Contains(shift switch { "shl" => "VectorShiftLeftByOne", "lshr" => "VectorShiftRightByOne", _ => "VectorShiftRightArithmeticByOne" }, MethodCode.CallsOf(program, "run"));
        Assert.Equal(shift == "shl" ? [] : [0], MethodCode.LoopsAroundCalls(program, "run", "op_Subtraction"));

        switch (bits)
        {
            case 8:
                Check<byte>(program, shift, count);
                break;
            case 16:
                Check<ushort>(program, shift, count);
                break;
            case 32:
                Check<uint>(program, shift, count);
                break;
            default:
                Check<ulong>(program, shift, count);
                break;
        }
    }

    /// <summary>Two shifts by a count that comes from a vector in the loop, whose negation is made once and right after it.</summary>
    [Fact]
    public void ACountOfEachRound()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"

                define void @run(ptr %from, ptr %to) {
                  %v = load <8 x i16>, ptr %from, align 1
                  %p = getelementptr i8, ptr %from, i64 16
                  %by = load i16, ptr %p, align 1
                  %one = insertelement <8 x i16> poison, i16 %by, i64 0
                  %all = shufflevector <8 x i16> %one, <8 x i16> poison, <8 x i32> zeroinitializer
                  %l = lshr <8 x i16> %v, %all
                  %a = ashr <8 x i16> %v, %all
                  store <8 x i16> %l, ptr %to, align 1
                  %q = getelementptr i8, ptr %to, i64 16
                  store <8 x i16> %a, ptr %q, align 1
                  ret void
                }
                """), "shifts.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        Assert.Single(MethodCode.CallsOf(program, "run"), "op_Subtraction");
        short[] from = [0, 1, -1, short.MinValue, short.MaxValue, 1000, -1000, 5, 7], to = new short[16];
        fixed (short* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b);
        }

        Assert.Equal([.. from[..8].Select(static each => (short)((ushort)each >> 7)), .. from[..8].Select(static each => (short)(each >> 7))], to);
    }

    /// <summary>Elements that have less bits than those of the processor, whose upper bits hold something else.</summary>
    [Theory]
    [InlineData(24)]
    [InlineData(12)]
    [InlineData(7)]
    public void ElementsOfOtherWidths(int bits)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"

                define void @run(ptr %from, ptr %to, i32 %number) {
                  %w = load <4 x i32>, ptr %from, align 1
                  %v = trunc <4 x i32> %w to <4 x i{{bits}}>
                  %one = insertelement <4 x i32> poison, i32 %number, i64 0
                  %all = shufflevector <4 x i32> %one, <4 x i32> poison, <4 x i32> zeroinitializer
                  %some = trunc <4 x i32> %all to <4 x i{{bits}}>
                  %by = shufflevector <4 x i{{bits}}> %some, <4 x i{{bits}}> poison, <4 x i32> zeroinitializer
                  %l = shl <4 x i{{bits}}> %v, %by
                  %r = lshr <4 x i{{bits}}> %v, %by
                  %a = ashr <4 x i{{bits}}> %v, %by
                  %lw = zext <4 x i{{bits}}> %l to <4 x i32>
                  %rw = zext <4 x i{{bits}}> %r to <4 x i32>
                  %aw = sext <4 x i{{bits}}> %a to <4 x i32>
                  store <4 x i32> %lw, ptr %to, align 1
                  %p = getelementptr i8, ptr %to, i64 16
                  store <4 x i32> %rw, ptr %p, align 1
                  %q = getelementptr i8, ptr %to, i64 32
                  store <4 x i32> %aw, ptr %q, align 1
                  ret void
                }
                """), "shifts.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        int[] from = [-1, 0x12345678, 0x5a5a5a5a, 1], to = new int[12];
        for (int by = 0; by < bits; by++)
        {
            fixed (int* a = from, b = to)
            {
                program.Call("run", (nint)a, (nint)b, by | (-1 << bits));
            }

            int above = 32 - bits;
            Assert.Equal(from.Select(each => (int)((uint)(each << by << above) >> above)), to[..4]);
            Assert.Equal(from.Select(each => (int)((uint)(each << above) >> above >> by)), to[4..8]);
            Assert.Equal(from.Select(each => each << above >> above >> by), to[8..]);
        }
    }

    private static void Check<T>(CompiledProgram program, string shift, int count) where T : unmanaged, IBinaryInteger<T>
    {
        const int Rows = 6;
        int bits = 8 * sizeof(T);
        T[] from = new T[Rows * count], to = new T[Rows * count];
        new Random(7).NextBytes(MemoryMarshal.AsBytes(from.AsSpan()));
        (from[0], from[1]) = (T.AllBitsSet, T.One);
        for (int by = 0; by < bits; by++)
        {
            fixed (T* a = from, b = to)
            {
                // (the bits above those of an element are of no matter)
                program.Call("run", (nint)a, (nint)b, (long)Rows, bits == 64 ? by : (0x5a5aL << bits) + by);
            }

            for (int i = 0; i < from.Length; i++)
            {
                var sign = from[i] >>> (bits - 1) == T.Zero ? T.Zero : ~(T.AllBitsSet >>> by);
                Assert.Equal(shift switch { "shl" => from[i] << by, "lshr" => from[i] >>> by, _ => (from[i] >>> by) | sign }, to[i]);
            }
        }
    }
}
