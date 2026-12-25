using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Subtractions that stop at zero of unsigned shorts beside each other, which are made one of a vector where that does
/// the same (<c>SubtractionPacking</c>). Each shape is compiled as IR and compared with what the scalar code does, for
/// pointers of 32 bits in a memory of the program's own and for addresses of the host.
/// </summary>
public unsafe class SubtractionPackingTests
{
    private const string Wasm32 = """
        target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm32-unknown-unknown"

        """;

    private const string AArch64 = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private const string Declaration = "declare i32 @llvm.usub.sat.i32(i32, i32)\n";

    private static readonly uint[] s_amounts = [0, 1, 5, 32768, 65534, 65535, 65536, uint.MaxValue];

    private static CompiledProgram Build(string header, string ir, Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(header + Declaration + ir), "packing.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = header == AArch64 ? AddressModel.Host : AddressModel.Isolated,
            Compile = compile,
        });

    /// <summary>How many of a function's subtractions are of vectors.</summary>
    private static int VectorsOf(CompiledProgram program, string function) =>
        MethodCode.CallsOf(program, function).Count(static name => name == nameof(Vector128.SubtractSaturate));

    [Theory]
    [InlineData(Wasm32, "plain", 1)]
    [InlineData(Wasm32, "threads", 1)]
    [InlineData(Wasm32, "folded", 1)]
    [InlineData(Wasm32, "volatile", 0)]
    [InlineData(Wasm32, "volatileStore", 0)]
    [InlineData(Wasm32, "gap", 1)]
    [InlineData(Wasm32, "different", 0)]
    [InlineData(Wasm32, "shared", 1)]
    [InlineData(Wasm32, "wrap", 0)]
    [InlineData(AArch64, "plain", 1)]
    [InlineData(AArch64, "wrap", 1)]
    [InlineData(AArch64, "volatile", 0)]
    [InlineData(AArch64, "different", 0)]
    public void NeighborsOfOnePointerAreSubtractedFromAtOnce(string header, string shape, int vectors)
    {
        // Four, each through a pointer of its own that is so far before the end, one after the other
        var ir = new StringBuilder("define i32 @slide(ptr %end, i32 %by) {\n%advanced = getelementptr inbounds i8, ptr %end, i32 8\n");
        string end = shape == "folded" ? "%advanced" : "%end";
        for (int i = 1; i <= 4; i++)
        {
            // (gap: only the third and the fourth are neighbors. shared: the fourth is no part of them)
            int offset = -sizeof(ushort) * DistanceOf(shape, i);
            string amount = shape == "different" && i % 2 == 0 ? "5" : "%by";
            ir.AppendLine($$"""
                  %p{{i}} = getelementptr {{(shape == "wrap" ? "" : "inbounds")}} i8, ptr {{end}}, i32 {{offset}}
                  %v{{i}} = load {{(shape == "volatile" && i % 2 == 0 ? "volatile" : "")}} i16, ptr %p{{i}}, align 1
                  %x{{i}} = zext i16 %v{{i}} to i32
                  %y{{i}} = call i32 @llvm.usub.sat.i32(i32 %x{{i}}, i32 {{amount}})
                  %z{{i}} = trunc i32 %y{{i}} to i16
                  store {{(shape == "volatileStore" && i % 2 == 0 ? "volatile" : "")}} i16 %z{{i}}, ptr %p{{i}}, align 1
                """);
        }

        ir.AppendLine(shape == "shared" ? "ret i32 %x4 }" : "ret i32 0 }");
        using var program = Build(header, ir.ToString(), options =>
        {
            options.Atomics = shape == "threads";
            options.UnusedLowMemory = header == Wasm32 ? 4096 : null;
        });
        Assert.Equal(vectors, VectorsOf(program, "slide"));

        // Not aligned, with others before and after that stay as they are
        Span<ushort> before = [123, 7, 9, 77, 0, 32768, 65535, 456];
        foreach (uint by in s_amounts)
        {
            ushort[] expected = [.. before];
            for (int i = 1; i <= 4; i++)
            {
                Subtract(ref expected[7 - DistanceOf(shape, i)], shape == "different" && i % 2 == 0 ? 5 : by);
            }

            Assert.Equal(expected, Run(program, header == AArch64, before, 7 - (shape == "folded" ? 4 : 0), by, out int result));
            Assert.Equal(shape == "shared" ? 77 : 0, result);
        }

        // How many elements before the end the i-th is
        static int DistanceOf(string shape, int i) => shape == "gap" ? ((ReadOnlySpan<int>)[1, 3, 5, 6])[i - 1] : i;
    }

    /// <summary>
    /// The loop as clang 18 and clang 22 interleave two turns of it for AArch64: both addresses are computed from the
    /// number of the turn, in two ways, and the accesses of the two are mixed.
    /// </summary>
    [Theory]
    [InlineData(AArch64, "%near = getelementptr i8, ptr %last, i64 %a", "%far = getelementptr i8, ptr %last, i64 %c")]
    [InlineData(AArch64, "%q = getelementptr i8, ptr %end, i64 %a\n%near = getelementptr i8, ptr %q, i64 -2", "%r = getelementptr i8, ptr %end, i64 %a\n%far = getelementptr i8, ptr %r, i64 -4")]
    [InlineData(AArch64, "%near = getelementptr i16, ptr %last, i64 %back", "%far = getelementptr { i32, [4 x i16] }, ptr %last, i64 0, i32 1, i64 %other")]
    public void NeighborsWhoseAddressesAreComputedInTurnsAreSubtractedFromAtOnce(string header, string near, string far)
    {
        using var program = Build(header, $$"""
            define i32 @slide(ptr %end, i32 %by, i64 %count) {
            entry:
              %last = getelementptr i16, ptr %end, i64 -1
              br label %turn
            turn:
              %i = phi i64 [ 0, %entry ], [ %next, %turn ]
              %a = mul i64 %i, -2
              %b = xor i64 %i, -1
              %c = shl i64 %b, 1
              %back = sub i64 0, %i
              %other = sub i64 -3, %i
              {{near}}
              {{far}}
              %v = load i16, ptr %near, align 2
              %w = load i16, ptr %far, align 2
              %vx = zext i16 %v to i32
              %wx = zext i16 %w to i32
              %vy = call i32 @llvm.usub.sat.i32(i32 %vx, i32 %by)
              %wy = call i32 @llvm.usub.sat.i32(i32 %wx, i32 %by)
              %vz = trunc i32 %vy to i16
              %wz = trunc i32 %wy to i16
              store i16 %vz, ptr %near, align 2
              store i16 %wz, ptr %far, align 2
              %next = add nuw i64 %i, 2
              %done = icmp eq i64 %next, %count
              br i1 %done, label %exit, label %turn
            exit:
              ret i32 0
            }
            """);
        Assert.Equal(1, VectorsOf(program, "slide"));
        var slide = program.Type("Exports").GetMethod("slide")!.CreateDelegate<Slide>();
        foreach (uint by in s_amounts)
        {
            ushort[] values = [.. Enumerable.Range(0, 40).Select(static i => (ushort)(i * 5003))], expected = [.. values];
            for (int i = 2; i < 38; i++)
            {
                Subtract(ref expected[i], by);
            }

            fixed (ushort* p = values)
            {
                slide(p + 38, (int)by, 36);
            }

            Assert.Equal(expected, values);
        }
    }

    private delegate int Slide(void* end, int by, long count);
    private delegate int SlideOnce(void* end, int by);

    /// <summary>More neighbors than one vector takes, and what is between their accesses.</summary>
    [Theory]
    [InlineData(2, "", 1)]
    [InlineData(3, "", 1)]
    [InlineData(7, "", 2)]
    [InlineData(8, "", 1)]
    [InlineData(11, "", 2)]
    [InlineData(4, "call void @llvm.dbg.value(metadata i32 0, metadata !0, metadata !0)", 1)]
    [InlineData(4, "%u = load i32, ptr %end, align 1", 0)]
    [InlineData(4, "store i8 1, ptr %end, align 1", 0)]
    [InlineData(4, "call void @other()", 0)]
    [InlineData(4, "fence seq_cst", 0)]
    public void OnlyWhatNothingComesBetweenIsSubtractedFromAtOnce(int count, string between, int vectors)
    {
        // All are loaded, and then all are stored, in another order
        var ir = new StringBuilder("""
            declare void @llvm.dbg.value(metadata, metadata, metadata)
            !0 = !{}
            define void @other() noinline { ret void }
            define i32 @slide(ptr %end, i32 %by) {

            """);
        for (int i = 1; i <= count; i++)
        {
            ir.AppendLine($"%p{i} = getelementptr inbounds i8, ptr %end, i64 {-2 * i}");
            ir.AppendLine($"%v{i} = load i16, ptr %p{i}, align 2");
        }

        ir.AppendLine(between);
        for (int i = count; i >= 1; i--)
        {
            ir.AppendLine($"%x{i} = zext i16 %v{i} to i32");
            ir.AppendLine($"%y{i} = call i32 @llvm.usub.sat.i32(i32 %x{i}, i32 %by)");
            ir.AppendLine($"%z{i} = trunc i32 %y{i} to i16");
            ir.AppendLine($"store i16 %z{i}, ptr %p{i}, align 2");
        }

        ir.AppendLine("ret i32 0 }");
        using var program = Build(AArch64, ir.ToString());
        Assert.Equal(vectors, VectorsOf(program, "slide"));

        ushort[] before = [.. Enumerable.Range(0, 16).Select(static i => (ushort)(i * 5003))];
        foreach (uint by in s_amounts)
        {
            ushort[] expected = [.. before];
            for (int i = 1; i <= count; i++)
            {
                Subtract(ref expected[14 - i], by);
            }

            if (between.StartsWith("store", StringComparison.Ordinal))
            {
                MemoryMarshal.AsBytes(expected.AsSpan(14))[0] = 1;
            }

            Assert.Equal(expected, Run(program, isHost: true, before, 14, by, out _));
        }
    }

    /// <summary>With a mask on each pointer, one of two neighbors may be at the memory's end and the other at its start.</summary>
    [Fact]
    public void NeighborsBehindAMaskAreLeftAsTheyAre()
    {
        var ir = new StringBuilder("""
            target datalayout = "e-m:e-p:64:64-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
            target triple = "wasm64-unknown-unknown"
            declare i32 @llvm.usub.sat.i32(i32, i32)
            define i32 @slide(ptr %end, i32 %by) {

            """);
        for (int i = 1; i <= 2; i++)
        {
            ir.AppendLine($$"""
                %p{{i}} = getelementptr inbounds i8, ptr %end, i64 {{-2 * i}}
                %v{{i}} = load i16, ptr %p{{i}}, align 2
                %x{{i}} = zext i16 %v{{i}} to i32
                %y{{i}} = call i32 @llvm.usub.sat.i32(i32 %x{{i}}, i32 %by)
                %z{{i}} = trunc i32 %y{{i}} to i16
                store i16 %z{{i}}, ptr %p{{i}}, align 2
                """);
        }

        ir.AppendLine("ret i32 0 }");
        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(ir.ToString()), "packing.ll")]);
        Assert.Equal(0, VectorsOf(program, "slide"));
    }

    private static void Subtract(ref ushort value, uint amount) => value = (ushort)(value > amount ? value - amount : 0);

    /// <summary>Runs <c>slide(end, by)</c> on some values, where the end is one of them, and returns what they are after it.</summary>
    private static ushort[] Run(CompiledProgram program, bool isHost, ReadOnlySpan<ushort> values, int end, uint by, out int result)
    {
        if (!isHost)
        {
            const int Address = 0x40001;
            var memory = MemoryMarshal.Cast<byte, ushort>(program.Memory.GetSpan(Address, values.Length * sizeof(ushort)));
            values.CopyTo(memory);
            result = program.Call<int>("slide", Address + end * sizeof(ushort), (int)by);
            return memory.ToArray();
        }

        byte* buffer = stackalloc byte[values.Length * sizeof(ushort) + 1];
        var copy = new Span<ushort>(buffer + 1, values.Length);
        values.CopyTo(copy);
        result = program.Type("Exports").GetMethod("slide")!.CreateDelegate<SlideOnce>()(buffer + 1 + end * sizeof(ushort), (int)by);
        return copy.ToArray();
    }
}
