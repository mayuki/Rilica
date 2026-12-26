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
}
