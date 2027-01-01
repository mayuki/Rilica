using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>The differences of two rows of four bytes and of the next four are computed as eight (<c>AdjacentDifferences</c>), and numbers that are widened and shifted by all their bits.</summary>
public class AdjacentDifferenceTests
{
    private static CompiledProgram Build(string functions) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            declare void @llvm.lifetime.start.p0(ptr)
            """ + "\n" + functions), "differences.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>The differences %d and %e of four bytes at two places of %p and %q each, as numbers of some bits.</summary>
    private static string Rows(int bits, (int P, int Q) first, (int P, int Q) second, string between = "") => $"""
        %p1 = getelementptr i8, ptr %p, i64 {first.P}
        %q1 = getelementptr i8, ptr %q, i64 {first.Q}
        %a = load <4 x i8>, ptr %p1, align 1
        %b = load <4 x i8>, ptr %q1, align 1
        %wa = zext <4 x i8> %a to <4 x i{bits}>
        %wb = zext <4 x i8> %b to <4 x i{bits}>
        %d = sub <4 x i{bits}> %wa, %wb
        {between}
        %p2 = getelementptr i8, ptr %p, i64 {second.P}
        %q2 = getelementptr i8, ptr %q, i64 {second.Q}
        %f = load <4 x i8>, ptr %p2, align 1
        %g = load <4 x i8>, ptr %q2, align 1
        %wf = zext <4 x i8> %f to <4 x i{bits}>
        %wg = zext <4 x i8> %g to <4 x i{bits}>
        %e = sub <4 x i{bits}> %wf, %wg
        """;

    /// <summary>Where the rows are, what is between them, and whether all eight are computed at once.</summary>
    public static TheoryData<int, int, int, int, string, bool> Places => new()
    {
        { 0, 0, 4, 4, "", true },
        { 4, 4, 0, 0, "", true },
        { 3, 9, 7, 13, "", true },
        { 8, 2, 4, -2, "", true },

        // Not next to each other, or not in both
        { 0, 0, 3, 3, "", false },
        { 0, 0, 8, 8, "", false },
        { 0, 0, 4, 0, "", false },
        { 0, 4, 4, 0, "", false },

        // What is written between them may be what is loaded, and a function may end before the second is loaded
        { 0, 0, 4, 4, "%x = getelementptr i8, ptr %p, i64 5\nstore i8 77, ptr %x, align 1", false },
        { 0, 0, 4, 4, "%x = load volatile i8, ptr %p, align 1", false },
        { 0, 0, 4, 4, "%x = sdiv i32 5, %n", false },
        { 0, 0, 4, 4, "%x = add i32 5, %n", true },
    };

    [Theory]
    [MemberData(nameof(Places))]
    public unsafe void TwoRows(int p1, int q1, int p2, int q2, string between, bool isJoined)
    {
        byte* to = stackalloc byte[32];
        foreach (int bits in (ReadOnlySpan<int>)[16, 32])
        {
            using var program = Build($$"""
                define void @run(ptr %p, ptr %q, ptr %to, i32 %n) {
                {{Rows(bits, (p1, q1), (p2, q2), between)}}
                  store <4 x i{{bits}}> %d, ptr %to, align 1
                  %to2 = getelementptr i8, ptr %to, i64 {{bits / 2}}
                  store <4 x i{{bits}}> %e, ptr %to2, align 1
                  ret void
                }
                """);

            byte[] p = [.. Enumerable.Range(0, 40).Select(static i => (byte)(i * 83))], q = [.. Enumerable.Range(0, 40).Select(static i => (byte)(255 - (i * 57)))];
            fixed (byte* fromP = p, fromQ = q)
            {
                program.Call("run", (nint)(fromP + 8), (nint)(fromQ + 8), (nint)to, 3);
            }

            // (what is written between them is one of the second four)
            for (int i = 0; i < 8; i++)
            {
                int expected = i < 4 ? p[8 + p1 + i] - q[8 + q1 + i] : p[8 + p2 + i - 4] - q[8 + q2 + i - 4];
                Assert.Equal(expected, bits == 16 ? ((short*)to)[i] : ((int*)to)[i]);
            }

            Assert.Equal(isJoined ? 1 : 2, MethodCode.CallsOf(program, "run").Count(static name => name.Contains("Subtract", StringComparison.Ordinal)));
        }
    }

    /// <summary>As x264 compares blocks: the other four are the upper halves of the numbers.</summary>
    [Fact]
    public unsafe void InTheHalvesOfNumbers()
    {
        using var program = Build($$"""
            define void @run(ptr %p, ptr %q, ptr %to) {
            {{Rows(32, (0, 0), (4, 4))}}
              %s = shl <4 x i32> %e, splat (i32 16)
              %r = add <4 x i32> %s, %d
              store <4 x i32> %r, ptr %to, align 1
              ret void
            }
            """);
        byte[] p = [0, 255, 7, 200, 0, 255, 9, 1], q = [255, 0, 7, 100, 255, 0, 200, 1];
        int* to = stackalloc int[4];
        fixed (byte* fromP = p, fromQ = q)
        {
            program.Call("run", (nint)fromP, (nint)fromQ, (nint)to);
        }

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(((p[i + 4] - q[i + 4]) << 16) + (p[i] - q[i]), to[i]);
        }
    }

    /// <summary>What else takes a byte needs it by itself.</summary>
    [Fact]
    public unsafe void BytesThatAreUsedAgain()
    {
        using var program = Build($$"""
            define i32 @run(ptr %p, ptr %q) {
            {{Rows(32, (0, 0), (4, 4))}}
              %r = add <4 x i32> %e, %d
              %t = add <4 x i32> %r, %wf
              %u = extractelement <4 x i32> %t, i64 1
              ret i32 %u
            }
            """);
        byte[] p = [0, 255, 7, 200, 0, 254, 9, 1], q = [255, 3, 7, 100, 255, 1, 200, 1];
        fixed (byte* fromP = p, fromQ = q)
        {
            Assert.Equal(255 - 3 + 254 - 1 + 254, program.Call("run", (nint)fromP, (nint)fromQ));
        }
    }

    public static TheoryData<string, int, int, bool> Widenings => new()
    {
        { "sext", 8, 16, true }, { "zext", 8, 16, true }, { "sext", 16, 32, true }, { "zext", 16, 32, true }, { "sext", 32, 64, true }, { "zext", 32, 64, true },
        { "sext", 16, 32, false }, { "zext", 8, 16, false },
    };

    /// <summary>Numbers that are widened and shifted by as many bits as they had, of a whole vector or of its upper half.</summary>
    [Theory]
    [MemberData(nameof(Widenings))]
    public unsafe void ToTheUpperHalves(string widening, int from, int bits, bool isLower)
    {
        int count = 128 / bits;
        string mask = string.Join(", ", Enumerable.Range(isLower ? 0 : count, count).Select(static i => $"i32 {i}"));
        using var program = Build($$"""
            define void @run(ptr %p, ptr %to) {
              %v = load <{{2 * count}} x i{{from}}>, ptr %p, align 1
              %h = shufflevector <{{2 * count}} x i{{from}}> %v, <{{2 * count}} x i{{from}}> poison, <{{count}} x i32> <{{mask}}>
              %w = {{widening}} <{{count}} x i{{from}}> %h to <{{count}} x i{{bits}}>
              %s = shl <{{count}} x i{{bits}}> %w, splat (i{{bits}} {{from}})
              store <{{count}} x i{{bits}}> %s, ptr %to, align 1
              ret void
            }
            """);
        byte[] p = [.. Enumerable.Range(0, 16).Select(static i => (byte)((i * 83) + 129))];
        byte* to = stackalloc byte[16];
        fixed (byte* at = p)
        {
            program.Call("run", (nint)at, (nint)to);
        }

        int size = from / 8;
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(i / size % 2 == 0 ? 0 : p[(isLower ? 0 : 8) + (i / (2 * size) * size) + (i % size)], to[i]);
        }

        Assert.DoesNotContain(MethodCode.CallsOf(program, "run"), static name => name.Contains("Shift", StringComparison.Ordinal));
    }
}
