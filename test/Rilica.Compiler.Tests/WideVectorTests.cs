using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Vectors of more bits than the runtime has a type for, in the forms that no C of <c>Programs/wide_vectors.c</c> is
/// made into, written as IR; the intrinsics of LLVM's for the vectors of AArch64, which the host's clang does not make
/// of any C; and what is still an error.
/// </summary>
public abstract unsafe class WideVectorTests(int widest)
{
    private const string Header =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static Module Read(string ir) => ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "wide.ll");

    /// <summary>A program that is called with addresses of the host, so that a test has its vectors in its own memory.</summary>
    private CompiledProgram Build(string ir) =>
        CompiledProgram.Build([Read(ir)], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });

    /// <summary>Calls a function with the address of so many bytes for what it makes, and then of what it takes.</summary>
    private static T[] Made<T>(CompiledProgram program, string function, int count, params byte[][] taken) where T : unmanaged
    {
        var made = new T[count + 1];
        var pins = taken.Prepend(null).Select((bytes, i) => GCHandle.Alloc(i == 0 ? made : bytes, GCHandleType.Pinned)).ToArray();
        try
        {
            program.Call(function, [.. pins.Select(static pin => (object)pin.AddrOfPinnedObject())]);
        }
        finally
        {
            foreach (var pin in pins)
            {
                pin.Free();
            }
        }

        // (nothing is written past the end)
        Assert.Equal(default, made[count]);
        return made[..count];
    }

    private static byte[] Bytes(int count, int seed = 1) => [.. Enumerable.Range(0, count).Select(i => (byte)((i * 37 * seed) + (i >> 3) + seed))];

    private static byte[] BytesOf<T>(params T[] values) where T : unmanaged => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    // ---- What arm_neon.h makes ----

    [Theory]
    [InlineData(2, 16, 8)]
    [InlineData(2, 8, 8)]
    [InlineData(2, 8, 16)]
    [InlineData(2, 2, 64)]
    [InlineData(2, 1, 64)]
    [InlineData(3, 16, 8)]
    [InlineData(3, 4, 16)]
    [InlineData(3, 4, 32)]
    [InlineData(3, 2, 64)]
    [InlineData(4, 16, 8)]
    [InlineData(4, 8, 8)]
    [InlineData(4, 8, 16)]
    [InlineData(4, 4, 32)]
    [InlineData(4, 2, 64)]
    [InlineData(4, 1, 64)]
    public void ALoadOfStructuresTakesThemApart(int ways, int count, int bits)
    {
        string vector = $"<{count} x i{bits}>";
        string all = "{ " + string.Join(", ", Enumerable.Repeat(vector, ways)) + " }";
        int size = count * bits / 8;
        using var program = Build(
            $$"""
            declare {{all}} @llvm.aarch64.neon.ld{{ways}}.v{{count}}i{{bits}}.p0(ptr)
            define void @load(ptr %to, ptr %from) {
              %all = call {{all}} @llvm.aarch64.neon.ld{{ways}}.v{{count}}i{{bits}}.p0(ptr %from)
              {{string.Join("\n  ", Enumerable.Range(0, ways).Select(way => $$"""
              %v{{way}} = extractvalue {{all}} %all, {{way}}
              %p{{way}} = getelementptr i8, ptr %to, i64 {{way * size}}
              store {{vector}} %v{{way}}, ptr %p{{way}}, align 1
              """))}}
              ret void
            }
            """);

        byte[] from = Bytes(ways * size);
        var expected = new byte[ways * size];
        int element = bits / 8;
        for (int i = 0; i < ways * count; i++)
        {
            from.AsSpan(i * element, element).CopyTo(expected.AsSpan((((i % ways) * count) + (i / ways)) * element));
        }

        Assert.Equal(expected, Made<byte>(program, "load", expected.Length, from));
    }

    [Theory]
    [InlineData("vsli", 8, 8, 0)]
    [InlineData("vsli", 8, 8, 4)]
    [InlineData("vsli", 16, 8, 7)]
    [InlineData("vsli", 2, 64, 63)]
    [InlineData("vsri", 16, 8, 1)]
    [InlineData("vsri", 16, 8, 6)]
    [InlineData("vsri", 16, 8, 8)]
    [InlineData("vsri", 4, 16, 9)]
    [InlineData("vsri", 4, 32, 32)]
    [InlineData("vsri", 2, 64, 1)]
    [InlineData("vsri", 1, 64, 64)]
    public void AShiftThatInsertsKeepsTheBitsItLeavesEmpty(string operation, int count, int bits, int by)
    {
        string vector = $"<{count} x i{bits}>";
        string name = $"@llvm.aarch64.neon.{operation}.v{count}i{bits}";
        using var program = Build(
            $$"""
            declare {{vector}} {{name}}({{vector}}, {{vector}}, i32)
            define void @shift(ptr %to, ptr %under, ptr %shifted) {
              %a = load {{vector}}, ptr %under, align 1
              %b = load {{vector}}, ptr %shifted, align 1
              %r = call {{vector}} {{name}}({{vector}} %a, {{vector}} %b, i32 {{by}})
              store {{vector}} %r, ptr %to, align 1
              ret void
            }
            """);

        int size = bits / 8;
        byte[] under = Bytes(count * size), shifted = Bytes(count * size, 5);
        var expected = new byte[count * size];
        var ones = (UInt128.One << bits) - 1;
        for (int i = 0; i < count; i++)
        {
            UInt128 Element(byte[] bytes) => Enumerable.Range(0, size).Aggregate(UInt128.Zero, (value, b) => value | ((UInt128)bytes[(i * size) + b] << (8 * b)));
            var inserted = operation == "vsli" ? (ones << by) & ones : ones >> by;
            var value = (Element(under) & ~inserted) | ((operation == "vsli" ? Element(shifted) << by : Element(shifted) >> by) & inserted);
            for (int b = 0; b < size; b++)
            {
                expected[(i * size) + b] = (byte)(value >> (8 * b));
            }
        }

        Assert.Equal(expected, Made<byte>(program, "shift", expected.Length, under, shifted));
    }

    // ---- Forms that clang makes seldom ----

    [Fact]
    public void TruthValuesOfWideVectorsAreValuesLikeOthers()
    {
        // Combined, carried around a loop, chosen as a whole, taken as bits, and wanted in other stretches than they
        // were computed in
        using var program = Build(
            """
            define void @several(ptr %to, ptr %from) {
            entry:
              %a = load <40 x i32>, ptr %from, align 1
              %b = shufflevector <40 x i32> %a, <40 x i32> poison, <40 x i32> <i32 39, i32 38, i32 37, i32 36, i32 35, i32 34, i32 33, i32 32, i32 31, i32 30, i32 29, i32 28, i32 27, i32 26, i32 25, i32 24, i32 23, i32 22, i32 21, i32 20, i32 19, i32 18, i32 17, i32 16, i32 15, i32 14, i32 13, i32 12, i32 11, i32 10, i32 9, i32 8, i32 7, i32 6, i32 5, i32 4, i32 3, i32 2, i32 1, i32 0>
              %less = icmp slt <40 x i32> %a, %b
              br label %loop
            loop:
              %i = phi i32 [ 0, %entry ], [ %next, %loop ]
              %held = phi <40 x i1> [ %less, %entry ], [ %turned, %loop ]
              %odd = trunc <40 x i32> %a to <40 x i1>
              %both = and <40 x i1> %held, %odd
              %either = or <40 x i1> %both, %less
              %turned = xor <40 x i1> %either, %odd
              %next = add i32 %i, 1
              %more = icmp ult i32 %next, 3
              br i1 %more, label %loop, label %done
            done:
              %wide = sext <40 x i1> %turned to <40 x i64>
              store <40 x i64> %wide, ptr %to, align 8
              %bits = bitcast <40 x i1> %turned to i40
              %all = zext i40 %bits to i64
              %p1 = getelementptr i64, ptr %to, i64 40
              store i64 %all, ptr %p1
              %one = extractelement <40 x i1> %turned, i32 37
              %other = extractelement <40 x i1> %turned, i32 %next
              %o1 = zext i1 %one to i64
              %o2 = zext i1 %other to i64
              %p2 = getelementptr i64, ptr %to, i64 41
              store i64 %o1, ptr %p2
              %p3 = getelementptr i64, ptr %to, i64 42
              store i64 %o2, ptr %p3
              %chosen = select i1 %one, <40 x i1> %less, <40 x i1> %odd
              %bytes = zext <40 x i1> %chosen to <40 x i8>
              %p4 = getelementptr i64, ptr %to, i64 43
              store <40 x i8> %bytes, ptr %p4, align 1
              ret void
            }
            """);

        int[] a = [.. Enumerable.Range(0, 40).Select(static i => (i * 7919 % 101) - 50)];
        bool[] less = [.. a.Select((x, i) => x < a[39 - i])], odd = [.. a.Select(static x => (x & 1) != 0)], held = less;
        for (int k = 0; k < 3; k++)
        {
            held = [.. held.Select((h, i) => ((h && odd[i]) || less[i]) != odd[i])];
        }

        long[] expected =
        [
            .. held.Select(static h => h ? -1L : 0),
            held.Select(static (h, i) => h ? 1L << i : 0).Sum(),
            held[37] ? 1 : 0,
            held[3] ? 1 : 0,
            .. MemoryMarshal.Cast<byte, long>((byte[])[.. (held[37] ? less : odd).Select(static x => x ? (byte)1 : (byte)0)]),
        ];
        Assert.Equal(expected, Made<long>(program, "several", expected.Length, BytesOf(a)));
    }

    /// <summary>
    /// A truth value is an integer of one bit: what counts, shifts and saturates such integers gives truth values
    /// again, whichever way they are looked at after it.
    /// </summary>
    [Theory]
    [InlineData("ctpop", 1)]
    [InlineData("ctlz", 1)]
    [InlineData("cttz", 1)]
    [InlineData("bitreverse", 1)]
    [InlineData("abs", 1)]
    [InlineData("sadd.sat", 2)]
    [InlineData("ssub.sat", 2)]
    [InlineData("uadd.sat", 2)]
    [InlineData("usub.sat", 2)]
    [InlineData("smax", 2)]
    [InlineData("smin", 2)]
    [InlineData("umax", 2)]
    [InlineData("umin", 2)]
    [InlineData("fshl", 3)]
    [InlineData("fshr", 3)]
    public void TruthValuesAreIntegersOfOneBit(string operation, int operands)
    {
        foreach (int count in (int[])[2, 4, 16, 40, 100])
        {
            string truths = $"<{count} x i1>", bytes = $"<{count} x i8>";
            string name = $"@llvm.{operation}.v{count}i1", flag = operation is "ctlz" or "cttz" or "abs" ? ", i1 false" : "";
            using var program = Build(
                $$"""
                declare {{truths}} {{name}}({{string.Join(", ", Enumerable.Repeat(truths, operands))}}{{(flag.Length > 0 ? ", i1 immarg" : "")}})
                define void @done(ptr %to, ptr %from) {
                  %all = load {{bytes}}, ptr %from, align 1
                  %first = trunc {{bytes}} %all to {{truths}}
                  %twos = and {{bytes}} %all, splat (i8 2)
                  %second = icmp ne {{bytes}} %twos, zeroinitializer
                  %fours = and {{bytes}} %all, splat (i8 4)
                  %third = icmp ne {{bytes}} %fours, zeroinitializer
                  %r = call {{truths}} {{name}}({{string.Join(", ", ((string[])["%first", "%second", "%third"])[..operands].Select(x => $"{truths} {x}"))}}{{flag}})
                  %zeros = zext {{truths}} %r to {{bytes}}
                  store {{bytes}} %zeros, ptr %to, align 1
                  %p1 = getelementptr i8, ptr %to, i64 {{count}}
                  %signs = sext {{truths}} %r to {{bytes}}
                  store {{bytes}} %signs, ptr %p1, align 1
                  %p2 = getelementptr i8, ptr %to, i64 {{2 * count}}
                  %chosen = select {{truths}} %r, {{bytes}} splat (i8 85), {{bytes}} splat (i8 -86)
                  store {{bytes}} %chosen, ptr %p2, align 1
                  %p3 = getelementptr i8, ptr %to, i64 {{3 * count}}
                  %bits = bitcast {{truths}} %r to i{{count}}
                  %number = zext i{{count}} %bits to i128
                  store i128 %number, ptr %p3, align 1
                  ret void
                }
                """);

            byte[] from = [.. Enumerable.Range(0, count).Select(static i => (byte)i)];
            bool[] expected =
            [
                .. from.Select(each =>
                {
                    // (as signed integers these are 0 and -1)
                    bool a = (each & 1) != 0, b = (each & 2) != 0;
                    return operation switch
                    {
                        "ctlz" or "cttz" => !a,
                        "sadd.sat" or "uadd.sat" or "umax" or "smin" => a || b,
                        "ssub.sat" or "usub.sat" => a && !b,
                        "umin" or "smax" => a && b,
                        "fshr" => b,
                        _ => a,
                    };
                }),
            ];

            var number = expected.Select(static (each, i) => each ? UInt128.One << i : 0).Aggregate(UInt128.Zero, static (sum, bit) => sum | bit);
            byte[] bits = new byte[16];
            BinaryPrimitives.WriteUInt128LittleEndian(bits, number);
            Assert.Equal(
                (byte[])
                [
                    .. expected.Select(static each => (byte)(each ? 1 : 0)),
                    .. expected.Select(static each => (byte)(each ? 0xFF : 0)),
                    .. expected.Select(static each => (byte)(each ? 0x55 : 0xAA)),
                    .. bits,
                ],
                Made<byte>(program, "done", (3 * count) + 16, from));
        }
    }

    [Fact]
    public void TruthValuesAreOneIntegerOfOneBitTogether()
    {
        string[] operations = ["add", "xor", "mul", "and", "or", "umax", "umin", "smax", "smin"];
        foreach (int count in (int[])[2, 3, 8, 16, 64, 100])
        {
            string truths = $"<{count} x i1>", bytes = $"<{count} x i8>";
            using var program = Build(
                $$"""
                {{string.Concat(operations.Select(each => $"declare i1 @llvm.vector.reduce.{each}.v{count}i1({truths})\n"))}}
                define void @done(ptr %to, ptr %from) {
                  %all = load {{bytes}}, ptr %from, align 1
                  %truths = trunc {{bytes}} %all to {{truths}}
                {{string.Concat(operations.Select((each, i) =>
                    $"  %r{i} = call i1 @llvm.vector.reduce.{each}.v{count}i1({truths} %truths)\n" +
                    $"  %x{i} = select i1 %r{i}, i8 7, i8 3\n  %p{i} = getelementptr i8, ptr %to, i64 {i}\n  store i8 %x{i}, ptr %p{i}\n"))}}
                  ret void
                }
                """);

            int[] holding = [0, 1, 2, count - 1, count];
            foreach (int number in holding)
            {
                byte[] from = [.. Enumerable.Range(0, count).Select(i => (byte)(i >= count - number ? 0xFF : 0xFE))];
                bool odd = number % 2 != 0, any = number > 0, all = number == count;
                bool[] expected = [odd, odd, all, all, any, any, all, all, any];
                Assert.Equal(expected.Select(static each => (byte)(each ? 7 : 3)), Made<byte>(program, "done", expected.Length, from));
            }
        }
    }

    /// <summary>A quotient of integers of one bit is the dividend, as the only divisor is one; nothing is left over.</summary>
    [Fact]
    public void TruthValuesAreDividedAndShiftedToo()
    {
        using var program = Build(
            """
            define void @done(ptr %to, ptr %from) {
              %all = load <16 x i8>, ptr %from, align 1
              %a = trunc <16 x i8> %all to <16 x i1>
              %b = icmp ult <16 x i8> %all, splat (i8 100)
              %none = xor <16 x i1> %b, splat (i1 true)
              %q = udiv <16 x i1> %a, %b
              %r = urem <16 x i1> %a, %b
              %l = shl <16 x i1> %a, %none
              %s = lshr <16 x i1> %a, %none
              %t = ashr <16 x i1> %a, %none
              %p1 = getelementptr i8, ptr %to, i64 16
              %p2 = getelementptr i8, ptr %to, i64 32
              %p3 = getelementptr i8, ptr %to, i64 48
              %p4 = getelementptr i8, ptr %to, i64 64
              %xq = sext <16 x i1> %q to <16 x i8>
              %xr = sext <16 x i1> %r to <16 x i8>
              %xl = sext <16 x i1> %l to <16 x i8>
              %xs = sext <16 x i1> %s to <16 x i8>
              %xt = sext <16 x i1> %t to <16 x i8>
              store <16 x i8> %xq, ptr %to, align 1
              store <16 x i8> %xr, ptr %p1, align 1
              store <16 x i8> %xl, ptr %p2, align 1
              store <16 x i8> %xs, ptr %p3, align 1
              store <16 x i8> %xt, ptr %p4, align 1
              ret void
            }
            """);

        byte[] from = [.. Enumerable.Range(0, 16).Select(static i => (byte)i)];
        byte[] same = [.. from.Select(static each => (byte)-(each & 1))];
        Assert.Equal((byte[])[.. same, .. new byte[16], .. same, .. same, .. same], Made<byte>(program, "done", 80, from));
    }

    [Fact]
    public void MoreThan64TruthValuesAreSeveralToo()
    {
        using var program = Build(
            """
            declare i1 @llvm.vector.reduce.or.v100i1(<100 x i1>)
            declare i1 @llvm.vector.reduce.and.v100i1(<100 x i1>)
            define void @several(ptr %to, ptr %from, ptr %other) {
              %a = load <100 x i8>, ptr %from, align 1
              %b = load <100 x i8>, ptr %other, align 1
              %same = icmp eq <100 x i8> %a, %b
              %above = icmp ugt <100 x i8> %a, <i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100, i8 100>
              %either = or <100 x i1> %same, %above
              %bits = bitcast <100 x i1> %either to i100
              %wide = zext i100 %bits to i128
              store i128 %wide, ptr %to, align 8
              %any = call i1 @llvm.vector.reduce.or.v100i1(<100 x i1> %same)
              %all = call i1 @llvm.vector.reduce.and.v100i1(<100 x i1> %either)
              %n1 = zext i1 %any to i64
              %n2 = zext i1 %all to i64
              %p1 = getelementptr i64, ptr %to, i64 2
              store i64 %n1, ptr %p1
              %p2 = getelementptr i64, ptr %to, i64 3
              store i64 %n2, ptr %p2
              ret void
            }
            """);

        byte[] a = Bytes(100), b = [.. a.Select(static (x, i) => i % 9 == 4 ? x : (byte)(x + 1))];
        var bits = a.Select((x, i) => x == b[i] || x > 100 ? UInt128.One << i : 0).Aggregate(static (x, y) => x | y);
        Assert.Equal([(long)(ulong)bits, (long)(ulong)(bits >> 64), 1, 0], Made<long>(program, "several", 4, a, b));

        byte[] high = [.. Enumerable.Repeat((byte)200, 100)];
        Assert.Equal([-1, (1L << 36) - 1, 0, 1], Made<long>(program, "several", 4, high, [.. high.Select(static x => (byte)(x - 1))]));
    }

    [Fact]
    public void ElementsOf128BitsAreComputedOneByOne()
    {
        using var program = Build(
            """
            declare <4 x fp128> @llvm.fabs.v4f128(<4 x fp128>)
            define void @several(ptr %to, ptr %from) {
              %a = load <4 x double>, ptr %from, align 8
              %w = fpext <4 x double> %a to <4 x fp128>
              %x = shufflevector <4 x fp128> %w, <4 x fp128> poison, <4 x i32> <i32 3, i32 2, i32 1, i32 0>
              %p = fmul <4 x fp128> %w, %x
              %f = call <4 x fp128> @llvm.fabs.v4f128(<4 x fp128> %p)
              %less = fcmp olt <4 x fp128> %w, %x
              %s = select <4 x i1> %less, <4 x fp128> %f, <4 x fp128> %p
              %d = fptrunc <4 x fp128> %s to <4 x double>
              store <4 x double> %d, ptr %to, align 8
              %bits = bitcast <4 x i1> %less to i4
              %n = uitofp i4 %bits to double
              %p1 = getelementptr double, ptr %to, i64 4
              store double %n, ptr %p1
              %one = insertelement <4 x fp128> %s, fp128 0xL00000000000000004000000000000000, i64 1
              %e = extractelement <4 x fp128> %one, i64 1
              %e1 = fptrunc fp128 %e to double
              %p2 = getelementptr double, ptr %to, i64 5
              store double %e1, ptr %p2
              %i = bitcast <4 x fp128> %one to <8 x i64>
              %h = extractelement <8 x i64> %i, i64 3
              %h1 = lshr i64 %h, 48
              %h2 = uitofp i64 %h1 to double
              %p3 = getelementptr double, ptr %to, i64 6
              store double %h2, ptr %p3
              ret void
            }
            """);
        Assert.Equal([12.0, -10, 10, -12, 5, 2, 0x4000], Made<double>(program, "several", 7, BytesOf(-4.0, 2, -5, 3)));
    }

    [Theory]
    [InlineData(21)]
    [InlineData(16)]
    [InlineData(9)]
    public void AnElementIsTakenAndPutByAnIndexThatIsNoConstant(int count)
    {
        // (the last vector of several is shorter than the others, or has one element only)
        using var program = Build(
            $$"""
            define void @exchange(ptr %to, ptr %from, ptr %at) {
              %a = load <{{count}} x i64>, ptr %from, align 8
              %i = load i32, ptr %at
              %q = getelementptr i32, ptr %at, i64 1
              %j = load i32, ptr %q
              %x = extractelement <{{count}} x i64> %a, i32 %i
              %y = extractelement <{{count}} x i64> %a, i32 %j
              %b = insertelement <{{count}} x i64> %a, i64 %y, i32 %i
              %c = insertelement <{{count}} x i64> %b, i64 %x, i32 %j
              store <{{count}} x i64> %c, ptr %to, align 8
              ret void
            }
            """);
        long[] from = [.. Enumerable.Range(0, count).Select(static i => (i * 0x0123_4567_89AB_CDEFL) + 3)];
        for (int i = 0; i < count; i++)
        {
            int j = ((i * 5) + 2) % count;
            var expected = from.ToArray();
            (expected[i], expected[j]) = (expected[j], expected[i]);
            Assert.Equal(expected, Made<long>(program, "exchange", count, BytesOf(from), BytesOf(i, j)));
        }
    }

    [Fact]
    public void AWideVectorIsAnElementOfAStructure()
    {
        using var program = Build(
            """
            %both = type { i32, <16 x i64>, [2 x <12 x i32>] }
            define %both @make(ptr %from, i32 %n) noinline {
              %v = load <16 x i64>, ptr %from, align 8
              %w = trunc <16 x i64> %v to <16 x i32>
              %s = shufflevector <16 x i32> %w, <16 x i32> poison, <12 x i32> <i32 4, i32 5, i32 6, i32 7, i32 8, i32 9, i32 10, i32 11, i32 12, i32 13, i32 14, i32 15>
              %r0 = insertvalue %both undef, i32 %n, 0
              %r1 = insertvalue %both %r0, <16 x i64> %v, 1
              %r2 = insertvalue %both %r1, <12 x i32> zeroinitializer, 2, 0
              %r3 = insertvalue %both %r2, <12 x i32> %s, 2, 1
              ret %both %r3
            }
            define void @use(ptr %to, ptr %from) {
              %r = call %both @make(ptr %from, i32 1000)
              %n = extractvalue %both %r, 0
              %v = extractvalue %both %r, 1
              %w = extractvalue %both %r, 2, 1
              %z = extractvalue %both %r, 2, 0
              %sum = add <12 x i32> %w, %z
              %m = sext i32 %n to i64
              %first = insertelement <16 x i64> poison, i64 %m, i64 0
              %all = shufflevector <16 x i64> %first, <16 x i64> poison, <16 x i32> zeroinitializer
              %t = add <16 x i64> %v, %all
              store <16 x i64> %t, ptr %to, align 8
              %p = getelementptr i64, ptr %to, i64 16
              store <12 x i32> %sum, ptr %p, align 4
              ret void
            }
            """);
        long[] from = [.. Enumerable.Range(0, 16).Select(static i => (i * 0x1_0000_0001L) + 9)];
        int[] cut = [.. from[4..].Select(static x => (int)x)];
        Assert.Equal([.. from.Select(static x => x + 1000), .. MemoryMarshal.Cast<int, long>(cut)], Made<long>(program, "use", 22, BytesOf(from)));
    }

    [Fact]
    public void NumbersAreSummedInTheirOrder()
    {
        // (what a sum in another order would round otherwise)
        using var program = Build(
            """
            declare double @llvm.vector.reduce.fadd.v20f64(double, <20 x double>)
            define void @sum(ptr %to, ptr %from) {
              %a = load <20 x double>, ptr %from, align 8
              %s = call double @llvm.vector.reduce.fadd.v20f64(double 1.0, <20 x double> %a)
              store double %s, ptr %to
              ret void
            }
            """);
        double[] from = [.. Enumerable.Range(0, 20).Select(static i => Math.Pow(-3, i) / 7)];
        Assert.Equal([from.Aggregate(1.0, static (sum, x) => sum + x)], Made<double>(program, "sum", 1, BytesOf(from)));
    }

    [Fact]
    public void CodeThatIsNotReachedMayHaveAVectorThatIsMadeOfItself()
    {
        using var program = Build(
            """
            define i32 @f(i32 %n) {
              ret i32 %n
            around:
              %v = add <16 x i64> %v, %v
              %m = and <16 x i1> %m, %l
              %l = icmp eq <16 x i64> %v, %v
              %b = bitcast <16 x i1> %m to i16
              %c = icmp eq i16 %b, 0
              br i1 %c, label %around, label %around
            }
            """);
        Assert.Equal(5, program.Call<int>("f", 5));
    }

    // ---- What the runtime has for a number, or for elements as wide as the result ----

    [Fact]
    public void FunctionsOfTheCLibraryAreComputedElementByElement()
    {
        using var program = Build(
            """
            declare <2 x double> @llvm.pow.v2f64(<2 x double>, <2 x double>)
            declare <16 x float> @llvm.exp.v16f32(<16 x float>)
            declare <4 x float> @llvm.log2.v4f32(<4 x float>)
            declare <3 x double> @llvm.powi.v3f64.i32(<3 x double>, i32)
            define void @powers(ptr %to, ptr %from) {
              %x = load <2 x double>, ptr %from
              %r = call <2 x double> @llvm.pow.v2f64(<2 x double> %x, <2 x double> <double 2.5, double -1.0>)
              store <2 x double> %r, ptr %to
              ret void
            }
            define void @exponentials(ptr %to, ptr %from) {
              %x = load <16 x float>, ptr %from
              %r = call <16 x float> @llvm.exp.v16f32(<16 x float> %x)
              store <16 x float> %r, ptr %to
              ret void
            }
            define void @logarithms(ptr %to, ptr %from) {
              %x = load <4 x float>, ptr %from
              %r = call <4 x float> @llvm.log2.v4f32(<4 x float> %x)
              store <4 x float> %r, ptr %to
              ret void
            }
            define void @cubes(ptr %to, ptr %from) {
              %x = load <3 x double>, ptr %from
              %r = call <3 x double> @llvm.powi.v3f64.i32(<3 x double> %x, i32 3)
              store <3 x double> %r, ptr %to
              ret void
            }
            """);

        float[] small = [.. Enumerable.Range(0, 16).Select(static i => (i - 5) * 0.75f)];
        Assert.Equal([Math.Pow(7, 2.5), 1 / 0.3], Made<double>(program, "powers", 2, BytesOf(7, 0.3)));
        Assert.Equal(small.Select(MathF.Exp), Made<float>(program, "exponentials", 16, BytesOf(small)));
        Assert.Equal([0f, 3f, -1f, MathF.Log2(10)], Made<float>(program, "logarithms", 4, BytesOf(1f, 8f, 0.5f, 10f)));
        Assert.Equal([8.0, -27.0, 0.125], Made<double>(program, "cubes", 3, BytesOf(2, -3, 0.5)));
    }

    [Fact]
    public void AConversionToIntegersHasTheFurthestNumberForOneThatIsFurther()
    {
        using var program = Build(
            """
            declare <4 x i32> @llvm.fptosi.sat.v4i32.v4f32(<4 x float>)
            declare <4 x i32> @llvm.fptoui.sat.v4i32.v4f32(<4 x float>)
            declare <4 x i64> @llvm.fptosi.sat.v4i64.v4f32(<4 x float>)
            declare <4 x i8> @llvm.fptoui.sat.v4i8.v4f32(<4 x float>)
            define void @signed(ptr %to, ptr %from) {
              %x = load <4 x float>, ptr %from
              %r = call <4 x i32> @llvm.fptosi.sat.v4i32.v4f32(<4 x float> %x)
              store <4 x i32> %r, ptr %to
              ret void
            }
            define void @unsigned(ptr %to, ptr %from) {
              %x = load <4 x float>, ptr %from
              %r = call <4 x i32> @llvm.fptoui.sat.v4i32.v4f32(<4 x float> %x)
              store <4 x i32> %r, ptr %to
              ret void
            }
            define void @wider(ptr %to, ptr %from) {
              %x = load <4 x float>, ptr %from
              %r = call <4 x i64> @llvm.fptosi.sat.v4i64.v4f32(<4 x float> %x)
              store <4 x i64> %r, ptr %to
              ret void
            }
            define void @narrower(ptr %to, ptr %from) {
              %x = load <4 x float>, ptr %from
              %r = call <4 x i8> @llvm.fptoui.sat.v4i8.v4f32(<4 x float> %x)
              store <4 x i8> %r, ptr %to
              ret void
            }
            """);

        byte[] numbers = BytesOf(-3.9f, 1e30f, float.NaN, 300.5f);
        Assert.Equal([-3, int.MaxValue, 0, 300], Made<int>(program, "signed", 4, numbers));
        Assert.Equal([0u, uint.MaxValue, 0u, 300u], Made<uint>(program, "unsigned", 4, numbers));
        Assert.Equal([-3L, long.MaxValue, 0L, 300L], Made<long>(program, "wider", 4, numbers));
        Assert.Equal<byte>([0, 255, 0, 255], Made<byte>(program, "narrower", 4, numbers));
    }

    /// <summary>What clang makes of a loop that calls <c>lrint</c>, <c>lround</c> or one of their relatives.</summary>
    [Theory]
    [InlineData("lrint", 2, 64, 64)]
    [InlineData("llrint", 4, 64, 32)]
    [InlineData("lround", 16, 64, 32)]
    [InlineData("llround", 8, 64, 64)]
    [InlineData("lrint", 4, 32, 32)]
    [InlineData("lround", 3, 32, 32)]
    [InlineData("lrint", 2, 32, 64)]
    [InlineData("lround", 1, 64, 32)]
    public void NumbersAreRoundedToIntegers(string operation, int count, int bits, int from)
    {
        string integers = $"<{count} x i{bits}>", numbers = $"<{count} x {(from == 64 ? "double" : "float")}>";
        string name = $"@llvm.{operation}.v{count}i{bits}.v{count}f{from}";
        using var program = Build(
            $$"""
            declare {{integers}} {{name}}({{numbers}})
            define void @f(ptr %to, ptr %from) {
              %x = load {{numbers}}, ptr %from
              %r = call {{integers}} {{name}}({{numbers}} %x)
              store {{integers}} %r, ptr %to
              ret void
            }
            """);

        // Those in the middle of two integers, one that is just below the middle, and what is no integer of the type
        double[] all =
        [
            0.5, 1.5, 2.5, -0.5, -1.5, -2.5, 2.4, -2.6, 0.49999997, -0.0, 1e30, -1e30, double.NaN, double.PositiveInfinity,
            8388609, -4503599627370497.5,
        ];
        for (int start = 0; start < all.Length; start += count)
        {
            double[] some = [.. Enumerable.Range(start, count).Select(i => all[i % all.Length])];
            var mode = operation.EndsWith("rint") ? MidpointRounding.ToEven : MidpointRounding.AwayFromZero;
            if (from == 32)
            {
                some = [.. some.Select(static x => (double)(float)x)];
            }

            byte[] taken = from == 64 ? BytesOf(some) : BytesOf([.. some.Select(static x => (float)x)]);
            var whole = some.Select(x => Math.Round(x, mode));
            if (bits == 64)
            {
                Assert.Equal(whole.Select(static x => (long)x), Made<long>(program, "f", count, taken));
            }
            else
            {
                Assert.Equal(whole.Select(static x => (int)x), Made<int>(program, "f", count, taken));
            }
        }
    }

    /// <summary>
    /// What clang makes of a loop with <c>__builtin_isnormal</c>: whether each number is of one of the kinds that a mask names, of
    /// which there are 1,024. The numbers are those of each kind with both signs, and those next to where a kind ends.
    /// </summary>
    [Theory]
    [InlineData("float", 32, 23, 4, 1)]
    [InlineData("float", 32, 23, 16, 37)]
    [InlineData("half", 16, 10, 8, 37)]
    [InlineData("half", 16, 10, 5, 37)]
    [InlineData("double", 64, 52, 2, 37)]
    [InlineData("double", 64, 52, 7, 37)]
    [InlineData("fp128", 128, 112, 2, 37)]
    public void EachNumberIsOfAKind(string element, int bits, int fraction, int count, int step)
    {
        int[] masks = [.. Enumerable.Range(0, 1024).Where(mask => mask % step == 0 || int.PopCount(mask) is 0 or 1 or 9 or 10)];
        string numbers = $"<{count} x {element}>", truths = $"<{count} x i1>", name = $"@llvm.is.fpclass.v{count}f{bits}";
        using var program = Build(
            $"declare {truths} {name}({numbers}, i32 immarg)\n" +
            string.Join('\n', masks.Select(mask => $$"""
                define void @is_{{mask}}(ptr %to, ptr %from) {
                  %x = load {{numbers}}, ptr %from, align 1
                  %is = call {{truths}} {{name}}({{numbers}} %x, i32 {{mask}})
                  %r = zext {{truths}} %is to <{{count}} x i8>
                  store <{{count}} x i8> %r, ptr %to, align 1
                  ret void
                }
                """)));

        UInt128 one = UInt128.One, sign = one << (bits - 1), least = one << fraction, infinity = sign - least, quiet = infinity + (least >> 1);
        (UInt128 Bits, int OfNegative, int OfPositive)[] kinds =
        [
            (0, 32, 64), (1, 16, 128), (least - 1, 16, 128), (least, 8, 256), (infinity - (3 * least) + 5, 8, 256), (infinity - 1, 8, 256),
            (infinity, 4, 512), (infinity + 1, 1, 1), (quiet - 1, 1, 1), (quiet, 2, 2), (sign - 1, 2, 2),
        ];
        (UInt128 Bits, int Kind)[] all = [.. kinds.SelectMany(kind => new[] { (kind.Bits, kind.OfPositive), (kind.Bits | sign, kind.OfNegative) })];
        foreach (var some in Enumerable.Range(0, (all.Length + count - 1) / count).Select(i => Enumerable.Range(i * count, count).Select(n => all[n % all.Length]).ToArray()))
        {
            byte[] taken = [.. some.SelectMany(number => BytesOf(number.Bits)[..(bits / 8)])];
            foreach (int mask in masks)
            {
                Assert.Equal(some.Select(number => (byte)((number.Kind & mask) != 0 ? 1 : 0)), Made<byte>(program, $"is_{mask}", count, taken));
            }
        }
    }

    /// <summary>What Rust's <c>f64::max</c> is in a loop: of a number and what is none, whichever that is, the number.</summary>
    [Theory]
    [InlineData("minimumnum", 2)]
    [InlineData("minimumnum", 4)]
    [InlineData("minimumnum", 16)]
    [InlineData("maximumnum", 2)]
    [InlineData("maximumnum", 4)]
    [InlineData("maximumnum", 16)]
    public void TheLesserAndTheGreaterOfTwoNumbersAreNumbers(string operation, int count)
    {
        using var program = Build(string.Join('\n', new[] { ("half", 16), ("float", 32), ("double", 64) }.Select(type => $$"""
            declare <{{count}} x {{type.Item1}}> @llvm.{{operation}}.v{{count}}f{{type.Item2}}(<{{count}} x {{type.Item1}}>, <{{count}} x {{type.Item1}}>)
            define void @of_{{type.Item1}}(ptr %to, ptr %left, ptr %right) {
              %x = load <{{count}} x {{type.Item1}}>, ptr %left, align 1
              %y = load <{{count}} x {{type.Item1}}>, ptr %right, align 1
              %r = call <{{count}} x {{type.Item1}}> @llvm.{{operation}}.v{{count}}f{{type.Item2}}(<{{count}} x {{type.Item1}}> %x, <{{count}} x {{type.Item1}}> %y)
              store <{{count}} x {{type.Item1}}> %r, ptr %to, align 1
              ret void
            }
            """)));

        double signaling = BitConverter.UInt64BitsToDouble(0x7FF0_0000_0000_0001);
        double[] values = [0, -0.0, 1.5, -2.5, double.PositiveInfinity, double.NegativeInfinity, double.NaN, signaling];

        // (a conversion makes a quiet one of what signals, so that each type has its own)
        Half HalfOf(double value) => IsSignaling(value) ? BitConverter.UInt16BitsToHalf(0x7C01) : (Half)value;
        float SingleOf(double value) => IsSignaling(value) ? BitConverter.UInt32BitsToSingle(0x7F80_0001) : (float)value;
        bool IsSignaling(double value) => BitConverter.DoubleToUInt64Bits(value) == BitConverter.DoubleToUInt64Bits(signaling);

        foreach (var pairs in values.SelectMany(x => values.Select(y => (X: x, Y: y))).Chunk(count))
        {
            // (as text, by which zeros differ and what is no number is the same)
            var expected = pairs.Select(pair => operation == "minimumnum" ? double.MinNumber(pair.X, pair.Y) : double.MaxNumber(pair.X, pair.Y)).ToArray();
            byte[] left = BytesOf([.. pairs.Select(static pair => pair.X)]), right = BytesOf([.. pairs.Select(static pair => pair.Y)]);
            Assert.Equal(string.Join(' ', expected), string.Join(' ', Made<double>(program, "of_double", count, left, right)));

            left = BytesOf([.. pairs.Select(pair => SingleOf(pair.X))]);
            right = BytesOf([.. pairs.Select(pair => SingleOf(pair.Y))]);
            Assert.Equal(string.Join(' ', expected), string.Join(' ', Made<float>(program, "of_float", count, left, right)));

            left = BytesOf([.. pairs.Select(pair => HalfOf(pair.X))]);
            right = BytesOf([.. pairs.Select(pair => HalfOf(pair.Y))]);
            Assert.Equal(string.Join(' ', expected), string.Join(' ', Made<Half>(program, "of_half", count, left, right)));
        }
    }

    /// <summary>What LLVM makes of <c>(a > b) - (a &lt; b)</c>.</summary>
    [Theory]
    [InlineData("scmp", 4, 32, 32)]
    [InlineData("ucmp", 4, 32, 32)]
    [InlineData("scmp", 16, 8, 8)]
    [InlineData("ucmp", 8, 8, 32)]
    [InlineData("scmp", 16, 32, 64)]
    [InlineData("ucmp", 2, 64, 16)]
    [InlineData("scmp", 2, 8, 128)]
    [InlineData("ucmp", 5, 16, 64)]
    public void IntegersAreOrdered(string operation, int count, int bits, int from)
    {
        string result = $"<{count} x i{bits}>", integers = $"<{count} x i{from}>";
        string name = $"@llvm.{operation}.v{count}i{bits}.v{count}i{from}";
        using var program = Build(
            $$"""
            declare {{result}} {{name}}({{integers}}, {{integers}})
            define void @f(ptr %to, ptr %a, ptr %b) {
              %x = load {{integers}}, ptr %a, align 1
              %y = load {{integers}}, ptr %b, align 1
              %r = call {{result}} {{name}}({{integers}} %x, {{integers}} %y)
              store {{result}} %r, ptr %to, align 1
              ret void
            }
            """);

        // (the same, one that differs in the lowest byte, and one that differs in the sign)
        int size = from / 8;
        byte[] first = [4, 7, 1, 5], second = [3, 7, 2, 5];
        byte[] a = new byte[count * size], b = new byte[count * size], expected = new byte[count * bits / 8];
        for (int i = 0; i < count; i++)
        {
            (a[i * size], b[i * size]) = (first[i % 4], second[i % 4]);
            a[((i + 1) * size) - 1] |= (byte)(i % 4 == 3 ? 0x80 : 0);
            int order = (i % 4) switch { 0 => 1, 1 => 0, 2 => -1, _ => operation == "scmp" ? -1 : 1 };
            expected.AsSpan(i * bits / 8, bits / 8).Fill((byte)(order >> 8));
            expected[i * bits / 8] = (byte)order;
        }

        Assert.Equal(expected, Made<byte>(program, "f", expected.Length, a, b));
    }

    // ---- What is not compiled ----

    /// <summary>
    /// What LLVM 22's vectorizer asks of a loop that ends at an element it looks for: which of the truth values is the
    /// first that holds, or their number where none does.
    /// </summary>
    [Theory]
    [InlineData(4, "i32", "i64")]
    [InlineData(3, "i16", "i32")]
    [InlineData(16, "i64", "i32")]
    [InlineData(64, "i8", "i64")]
    [InlineData(1, "i32", "i8")]
    public void FindsTheFirstThatHolds(int count, string element, string result)
    {
        using var program = Build(
            $$"""
            declare {{result}} @llvm.experimental.cttz.elts.{{result}}.v{{count}}i1(<{{count}} x i1>, i1 immarg)
            define void @first(ptr %to, ptr %p) {
              %v = load <{{count}} x {{element}}>, ptr %p, align 1
              %m = icmp ne <{{count}} x {{element}}> %v, zeroinitializer
              %n = call {{result}} @llvm.experimental.cttz.elts.{{result}}.v{{count}}i1(<{{count}} x i1> %m, i1 false)
              %w = zext {{result}} %n to i128
              %t = trunc i128 %w to i32
              store i32 %t, ptr %to, align 4
              ret void
            }
            """);
        int size = int.Parse(element[1..]) / 8;
        for (int first = 0; first <= count; first++)
        {
            byte[] bytes = new byte[count * size];
            for (int i = first; i < count; i += 3)
            {
                bytes[((i + 1) * size) - 1] = 0x80;
            }

            Assert.Equal([first], Made<int>(program, "first", 1, bytes));
        }
    }

    [Fact]
    public void WhatIsNotDoneOfWideVectorsIsReported()
    {
        // Each is an error of its function that says what of it is not supported, and no code
        (string Function, string Message, string Ir)[] cases =
        [
            ("masked_load", "llvm.masked.load",
                """
                  %v = call <16 x i64> @llvm.masked.load.v16i64.p0(ptr %p, i32 8, <16 x i1> <i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0>, <16 x i64> zeroinitializer)
                  store <16 x i64> %v, ptr %p
                """),
            ("masked_store", "llvm.masked.store",
                """
                  %v = load <16 x i64>, ptr %p
                  call void @llvm.masked.store.v16i64.p0(<16 x i64> %v, ptr %p, i32 8, <16 x i1> <i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0, i1 1, i1 0>)
                """),
            ("splice", "llvm.vector.splice",
                """
                  %v = load <16 x i64>, ptr %p
                  %s = call <16 x i64> @llvm.vector.splice.v16i64(<16 x i64> %v, <16 x i64> %v, i32 3)
                  store <16 x i64> %s, ptr %p
                """),
            ("truths_in_memory", $"<{widest / 8} x i1>",
                """
                  %v = load <128 x i1>, ptr %p
                  %w = zext <128 x i1> %v to <128 x i8>
                  store <128 x i8> %w, ptr %p
                """),
            ("truths_of_numbers", $"<{widest / 64} x double> to <{widest / 64} x i1>",
                """
                  %v = load <16 x double>, ptr %p
                  %t = fptoui <16 x double> %v to <16 x i1>
                  %w = zext <16 x i1> %t to <16 x i8>
                  store <16 x i8> %w, ptr %p
                """),
            ("truths_of_bits", "i128 to <128 x i1>",
                """
                  %b = load i128, ptr %p
                  %t = bitcast i128 %b to <128 x i1>
                  %w = zext <128 x i1> %t to <128 x i8>
                  store <128 x i8> %w, ptr %p
                """),
            ("truths_of_more_bits", "i256 to <256 x i1>",
                """
                  %b = load i256, ptr %p
                  %t = bitcast i256 %b to <256 x i1>
                  %w = zext <256 x i1> %t to <256 x i8>
                  store <256 x i8> %w, ptr %p
                """),
            ("elements_of_no_whole_bytes", "<64 x i12>",
                """
                  %v = load <64 x i12>, ptr %p
                  %w = zext <64 x i12> %v to <64 x i64>
                  store <64 x i64> %w, ptr %p
                """),
            ("overflow", "llvm.sadd.with.overflow",
                """
                  %v = load <16 x i64>, ptr %p
                  %s = call { <16 x i64>, <16 x i1> } @llvm.sadd.with.overflow.v16i64(<16 x i64> %v, <16 x i64> %v)
                  %w = extractvalue { <16 x i64>, <16 x i1> } %s, 0
                  store <16 x i64> %w, ptr %p
                """),
            ("assembly", "<16 x i64>",
                """
                  %v = load <16 x i64>, ptr %p
                  call void asm sideeffect "", "r"(<16 x i64> %v)
                """),
            ("another_of_neon", "llvm.aarch64.neon.vcadd.rot90",
                """
                  %v = load <4 x i32>, ptr %p
                  %f = bitcast <4 x i32> %v to <4 x float>
                  %t = call <4 x float> @llvm.aarch64.neon.vcadd.rot90.v4f32(<4 x float> %f, <4 x float> %f)
                  store <4 x float> %t, ptr %p
                """),
        ];
        var error = Assert.Throws<CompileException>(() => Build(
            """
            declare <16 x i64> @llvm.masked.load.v16i64.p0(ptr, i32, <16 x i1>, <16 x i64>)
            declare void @llvm.masked.store.v16i64.p0(<16 x i64>, ptr, i32, <16 x i1>)
            declare <16 x i64> @llvm.vector.splice.v16i64(<16 x i64>, <16 x i64>, i32)
            declare { <16 x i64>, <16 x i1> } @llvm.sadd.with.overflow.v16i64(<16 x i64>, <16 x i64>)
            declare <4 x float> @llvm.aarch64.neon.vcadd.rot90.v4f32(<4 x float>, <4 x float>)

            """ + string.Concat(cases.Select(static each => $"define void @{each.Function}(ptr %p) {{\n{each.Ir}\n  ret void\n}}\n"))));
        Assert.Equal(cases.Select(static each => each.Function).Order(), error.Problems.Select(static p => p.Function).Distinct().Order());
        Assert.All(cases, each =>
            Assert.Contains(each.Message, string.Join('\n', error.Problems.Where(p => p.Function == each.Function).Select(static p => p.Message))));
    }
}

public class WideVectorTestsWith128Bits() : WideVectorTests(128);

public class WideVectorTestsWith256Bits() : WideVectorTests(256);

public class WideVectorTestsWith512Bits() : WideVectorTests(512);
