using System.Numerics;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Steps on vectors that Arm64 has one instruction for (<c>FusedOperations</c>): that the runtime's method for it is
/// called, and computes what the steps do, on any processor.
/// </summary>
public abstract unsafe class FusedOperationTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>
    /// Runs code that makes <c>%r</c> of two vectors with elements of so many bits (<c>%a</c> and <c>%b</c>) and of one with
    /// elements of twice as many (<c>%c</c>), and compares each element. Gives the methods that the code calls.
    /// </summary>
    private string[] Run(int count, int bits, string code, Func<BigInteger, BigInteger, BigInteger, BigInteger> expected, bool isSigned, int resultCount = 0)
    {
        string narrow = $"<{count} x i{bits}>";
        resultCount = resultCount == 0 ? count : resultCount;
        string wide = $"<{resultCount} x i{2 * bits}>";
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            {{Header}}
            define void @run(ptr %first, ptr %second, ptr %third, ptr %to) {
              %a = load {{narrow}}, ptr %first, align 1
              %b = load {{narrow}}, ptr %second, align 1
              %c = load {{wide}}, ptr %third, align 1
              {{code}}
              store {{wide}} %r, ptr %to, align 1
              ret void
            }
            """), "fused.ll")],
            new CompiledProgram.Options
            {
                Link = static options => options.AddressModel = AddressModel.Host,
                Compile = options => options.WidestVector = widest,
            });

        int size = bits / 8;
        byte[] first = new byte[count * size], second = new byte[count * size], third = new byte[resultCount * 2 * size], result = new byte[resultCount * 2 * size];
        for (int round = 0; round < 64; round++)
        {
            for (int i = 0; i < count; i++)
            {
                Number((round * 7) + (i * 3)).AsSpan(0, size).CopyTo(first.AsSpan(i * size));
                Number((round * 5) + (i * 11) + (round / 9)).AsSpan(0, size).CopyTo(second.AsSpan(i * size));
            }

            for (int i = 0; i < resultCount; i++)
            {
                Number((round * 3) + i + 5).AsSpan(0, 2 * size).CopyTo(third.AsSpan(i * 2 * size));
            }

            fixed (byte* a = first, b = second, c = third, r = result)
            {
                program.Call("run", (nint)a, (nint)b, (nint)c, (nint)r);
            }

            int start = count - resultCount;
            for (int i = 0; i < resultCount; i++)
            {
                BigInteger x = Element(first, start + i, size, isSigned), y = Element(second, start + i, size, isSigned), z = Element(third, i, 2 * size, true);
                var mask = (BigInteger.One << (2 * bits)) - 1;
                var value = expected(x, y, z) & mask;
                Assert.True(value == Element(result, i, 2 * size, false), $"{x}, {y}, {z}: {Element(result, i, 2 * size, false)} and not {value} at {i} of {code}");
            }
        }

        return MethodCode.CallsOf(program, "run");

        // (both ends of each size, and what is between)
        static byte[] Number(int i) => BitConverter.GetBytes((i % 12) switch
        {
            0 => 0,
            1 => -1,
            2 => 0x7F7F7F7F7F7F7F7F,
            3 => unchecked((long)0x8080808080808080),
            4 => long.MaxValue,
            5 => long.MinValue,
            6 => 0x7FFF7FFF7FFF7FFF,
            7 => unchecked((long)0x8000800080008000),
            8 => 1,
            _ => i * 0x1234567_89ABCDEF,
        });

        static BigInteger Element(byte[] bytes, int index, int size, bool isSigned) => new(bytes.AsSpan(index * size, size), isUnsigned: !isSigned);
    }

    /// <summary>The method that is called: by itself, for all of 256 bits, or not where the vectors are cut into more.</summary>
    private void Check(string[] calls, string method, int count, int bits, bool isNamedByWidth = true)
    {
        int size = 2 * bits * count;
        string expected = size > 128 && widest >= 256 && isNamedByWidth ? method + "256" : method;
        if (size <= widest && size <= 256)
        {
            Assert.Equal(1, calls.Count(call => call == expected));
            Assert.DoesNotContain("op_Addition", calls);
        }
        else if (size <= 256)
        {
            // (both halves of what is narrow, each by itself)
            Assert.Equal(1, calls.Count(call => call == method));
            Assert.Equal(1, calls.Count(call => call == (method.Contains("And", StringComparison.Ordinal) ? method.Replace("And", "UpperAnd") : method + "Upper")));
        }
    }

    public static TheoryData<int, int, bool> Shapes()
    {
        var shapes = new TheoryData<int, int, bool>();
        foreach (int bits in (int[])[8, 16, 32])
        {
            foreach (int size in (int[])[32, 64, 128, 256])
            {
                if (size > bits)
                {
                    shapes.Add(size / bits, bits, false);
                    shapes.Add(size / bits, bits, true);
                }
            }
        }

        return shapes;
    }

    private static string Widen(string name, string from, int count, int bits, bool isSigned) =>
        $"%{name} = {(isSigned ? "sext" : "zext")} <{count} x i{bits}> %{from} to <{count} x i{2 * bits}>\n";

    [Theory]
    [MemberData(nameof(Shapes))]
    public void ElementsAreWidenedAndAdded(int count, int bits, bool isSigned)
    {
        string type = $"<{count} x i{2 * bits}>", x = Widen("x", "a", count, bits, isSigned), y = Widen("y", "b", count, bits, isSigned);
        Check(Run(count, bits, $"{x}%r = add {type} %c, %x", static (a, _, c) => c + a, isSigned), "VectorAddWidened", count, bits, isNamedByWidth: false);
        Check(Run(count, bits, $"{x}%r = add {type} %x, %c", static (a, _, c) => c + a, isSigned), "VectorAddWidened", count, bits, isNamedByWidth: false);
        var sum = Run(count, bits, $"{x}{y}%r = add {type} %x, %y", static (a, b, _) => a + b, isSigned);
        var difference = Run(count, bits, $"{x}{y}%r = sub {type} %x, %y", static (a, b, _) => a - b, isSigned);
        if (bits < 32)
        {
            Check(sum, "VectorAddBothWidened", count, bits);
            Check(difference, "VectorSubtractBothWidened", count, bits);
        }

        // (one with a sign and one without are each widened in its way)
        Run(count, bits, $"{x}{Widen("y", "b", count, bits, !isSigned)}%r = add {type} %x, %y", (a, b, _) => a + (isSigned ? b & ((BigInteger.One << bits) - 1) : Signed(b, bits)), isSigned);
        Run(count, bits, $"{x}%r = sub {type} %c, %x", static (a, _, c) => c - a, isSigned);
        Run(count, bits, $"{x}%r = add {type} %x, %x", static (a, _, _) => a + a, isSigned);
    }

    private static BigInteger Signed(BigInteger value, int bits) => value >= BigInteger.One << (bits - 1) ? value - (BigInteger.One << bits) : value;

    [Theory]
    [MemberData(nameof(Shapes))]
    public void ProductsOfWidenedElementsAreAdded(int count, int bits, bool isSigned)
    {
        string type = $"<{count} x i{2 * bits}>", x = Widen("x", "a", count, bits, isSigned), y = Widen("y", "b", count, bits, isSigned);
        string product = $"{x}{y}%p = mul {type} %x, %y\n";
        int[] numbers = isSigned ? [3, -7, 127, -128, 0, 1, -1, 90] : [3, 7, 127, 128, 0, 1, 255, 90];
        string by = $"{x}%p = mul {type} %x, <{string.Join(", ", Enumerable.Range(0, count).Select(i => $"i{2 * bits} {numbers[i % 8]}"))}>\n";

        var one = Run(count, bits, $"{x}{y}%r = mul {type} %x, %y", static (a, b, _) => a * b, isSigned);
        var added = Run(count, bits, $"{product}%r = add {type} %c, %p", static (a, b, c) => c + (a * b), isSigned);
        var taken = Run(count, bits, $"{product}%r = sub {type} %c, %p", static (a, b, c) => c - (a * b), isSigned);
        Run(count, bits, $"{product}%r = sub {type} %p, %c", static (a, b, c) => (a * b) - c, isSigned);
        Run(count, bits, $"{product}%q = add {type} %c, %p\n%r = xor {type} %q, %p", static (a, b, c) => (c + (a * b)) ^ (a * b), isSigned);
        if (bits < 32)
        {
            // (where both halves are multiplied and have a sign, the lower one's is another for x64)
            Check([.. one.Select(static call => call == "VectorMultiplyWidenedLower" ? "VectorMultiplyWidened" : call)], "VectorMultiplyWidened", count, bits);
            Check(added, "VectorMultiplyWidenedAndAdd", count, bits, isNamedByWidth: false);
            Check(taken, "VectorMultiplyWidenedAndSubtract", count, bits, isNamedByWidth: false);
        }

        // By constants, which differ from place to place
        for (int round = 0; round < 2; round++)
        {
            string code = round == 0 ? $"{by}%r = add {type} %p, %c" : $"{by}%r = sub {type} %c, %p";
            int place = 0;
            var calls = Run(
                count, bits, code,
                (a, _, c) => numbers[place++ % count % 8] * a is var made && round == 0 ? c + made : c - made,
                isSigned);
            if (bits < 32 && Math.Min(2 * bits * count, widest) <= 256)
            {
                Assert.Contains(calls, static call => call.StartsWith("VectorMultiplyWidened", StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void ProductsAreAdded(int count, int bits, bool isSigned)
    {
        // (of elements that were computed with as many bits)
        string type = $"<{count} x i{2 * bits}>";
        string code = $"{Widen("x", "a", count, bits, isSigned)}{Widen("y", "b", count, bits, isSigned)}%s = xor {type} %x, %y\n%p = mul {type} %s, %x\n";
        var added = Run(count, bits, $"{code}%r = add {type} %p, %c", static (a, b, c) => c + ((a ^ b) * a), isSigned);
        var taken = Run(count, bits, $"{code}%r = sub {type} %c, %p", static (a, b, c) => c - ((a ^ b) * a), isSigned);
        if (bits < 32 && 2 * bits * count <= 256)
        {
            Assert.Equal(2 * bits * count > widest ? 2 : 1, added.Count(static call => call == "VectorMultiplyAndAdd"));
            Assert.Equal(2 * bits * count > widest ? 2 : 1, taken.Count(static call => call == "VectorMultiplyAndSubtract"));
        }
    }

    /// <summary>The upper half of a vector is taken from where it is.</summary>
    [Theory]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(16, false)]
    [InlineData(16, true)]
    public void UpperHalvesAreTakenFromWhereTheyAre(int bits, bool isSigned)
    {
        int all = 128 / bits, count = all / 2;
        string type = $"<{count} x i{2 * bits}>", places = string.Join(", ", Enumerable.Range(count, count).Select(static i => $"i32 {i}"));
        string x = $"%u = shufflevector <{all} x i{bits}> %a, <{all} x i{bits}> poison, <{count} x i32> <{places}>\n{Widen("x", "u", count, bits, isSigned)}";
        string y = $"%v = shufflevector <{all} x i{bits}> %b, <{all} x i{bits}> poison, <{count} x i32> <{places}>\n{Widen("y", "v", count, bits, isSigned)}";
        Assert.Contains("VectorAddWidenedUpper", Run(all, bits, $"{x}%r = add {type} %c, %x", static (a, _, c) => c + a, isSigned, count));
        Assert.Contains("VectorAddBothWidenedUpper", Run(all, bits, $"{x}{y}%r = add {type} %x, %y", static (a, b, _) => a + b, isSigned, count));
        Assert.Contains("VectorSubtractBothWidenedUpper", Run(all, bits, $"{x}{y}%r = sub {type} %x, %y", static (a, b, _) => a - b, isSigned, count));
        Assert.Contains("VectorMultiplyWidenedUpper", Run(all, bits, $"{x}{y}%r = mul {type} %x, %y", static (a, b, _) => a * b, isSigned, count));
        Assert.Contains(
            "VectorMultiplyWidenedUpperAndAdd", Run(all, bits, $"{x}{y}%p = mul {type} %x, %y\n%r = add {type} %p, %c", static (a, b, c) => c + (a * b), isSigned, count));
        Assert.Contains(
            "VectorMultiplyWidenedUpperAndSubtract", Run(all, bits, $"{x}{y}%p = mul {type} %x, %y\n%r = sub {type} %c, %p", static (a, b, c) => c - (a * b), isSigned, count));
        string numbers = string.Join(", ", Enumerable.Repeat($"i{2 * bits} 77", count));
        Run(all, bits, $"{x}%p = mul {type} %x, <{numbers}>\n%r = add {type} %p, %c", static (a, _, c) => c + (a * 77), isSigned, count);
    }

    /// <summary>Bytes that become 32 bits for a sum, in two steps of which the second is the sum's.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void ElementsOfAQuarterAreWidenedTwice(int count)
    {
        string half = $"<{count} x i16>", type = $"<{count} x i32>";
        var calls = Run(
            count, 16, $"%n = trunc {half} %a to <{count} x i8>\n%w = zext <{count} x i8> %n to {type}\n%r = add {type} %w, %c", static (a, _, c) => c + (a & 255), isSigned: false);
        Assert.Contains("VectorAddWidened", calls);
    }
}

public class FusedOperationTestsWith128Bits() : FusedOperationTests(128);

public class FusedOperationTestsWith256Bits() : FusedOperationTests(256);

public class FusedOperationTestsWith512Bits() : FusedOperationTests(512);
