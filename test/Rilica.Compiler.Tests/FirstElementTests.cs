using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A number as the first element of a vector whose others are not defined: from a register or from memory, and never by the instruction of Arm64 that sets one
/// element, which waits for what the register had before.
/// </summary>
public unsafe class FirstElementTests
{
    private static CompiledProgram Build(string code) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define void @run(ptr %from, ptr %to, i64 %number) {
              {{code}}
              ret void
            }
            """), "first.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>What is above the bits of an element in the number is not cut off, and does not come into the element.</summary>
    [Theory]
    [InlineData(8, 16)]
    [InlineData(8, 4)]
    [InlineData(16, 8)]
    [InlineData(16, 2)]
    [InlineData(32, 4)]
    [InlineData(32, 2)]
    [InlineData(64, 2)]
    public void OfARegister(int bits, int count)
    {
        using var program = Build($$"""
              %n = {{(bits == 64 ? "add i64 %number, 1" : $"trunc i64 %number to i{bits}")}}
              %one = insertelement <{{count}} x i{{bits}}> poison, i{{bits}} %n, i64 0
              %v = load <{{count}} x i{{bits}}>, ptr %from, align 1
              %s = shufflevector <{{count}} x i{{bits}}> %one, <{{count}} x i{{bits}}> %v, <{{count}} x i32> <i32 0{{string.Concat(Enumerable.Range(count + 1, count - 1).Select(static i => $", i32 {i}"))}}>
              store <{{count}} x i{{bits}}> %s, ptr %to, align 1
            """);
        string[] calls = MethodCode.CallsOf(program, "run");
        Assert.Contains(bits == 64 ? "Int64BitsToDouble" : "VectorOfFirst", calls);
        Assert.DoesNotContain("CreateScalar", calls);
        byte[] from = [.. Enumerable.Range(1, 16).Select(static i => (byte)(i * 37))], to = new byte[16];
        const long Number = 0x7766554433221188;
        fixed (byte* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, Number);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(i > 0 ? Of(a, i) : ((ulong)Number + (bits == 64 ? 1u : 0u)) & (ulong.MaxValue >> (64 - bits)), Of(b, i));
            }
        }

        ulong Of(byte* elements, int i) => bits switch { 8 => elements[i], 16 => ((ushort*)elements)[i], 32 => ((uint*)elements)[i], _ => ((ulong*)elements)[i] };
    }

    /// <summary>
    /// Elements from places of memory that are apart, at the end of a row: no more is read than an element has.
    /// </summary>
    [Theory]
    [InlineData(8, "VectorLoadFirst8")]
    [InlineData(16, "VectorLoadFirst16")]
    public void OfMemory(int bits, string load)
    {
        int count = 128 / bits, size = bits / 8;
        var code = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            code.AppendLine($"%p{i} = getelementptr i8, ptr %from, i64 {2 * i * size}").AppendLine($"%n{i} = load i{bits}, ptr %p{i}, align 1");
            code.AppendLine($"%v{i} = insertelement <{count} x i{bits}> {(i == 0 ? "poison" : $"%v{i - 1}")}, i{bits} %n{i}, i64 {i}");
        }

        using var program = Build($"{code}store <{count} x i{bits}> %v{count - 1}, ptr %to, align 1");
        Assert.Contains(load, MethodCode.CallsOf(program, "run"));
        byte[] from = [.. Enumerable.Range(1, 32).Select(static i => (byte)(i * 37))], to = new byte[16];
        fixed (byte* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, 0L);
        }

        Assert.Equal(from.Chunk(2 * size).SelectMany(each => each[..size]), to);
    }

    /// <summary>Vectors of one or two bytes as a whole.</summary>
    [Fact]
    public void OfVectorsThatAreSmall()
    {
        using var program = Build("""
              %a = load <2 x i8>, ptr %from, align 1
              %p = getelementptr i8, ptr %from, i64 5
              %b = load <1 x i8>, ptr %p, align 1
              %c = shufflevector <1 x i8> %b, <1 x i8> poison, <2 x i32> zeroinitializer
              %d = add <2 x i8> %a, %c
              store <2 x i8> %d, ptr %to, align 1
            """);
        byte[] from = [250, 3, 99, 99, 99, 7, 99, 99], to = new byte[4];
        fixed (byte* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, 0L);
        }

        Assert.Equal([1, 10, 0, 0], to);
    }
}
