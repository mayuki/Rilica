using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// One bit of a vector, as LLVM asks for the lowest bit of an element: of the vector as one of truth values (<c>bitcast &lt;8 x i8&gt; ... to &lt;64 x i1&gt;</c>).
/// Rust's programs have it where a structure of <c>bool</c>s is compared as a whole and then looked at field by field.
/// </summary>
public sealed unsafe class BitOfVectorTests
{
    private static byte[] Run(string type, int bits, Func<int, string> bitOf)
    {
        var code = new StringBuilder(
            $$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define void @run(ptr %from, ptr %to) {
              %v = load {{type}}, ptr %from, align 1

            """);
        for (int i = 0; i < bits; i++)
        {
            code.Append($"  %p{i} = getelementptr i8, ptr %to, i64 {i}\n{bitOf(i)}  %b{i} = zext i1 %is{i} to i8\n  store i8 %b{i}, ptr %p{i}, align 1\n");
        }

        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(code.Append("  ret void\n}\n").ToString()), "bits.ll")],
            new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host });
        byte[] from = From(bits), made = new byte[bits];
        fixed (byte* source = from, result = made)
        {
            program.Call("run", (nint)source, (nint)result);
        }

        return made;
    }

    private static byte[] From(int bits) => [.. Enumerable.Range(0, bits / 8).Select(static i => (byte)((i * 73) + 0x59))];

    private static byte[] BitsOf(byte[] from) => [.. Enumerable.Range(0, from.Length * 8).Select(i => (byte)((from[i / 8] >> (i % 8)) & 1))];

    /// <summary>Every bit of vectors that are one register, half of one, several, or no whole one.</summary>
    [Theory]
    [InlineData("<8 x i8>", 64)]
    [InlineData("<4 x i8>", 32)]
    [InlineData("<16 x i8>", 128)]
    [InlineData("<12 x i8>", 96)]
    [InlineData("<32 x i8>", 256)]
    [InlineData("<4 x i16>", 64)]
    [InlineData("<4 x i32>", 128)]
    [InlineData("<1 x i64>", 64)]
    [InlineData("<4 x i64>", 256)]
    [InlineData("<2 x float>", 64)]
    [InlineData("<2 x double>", 128)]
    [InlineData("i64", 64)]
    [InlineData("i128", 128)]
    [InlineData("double", 64)]
    public void IsThatOfTheElementWhichHasIt(string type, int bits)
    {
        byte[] made = Run(type, bits, i => $"  %m{i} = bitcast {type} %v to <{bits} x i1>\n  %is{i} = extractelement <{bits} x i1> %m{i}, i64 {i}\n");
        Assert.Equal(BitsOf(From(bits)), made);
    }

    /// <summary>One bitcast for all, whose vector has more users than one.</summary>
    [Fact]
    public void IsTakenOfOneVectorForAll()
    {
        const int bits = 64;
        byte[] made = Run("<8 x i8>", bits, static i => $"{(i == 0 ? "  %m = bitcast <8 x i8> %v to <64 x i1>\n" : "")}  %is{i} = extractelement <64 x i1> %m, i32 {i}\n");
        Assert.Equal(BitsOf(From(bits)), made);
    }

    /// <summary>A type without operations is named as such here too, with the others of the program.</summary>
    [Fact]
    public void IsNotTakenOfATypeThatIsNotSupported() =>
        Assert.Contains(
            "bfloat", Assert.Throws<CompileException>(() => Run("<4 x bfloat>", 64, static i => $"  %m{i} = bitcast <4 x bfloat> %v to <64 x i1>\n  %is{i} = extractelement <64 x i1> %m{i}, i64 {i}\n")).Message);
}
