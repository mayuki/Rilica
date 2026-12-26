using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Vectors that are no whole vector of the runtime: loaded and stored in moves of the sizes that a processor has, no byte
/// more and none less, and elements cut to narrower ones.
/// </summary>
public abstract unsafe class VectorSizeTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private CompiledProgram Build(string code) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + code), "size.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });

    public static TheoryData<int, int> Sizes()
    {
        var data = new TheoryData<int, int>();
        foreach (int bits in (int[])[8, 16, 32, 64])
        {
            for (int count = 1; count * bits <= 512; count += count * bits < 128 ? 1 : 64 / bits)
            {
                data.Add(count, bits);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AVectorIsLoadedAndStoredInItsOwnBytes(int count, int bits)
    {
        // The sum, so that the vector is one in between
        string type = $"<{count} x i{bits}>";
        using var program = Build($$"""
            define void @run(ptr %from, ptr %to) {
              %a = load {{type}}, ptr %from, align 1
              %r = add {{type}} %a, %a
              store {{type}} %r, ptr %to, align 1
              ret void
            }
            """);
        int size = count * bits / 8;
        byte[] from = [.. Enumerable.Range(0, 96).Select(static i => (byte)((i * 37) + 5))], to = new byte[96];
        Array.Fill(to, (byte)0xA5);
        fixed (byte* source = from, result = to)
        {
            program.Call("run", (nint)(source + 7), (nint)(result + 9));
        }

        for (int i = 0; i < to.Length; i++)
        {
            int at = i - 9;
            byte expected = 0xA5;
            if (at >= 0 && at < size)
            {
                // (twice an element: each byte with the highest bit of the one before it in the element)
                expected = (byte)((from[at + 7] << 1) | (at % (bits / 8) == 0 ? 0 : from[at + 6] >> 7));
            }

            Assert.True(to[i] == expected, $"byte {at} is {to[i]:x2} and not {expected:x2}");
        }

        // Without a detour through a local that is written in other pieces
        Assert.DoesNotContain("MemoryCopy", MethodCode.CallsOf(program, "run"));
    }

    [Theory]
    [InlineData(32, 16, 8)]
    [InlineData(16, 32, 16)]
    [InlineData(16, 32, 8)]
    [InlineData(12, 32, 8)]
    [InlineData(8, 64, 32)]
    [InlineData(8, 64, 16)]
    [InlineData(8, 64, 8)]
    [InlineData(16, 16, 8)]
    [InlineData(8, 32, 16)]
    [InlineData(8, 32, 8)]
    [InlineData(4, 64, 32)]
    [InlineData(4, 64, 16)]
    [InlineData(4, 64, 8)]
    [InlineData(3, 64, 8)]
    [InlineData(48, 32, 8)]
    public void ElementsAreCutToTheirLowerBits(int count, int fromBits, int toBits)
    {
        string wide = $"<{count} x i{fromBits}>", narrow = $"<{count} x i{toBits}>";
        using var program = Build($$"""
            define void @run(ptr %from, ptr %to) {
              %a = load {{wide}}, ptr %from, align 1
              %r = trunc {{wide}} %a to {{narrow}}
              store {{narrow}} %r, ptr %to, align 1
              ret void
            }
            """);
        byte[] from = [.. Enumerable.Range(0, count * fromBits / 8).Select(static i => (byte)((i * 53) + 131))], to = new byte[count * toBits / 8];
        fixed (byte* source = from, result = to)
        {
            program.Call("run", (nint)source, (nint)result);
        }

        for (int i = 0; i < count; i++)
        {
            Assert.Equal(from.AsSpan(i * fromBits / 8, toBits / 8), to.AsSpan(i * toBits / 8, toBits / 8));
        }
    }
}

public class VectorSizeTestsWith128Bits() : VectorSizeTests(128);

public class VectorSizeTestsWith256Bits() : VectorSizeTests(256);

public class VectorSizeTestsWith512Bits() : VectorSizeTests(512);
