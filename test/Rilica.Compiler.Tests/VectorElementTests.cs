using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>Single elements of vectors, moved between a vector and memory without a scalar in between.</summary>
public sealed unsafe class VectorElementTests
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static CompiledProgram Build(string code) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + code), "element.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
        });

    private static byte[] Numbers() => [.. Enumerable.Range(0, 64).Select(static i => (byte)((i * 37) + 5))];

    public static TheoryData<string, int> Elements() => new()
    {
        { "i8", 1 }, { "i16", 2 }, { "i32", 4 }, { "i64", 8 }, { "float", 4 }, { "double", 8 }, { "ptr", 8 },
    };

    /// <summary>Every element of 128 bits (and of 64) from another place, one after the other.</summary>
    [Theory]
    [MemberData(nameof(Elements))]
    public void ElementsAreLoadedIntoAVector(string element, int size)
    {
        foreach (int count in (int[])[16 / size, 8 / size])
        {
            var code = new StringBuilder($"define void @run(ptr %from, ptr %to) {{\n");
            string vector = $"<{count} x {element}>", last = "poison";
            for (int i = 0; i < count; i++)
            {
                code.Append($"  %p{i} = getelementptr i8, ptr %from, i64 {PlaceOf(i)}\n  %e{i} = load {element}, ptr %p{i}, align 1\n");
                code.Append($"  %v{i} = insertelement {vector} {last}, {element} %e{i}, i32 {i}\n");
                last = $"%v{i}";
            }

            code.Append($"  store {vector} {last}, ptr %to, align 1\n  ret void\n}}\n");
            using var program = Build(code.ToString());
            byte[] from = Numbers(), to = new byte[16];
            fixed (byte* source = from, result = to)
            {
                program.Call("run", (nint)source, (nint)result);
            }

            byte[] expected = [.. Enumerable.Range(0, count).SelectMany(i => from[PlaceOf(i)..(PlaceOf(i) + size)])];
            Assert.Equal(expected, to[..expected.Length]);
            Assert.All(to[expected.Length..], static value => Assert.Equal(0, value));

            // (the first of 32 and 64 bits is a vector that a load makes)
            string[] calls = MethodCode.CallsOf(program, "run");
            Assert.True(count - 1 == calls.Count(static call => call == "VectorLoadElement"), string.Join(" ", calls));
            Assert.DoesNotContain("WithElement", calls);
        }

        int PlaceOf(int i) => ((i * 5) + 3) * 2 % 48;
    }

    [Theory]
    [MemberData(nameof(Elements))]
    public void ElementsAreStoredFromAVector(string element, int size)
    {
        int count = 16 / size;
        var code = new StringBuilder($"define void @run(ptr %from, ptr %to) {{\n  %v = load <{count} x {element}>, ptr %from, align 1\n");
        for (int i = 0; i < count; i++)
        {
            code.Append($"  %e{i} = extractelement <{count} x {element}> %v, i32 {i}\n  %p{i} = getelementptr i8, ptr %to, i64 {(count - 1 - i) * size}\n");
            code.Append($"  store {element} %e{i}, ptr %p{i}, align 1\n");
        }

        using var program = Build(code.Append("  ret void\n}\n").ToString());
        byte[] from = Numbers(), to = new byte[24];
        fixed (byte* source = from, result = to)
        {
            program.Call("run", (nint)source, (nint)result);
        }

        Assert.Equal([.. Enumerable.Range(0, count).Reverse().SelectMany(i => from[(i * size)..((i + 1) * size)]), .. new byte[8]], to);
        string[] calls = MethodCode.CallsOf(program, "run");
        Assert.Equal(count, calls.Count(static call => call == "VectorStoreElement"));
        Assert.DoesNotContain("GetElement", calls);
    }

    /// <summary>A load stays before a store that may write there, and an element that has another use is one of its own.</summary>
    [Fact]
    public void AnElementThatIsNotOnlyMovedIsAScalar()
    {
        using var program = Build("""
            define i32 @run(ptr %from, ptr %to) {
              %v = load <4 x i32>, ptr %from, align 4
              %e = load i32, ptr %to, align 4
              store i32 7, ptr %to, align 4
              %w = insertelement <4 x i32> %v, i32 %e, i32 2
              store <4 x i32> %w, ptr %from, align 4
              %x = extractelement <4 x i32> %w, i32 1
              store i32 %x, ptr %to, align 4
              ret i32 %x
            }
            """);
        int[] from = [1, 2, 3, 4], to = [50];
        fixed (int* source = from, result = to)
        {
            Assert.Equal(2, program.Call("run", (nint)source, (nint)result));
        }

        Assert.Equal([1, 2, 50, 4], from);
        Assert.Equal([2], to);
        string[] calls = MethodCode.CallsOf(program, "run");
        Assert.DoesNotContain("VectorLoadElement", calls);
        Assert.DoesNotContain("VectorStoreElement", calls);
    }

    /// <summary>A store after an element's load leaves the two together, before it, where the vector is needed only later.</summary>
    [Fact]
    public void AnElementIsLoadedBeforeAStore()
    {
        using var program = Build("""
            define void @run(ptr %from, ptr %to) {
              %v = load <4 x i32>, ptr %from, align 4
              %e = load i32, ptr %to, align 4
              %w = insertelement <4 x i32> %v, i32 %e, i32 2
              store i32 7, ptr %to, align 4
              %x = add <4 x i32> %w, <i32 1, i32 1, i32 1, i32 1>
              store <4 x i32> %x, ptr %from, align 4
              ret void
            }
            """);
        int[] from = [1, 2, 3, 4], to = [50];
        fixed (int* source = from, result = to)
        {
            program.Call("run", (nint)source, (nint)result);
        }

        Assert.Equal([2, 3, 51, 5], from);
        Assert.Equal([7], to);
        Assert.Contains("VectorLoadElement", MethodCode.CallsOf(program, "run"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void ElementsAreWidenedAsTheyAreTaken(int bits)
    {
        using var program = Build($$"""
            define i64 @run(<{{128 / bits}} x i{{bits}}> %v) {
              %s = extractelement <{{128 / bits}} x i{{bits}}> %v, i32 1
              %u = extractelement <{{128 / bits}} x i{{bits}}> %v, i32 3
              %x = sext i{{bits}} %s to i64
              %y = zext i{{bits}} %u to i64
              %z = shl i64 %x, 34
              %r = add i64 %z, %y
              ret i64 %r
            }

            define i64 @all(ptr %from) {
              %v = load <{{128 / bits}} x i{{bits}}>, ptr %from, align 1
              %r = call i64 @run(<{{128 / bits}} x i{{bits}}> %v)
              ret i64 %r
            }
            """);
        byte[] from = new byte[16];
        BitConverter.GetBytes(-3).AsSpan(0, bits / 8).CopyTo(from.AsSpan(bits / 8));
        BitConverter.GetBytes(-2).AsSpan(0, bits / 8).CopyTo(from.AsSpan(3 * bits / 8));
        fixed (byte* source = from)
        {
            Assert.Equal((-3L << 34) + (uint)((1UL << bits) - 2), program.Call("all", (nint)source));
        }
    }

    /// <summary>A number in every element is made a vector once, and not taken out of one that has it as an element.</summary>
    [Theory]
    [MemberData(nameof(Elements))]
    public void ANumberIsPutInEveryElement(string element, int size)
    {
        foreach (int count in (int[])[16 / size, 32 / size])
        {
            string vector = $"<{count} x {element}>";
            using var program = Build($$"""
                define void @run(ptr %from, ptr %to) {
                  %e = load {{element}}, ptr %from, align 1
                  %v = insertelement {{vector}} poison, {{element}} %e, i64 0
                  %s = shufflevector {{vector}} %v, {{vector}} poison, <{{count}} x i32> zeroinitializer
                  store {{vector}} %s, ptr %to, align 1
                  ret void
                }
                """);
            byte[] from = Numbers(), to = new byte[count * size];
            fixed (byte* source = from, result = to)
            {
                program.Call("run", (nint)source, (nint)result);
            }

            Assert.Equal(Enumerable.Range(0, to.Length).Select(i => from[i % size]), to);
            string[] calls = MethodCode.CallsOf(program, "run");
            Assert.Contains("Create", calls);
            Assert.DoesNotContain("GetElement", calls);
        }
    }

    private static readonly short[] s_halves = [1, -2, 3, -4, 500, 600, -700, 800, 9, 10, 11, 12, 13, 14, 15, 16];

    /// <summary>Runs a function that takes 32 bytes in memory and writes others, and gives the 48 that begin 8 before the place it was given.</summary>
    private static short[] Halves(CompiledProgram program)
    {
        short[] from = [.. s_halves], to = new short[24];
        fixed (short* source = from, result = to)
        {
            program.Call("run", (nint)source, (nint)(result + 4));
        }

        return to;
    }

    /// <summary>
    /// Two vectors of 64 bits that are stored side by side, whichever is first and whatever their elements are, are one store,
    /// so that a load of both has to wait for one.
    /// </summary>
    [Theory]
    [InlineData(0, 8, "<4 x i16>")]
    [InlineData(8, 0, "<4 x i16>")]
    [InlineData(-8, 0, "<8 x i8>")]
    [InlineData(16, 8, "<2 x float>")]
    public void VectorsOf64BitsSideBySideAreStoredTogether(int first, int second, string type)
    {
        using var program = Build($$"""
            define void @run(ptr %from, ptr %to) {
              %a = load <4 x i16>, ptr %from, align 2
              %next = getelementptr i8, ptr %from, i64 8
              %b = load <4 x i16>, ptr %next, align 2
              %x = add <4 x i16> %a, %b
              %p = getelementptr i8, ptr %to, i64 {{first}}
              store <4 x i16> %x, ptr %p, align 2
              %y = sub <4 x i16> %a, %b
              %other = bitcast <4 x i16> %y to {{type}}
              %half = getelementptr i16, ptr %to, i64 {{(second / 2) - 1}}
              %q = getelementptr i8, ptr %half, i64 2
              store {{type}} %other, ptr %q, align 2
              ret void
            }
            """);
        var expected = new short[24];
        for (int i = 0; i < 4; i++)
        {
            expected[4 + (first / 2) + i] = (short)(s_halves[i] + s_halves[i + 4]);
            expected[4 + (second / 2) + i] = (short)(s_halves[i] - s_halves[i + 4]);
        }

        Assert.Equal(expected, Halves(program));
        string[] calls = MethodCode.CallsOf(program, "run");
        Assert.Single(calls, static call => call == "VectorStoreHalves");
        Assert.DoesNotContain("VectorStoreElement", calls);
    }

    [Fact]
    public void FourVectorsOf64BitsAreStoredInPairs()
    {
        var code = new StringBuilder("define void @run(ptr %from, ptr %to) {\n  %v = load <4 x i16>, ptr %from, align 2\n");
        for (int i = 0; i < 4; i++)
        {
            code.Append($"  %p{i} = getelementptr i8, ptr %to, i64 {i * 8}\n  %v{i} = mul <4 x i16> %v, splat (i16 {i + 2})\n  store <4 x i16> %v{i}, ptr %p{i}, align 2\n");
        }

        using var program = Build(code.Append("  ret void\n}\n").ToString());
        Assert.Equal([.. new short[4], .. Enumerable.Range(2, 4).SelectMany(static factor => s_halves[..4].Select(value => (short)(value * factor))), .. new short[4]], Halves(program));
        Assert.Equal(2, MethodCode.CallsOf(program, "run").Count(static call => call == "VectorStoreHalves"));
    }

    /// <summary>What is read or written between two stores, or a store that is volatile, leaves them two; so does a distance of not 8 bytes.</summary>
    [Theory]
    [InlineData("%between = load volatile i32, ptr %from, align 4", "store <4 x i16> %y, ptr %q, align 2", 8)]
    [InlineData("%z = load <4 x i16>, ptr %to, align 2", "store <4 x i16> %z, ptr %q, align 2", 8)]
    [InlineData("store i16 7, ptr %to, align 2", "store <4 x i16> %y, ptr %q, align 2", 8)]
    [InlineData("", "store volatile <4 x i16> %y, ptr %q, align 2", 8)]
    [InlineData("", "store <4 x i16> %y, ptr %q, align 2", 6)]
    [InlineData("", "store <4 x i16> %y, ptr %q, align 2", 16)]
    [InlineData("", "store <4 x i16> %y, ptr %q, align 2", 0)]
    public void OtherVectorsOf64BitsAreStoredByThemselves(string between, string store, int distance)
    {
        using var program = Build($$"""
            define void @run(ptr %from, ptr %to) {
              %a = load <4 x i16>, ptr %from, align 2
              %x = add <4 x i16> %a, splat (i16 1)
              %y = sub <4 x i16> %a, splat (i16 1)
              store <4 x i16> %x, ptr %to, align 2
              {{between}}
              %q = getelementptr i8, ptr %to, i64 {{distance}}
              {{store}}
              ret void
            }
            """);
        short[] first = [.. s_halves[..4].Select(static value => (short)(value + 1))];
        short[] second = store.Contains("%z", StringComparison.Ordinal) ? [.. first] : [.. s_halves[..4].Select(static value => (short)(value - 1))];
        var expected = new short[24];
        first.CopyTo(expected, 4);
        if (between.StartsWith("store", StringComparison.Ordinal))
        {
            expected[4] = 7;
        }

        second.CopyTo(expected, 4 + (distance / 2));
        Assert.Equal(expected, Halves(program));
        Assert.DoesNotContain("VectorStoreHalves", MethodCode.CallsOf(program, "run"));
    }

    /// <summary>A vector of fewer bytes than the elements that are stored has, with others that are not defined after it.</summary>
    [Theory]
    [InlineData(4, "i8")]
    [InlineData(2, "i16")]
    public void AVectorOf32BitsIsPartOfOneOf64(int count, string element)
    {
        string mask = string.Join(", ", Enumerable.Range(0, 2 * count).Select(i => i < count ? $"i32 {i}" : "i32 poison"));
        using var program = Build($$"""
            define void @run(ptr %from, ptr %to) {
              %a = load <1 x i64>, ptr %from, align 8
              %few = load <{{count}} x {{element}}>, ptr %from, align 2
              store <1 x i64> %a, ptr %to, align 8
              %more = shufflevector <{{count}} x {{element}}> %few, <{{count}} x {{element}}> poison, <{{2 * count}} x i32> <{{mask}}>
              %b = bitcast <{{2 * count}} x {{element}}> %more to <1 x i64>
              %q = getelementptr i8, ptr %to, i64 8
              store <1 x i64> %b, ptr %q, align 8
              ret void
            }
            """);
        short[] stored = Halves(program);
        Assert.Equal([.. s_halves[..4], .. s_halves[..2]], stored[4..10]);
        Assert.Equal(new short[4], stored[12..16]);
    }

    /// <summary>Addresses go around: stores half of all of them apart are not next to each other, and those on both sides of it are.</summary>
    [Fact]
    public void OffsetsOfStoresGoAround()
    {
        using var program = Build("""
            define void @run(ptr %from, ptr %to) {
              %a = load <4 x i16>, ptr %from, align 2
              %x = add <4 x i16> %a, splat (i16 1)
              %y = sub <4 x i16> %a, splat (i16 1)
              %far = getelementptr i8, ptr %to, i64 -9223372036854775808
              %p = getelementptr i8, ptr %far, i64 9223372036854775800
              %q = getelementptr i8, ptr %far, i64 -9223372036854775808
              %p8 = getelementptr i8, ptr %p, i64 8
              store <4 x i16> %x, ptr %p8, align 2
              %q8 = getelementptr i8, ptr %q, i64 8
              store <4 x i16> %y, ptr %q8, align 2
              ret void
            }
            define void @never(ptr %to, <4 x i16> %x, <4 x i16> %y) {
              store <4 x i16> %x, ptr %to, align 2
              %far = getelementptr i8, ptr %to, i64 -9223372036854775808
              store <4 x i16> %y, ptr %far, align 2
              ret void
            }
            """);
        Assert.Equal([.. new short[4], .. s_halves[..4].Select(static value => (short)(value + 1)), .. s_halves[..4].Select(static value => (short)(value - 1)), .. new short[12]], Halves(program));
        Assert.DoesNotContain("VectorStoreHalves", MethodCode.CallsOf(program, "never"));
    }

    /// <summary>A division by zero ends the function with an exception: what is stored before it is stored.</summary>
    [Fact]
    public void AStoreBeforeADivisionIsNotPutAfterIt()
    {
        using var program = Build("""
            define void @run(ptr %from, ptr %to) {
              %a = load <4 x i16>, ptr %from, align 2
              %zero = load i32, ptr %to, align 4
              store <4 x i16> %a, ptr %to, align 2
              %d = sdiv i32 7, %zero
              %x = insertelement <2 x i32> poison, i32 %d, i64 0
              %y = insertelement <2 x i32> %x, i32 %d, i64 1
              %q = getelementptr i8, ptr %to, i64 8
              store <2 x i32> %y, ptr %q, align 4
              ret void
            }
            """);
        Assert.DoesNotContain("VectorStoreHalves", MethodCode.CallsOf(program, "run"));
    }

    public static TheoryData<int, int, string, string, Func<ulong, ulong>> FirstOnes()
    {
        var all = new TheoryData<int, int, string, string, Func<ulong, ulong>>();
        foreach (int size in (int[])[4, 8])
        {
            for (int bits = 8; bits <= 32; bits *= 2)
            {
                int count = size * 8 / bits, width = bits;
                string vector = $"<{count} x i{bits}>";
                all.Add(count, bits, $"i{size * 8}", $"%r = bitcast {vector} %v to i{size * 8}", static all => all);
                all.Add(count, bits, vector, $"%r = or {vector} %v, zeroinitializer", static all => all);
                if (count > 1)
                {
                    all.Add(count, bits, $"i{bits}", $"%r = extractelement {vector} %v, i32 0", all => all & (ulong.MaxValue >> (64 - width)));
                }

                // (code without optimization has the index in a variable, of which the JIT knows the value)
                all.Add(count, bits, $"i{bits}", $"%r = extractelement {vector} %v, i32 %zero", all => all & (ulong.MaxValue >> (64 - width)));
                all.Add(count, bits, $"i{bits}", $"%i = xor i32 %zero, {count - 1}\n%r = extractelement {vector} %v, i32 %i", all => (all >> (width * (count - 1))) & (ulong.MaxValue >> (64 - width)));
                if (count > 1 && bits < 32)
                {
                    all.Add(count, bits, "i32", $"%e = extractelement {vector} %v, i32 0\n%r = sext i{bits} %e to i32", all => (uint)((int)((uint)all << (32 - width)) >> (32 - width)));
                    all.Add(count, bits, "i32", $"%e = extractelement {vector} %v, i32 0\n%r = zext i{bits} %e to i32", all => all & (ulong.MaxValue >> (64 - width)));
                    all.Add(count, bits, "i32", $"%e = extractelement {vector} %v, i32 1\n%r = zext i{bits} %e to i32", all => (all >> width) & (ulong.MaxValue >> (64 - width)));
                }
            }
        }

        return all;
    }

    /// <summary>
    /// The first element, or all of them as one integer, of a vector that was read as floating point into a register of its own:
    /// the JIT of .NET 10 moves that register as if it were one for integers, if the runtime's <c>ToScalar</c> asks for it.
    /// </summary>
    [Theory]
    [MemberData(nameof(FirstOnes))]
    public void TheFirstElementIsReadFromItsRegister(int count, int bits, string type, string code, Func<ulong, ulong> expected)
    {
        int size = count * bits / 8;
        string vector = $"<{count} x i{bits}>";
        using var program = Build($$"""
            declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)
            define void @run(ptr %from, ptr %to) {
              %a = alloca {{vector}}, align 8
              call void @llvm.memcpy.p0.p0.i64(ptr align 8 %a, ptr align 1 %from, i64 {{size}}, i1 false)
              %v = load {{vector}}, ptr %a, align 8
              %index = alloca i32, align 4
              store i32 0, ptr %index, align 4
              %zero = load i32, ptr %index, align 4
              {{code}}
              store {{type}} %r, ptr %to, align 1
              %w = load {{vector}}, ptr %a, align 8
              %behind = getelementptr i8, ptr %to, i64 8
              store {{vector}} %w, ptr %behind, align 1
              ret void
            }
            """);
        ulong from = size == 4 ? 0x9A8B_7C6D : 0xF1E2_D3C4_9A8B_7C6D;
        ulong* to = stackalloc ulong[2];
        program.Call("run", (nint)(&from), (nint)to);
        Assert.Equal((expected(from), from), (to[0], to[1]));
    }

    /// <summary>
    /// Each element by an index that is not known. One that the vector does not have gives any value, and is no fault: LLVM moves
    /// such an instruction before the condition that keeps the index within the vector.
    /// </summary>
    [Theory]
    [InlineData(4, 8)]
    [InlineData(8, 8)]
    [InlineData(16, 8)]
    [InlineData(32, 8)]
    [InlineData(2, 16)]
    [InlineData(4, 16)]
    [InlineData(8, 16)]
    [InlineData(1, 32)]
    [InlineData(2, 32)]
    [InlineData(4, 32)]
    [InlineData(1, 64)]
    [InlineData(2, 64)]
    [InlineData(4, 64)]
    public void ElementsAreFoundByAnIndex(int count, int bits)
    {
        string vector = $"<{count} x i{bits}>";
        using var program = Build($$"""
            define i64 @get(ptr %from, i32 %index) {
              %v = load {{vector}}, ptr %from, align 1
              %e = extractelement {{vector}} %v, i32 %index
              %r = {{(bits == 64 ? "or i64 %e, 0" : $"zext i{bits} %e to i64")}}
              ret i64 %r
            }
            define i64 @signed(ptr %from, i32 %index) {
              %v = load {{vector}}, ptr %from, align 1
              %e = extractelement {{vector}} %v, i32 %index
              %r = {{(bits == 64 ? "or i64 %e, 0" : $"sext i{bits} %e to i64")}}
              ret i64 %r
            }
            define void @set(ptr %from, i32 %index, i64 %value, ptr %to) {
              %v = load {{vector}}, ptr %from, align 1
              %e = {{(bits == 64 ? "or i64 %value, 0" : $"trunc i64 %value to i{bits}")}}
              %r = insertelement {{vector}} %v, i{{bits}} %e, i32 %index
              store {{vector}} %r, ptr %to, align 1
              ret void
            }
            """);
        int size = bits / 8;
        byte[] from = [.. Enumerable.Range(0, 64).Select(static i => (byte)((i * 37) + 133))];
        long number = 0x71F2_E3D4_C5B6_A798;
        fixed (byte* source = from)
        {
            for (int i = 0; i < count; i++)
            {
                long bytes = 0;
                from.AsSpan(i * size, size).CopyTo(new Span<byte>(&bytes, 8));
                Assert.Equal(bytes, program.Call("get", (nint)source, i));
                Assert.Equal(bytes << (64 - bits) >> (64 - bits), program.Call("signed", (nint)source, i));
                byte[] to = new byte[64], expected = [.. from[..(count * size)], .. new byte[64 - (count * size)]];
                new Span<byte>(&number, size).CopyTo(expected.AsSpan(i * size));
                fixed (byte* result = to)
                {
                    program.Call("set", (nint)source, i, number, (nint)result);
                }

                Assert.Equal(expected, to);
            }

            byte[] any = new byte[64];
            fixed (byte* result = any)
            {
                foreach (int outside in (int[])[count, 1000, -1])
                {
                    program.Call("get", (nint)source, outside);
                    program.Call("set", (nint)source, outside, number, (nint)result);
                }
            }
        }
    }

    /// <summary>The first element by an index in a variable, of which the JIT finds out that it is 0 (<c>int i = 0; return a[i];</c> at <c>-O0</c>).</summary>
    [Theory]
    [InlineData(4, 8)]
    [InlineData(8, 8)]
    [InlineData(2, 16)]
    [InlineData(4, 16)]
    [InlineData(1, 32)]
    [InlineData(2, 32)]
    [InlineData(1, 64)]
    public void TheFirstElementIsFoundByAnIndexThatTheJitKnows(int count, int bits)
    {
        int size = count * bits / 8;
        string vector = $"<{count} x i{bits}>";
        using var program = Build($$"""
            declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)
            define i64 @run(ptr %from) {
              %a = alloca {{vector}}, align 8
              %index = alloca i32, align 4
              call void @llvm.memcpy.p0.p0.i64(ptr align 8 %a, ptr align 1 %from, i64 {{size}}, i1 false)
              store i32 0, ptr %index, align 4
              %v = load {{vector}}, ptr %a, align 8
              %i = load i32, ptr %index, align 4
              %e = extractelement {{vector}} %v, i32 %i
              %r = {{(bits == 64 ? "or i64 %e, 0" : $"zext i{bits} %e to i64")}}
              ret i64 %r
            }
            """);
        ulong from = 0xF1E2_D3C4_9A8B_7C6D;
        Assert.Equal(from & (ulong.MaxValue >> (64 - bits)), (ulong)(long)program.Call("run", (nint)(&from))!);
    }
}
