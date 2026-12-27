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
public abstract unsafe partial class FusedOperationTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>
    /// Runs code that makes <c>%r</c> of two vectors with elements of so many bits (<c>%a</c> and <c>%b</c>) and of one with
    /// elements of twice as many (<c>%c</c>), and compares each element. Gives the methods that the code calls.
    /// </summary>
    private string[] Run(int count, int bits, string code, Func<BigInteger, BigInteger, BigInteger, BigInteger> expected, bool isSigned, int resultCount = 0) => Run(
        count, bits, resultCount == 0 ? count : resultCount, 2 * bits, 2 * bits, code,
        (i, a, b, c) => expected(a(i + (resultCount == 0 ? 0 : count - resultCount)), b(i + (resultCount == 0 ? 0 : count - resultCount)), c(i)), isSigned);

    /// <summary>
    /// The same with a result of <paramref name="resultCount"/> elements, <c>%c</c> of as many and any number of bits, and
    /// what is expected by the place of an element.
    /// </summary>
    private string[] Run(
        int count,
        int bits,
        int resultCount,
        int resultBits,
        int thirdBits,
        string code,
        Func<int, Func<int, BigInteger>, Func<int, BigInteger>, Func<int, BigInteger>, BigInteger> expected,
        bool isSigned)
    {
        string type = $"<{count} x i{bits}>", thirdType = $"<{resultCount} x i{thirdBits}>", resultType = $"<{resultCount} x i{resultBits}>";
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            {{Header}}
            define void @run(ptr %first, ptr %second, ptr %third, ptr %to) {
              %a = load {{type}}, ptr %first, align 1
              %b = load {{type}}, ptr %second, align 1
              %c = load {{thirdType}}, ptr %third, align 1
              {{code}}
              store {{resultType}} %r, ptr %to, align 1
              ret void
            }
            """), "fused.ll")],
            new CompiledProgram.Options
            {
                Link = static options => options.AddressModel = AddressModel.Host,
                Compile = options => options.WidestVector = widest,
            });

        int size = bits / 8, thirdSize = thirdBits / 8, resultSize = resultBits / 8;
        byte[] first = new byte[count * size], second = new byte[count * size], third = new byte[resultCount * thirdSize], result = new byte[resultCount * resultSize];
        for (int round = 0; round < 64; round++)
        {
            for (int i = 0; i < count; i++)
            {
                Number((round * 7) + (i * 3)).AsSpan(0, size).CopyTo(first.AsSpan(i * size));
                Number((round * 5) + (i * 11) + (round / 9)).AsSpan(0, size).CopyTo(second.AsSpan(i * size));
            }

            for (int i = 0; i < resultCount; i++)
            {
                Number((round * 3) + i + 5).AsSpan(0, thirdSize).CopyTo(third.AsSpan(i * thirdSize));
            }

            fixed (byte* a = first, b = second, c = third, r = result)
            {
                program.Call("run", (nint)a, (nint)b, (nint)c, (nint)r);
            }

            var mask = (BigInteger.One << resultBits) - 1;
            for (int i = 0; i < resultCount; i++)
            {
                var value = expected(
                    i,
                    index => Element(first, index, size, isSigned),
                    index => Element(second, index, size, isSigned),
                    index => Element(third, index, thirdSize, isSigned)) & mask;
                Assert.True(value == Element(result, i, resultSize, false), $"{Element(result, i, resultSize, false)} and not {value} at {i} of {code} in round {round}");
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

    [Theory]
    [MemberData(nameof(Shapes))]
    public void ElementsAreWidenedAndShifted(int count, int bits, bool isSigned)
    {
        string type = $"<{count} x i{2 * bits}>", x = Widen("x", "a", count, bits, isSigned);
        foreach (int by in (int[])[1, bits - 1, bits, (2 * bits) - 1])
        {
            string places = string.Join(", ", Enumerable.Repeat($"i{2 * bits} {by}", count));
            var calls = Run(count, bits, $"{x}%r = shl {type} %x, <{places}>", (a, _, _) => a << by, isSigned);
            int size = 2 * bits * count;
            if (Math.Min(size, widest) <= 128 && size <= 256)
            {
                // (the instruction shifts by less than an element of what is widened has bits)
                Assert.Equal(by < bits ? 1 : 0, calls.Count(static call => call == "VectorShiftLeftWidened"));
                Assert.Equal(by < bits && size > widest ? 1 : 0, calls.Count(static call => call == "VectorShiftLeftWidenedUpper"));
            }

            // What is widened and used otherwise too is widened by itself
            Run(count, bits, $"{x}%s = shl {type} %x, <{places}>\n%r = xor {type} %s, %x", (a, _, _) => (a << by) ^ a, isSigned);
        }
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
        Assert.Contains(
            "VectorShiftLeftWidenedUpper",
            Run(all, bits, $"{x}%r = shl {type} %x, <{string.Join(", ", Enumerable.Repeat($"i{2 * bits} 3", count))}>", static (a, _, _) => a << 3, isSigned, count));
        Assert.Contains("VectorMultiplyWidenedUpper", Run(all, bits, $"{x}{y}%r = mul {type} %x, %y", static (a, b, _) => a * b, isSigned, count));
        Assert.Contains(
            "VectorMultiplyWidenedUpperAndAdd", Run(all, bits, $"{x}{y}%p = mul {type} %x, %y\n%r = add {type} %p, %c", static (a, b, c) => c + (a * b), isSigned, count));
        Assert.Contains(
            "VectorMultiplyWidenedUpperAndSubtract", Run(all, bits, $"{x}{y}%p = mul {type} %x, %y\n%r = sub {type} %c, %p", static (a, b, c) => c - (a * b), isSigned, count));
        string numbers = string.Join(", ", Enumerable.Repeat($"i{2 * bits} 77", count));
        Run(all, bits, $"{x}%p = mul {type} %x, <{numbers}>\n%r = add {type} %p, %c", static (a, _, c) => c + (a * 77), isSigned, count);
    }

    /// <summary>Elements that are shifted by the same number and added, which must not take a shift that others take too.</summary>
    [Theory]
    [InlineData(4, 16)]
    [InlineData(8, 16)]
    [InlineData(4, 32)]
    [InlineData(2, 64)]
    [InlineData(8, 32)]
    public void ShiftedElementsAreAdded(int count, int bits)
    {
        string type = $"<{count} x i{bits}>";
        foreach (int by in (int[])[1, bits / 2, bits - 1])
        {
            string number = $"<{string.Join(", ", Enumerable.Repeat($"i{bits} {by}", count))}>";
            foreach (bool isSigned in (bool[])[false, true])
            {
                string shift = $"%s = {(isSigned ? "ashr" : "lshr")} {type} %a, {number}\n";
                var calls = Run(count, bits, count, bits, bits, $"{shift}%r = add {type} %b, %s", (i, a, b, _) => b(i) + (a(i) >> by), isSigned);
                Assert.Equal(count * bits <= widest && count * bits <= 128 ? 1 : widest == 128 ? 2 : 0, calls.Count(static call => call == "VectorShiftRightAndAdd"));
                Run(count, bits, count, bits, bits, $"{shift}%q = add {type} %s, %b\n%r = xor {type} %q, %s", (i, a, b, _) => (b(i) + (a(i) >> by)) ^ (a(i) >> by), isSigned);
            }
        }
    }

    /// <summary>Shifts by what the lowest bytes of another vector's elements say: to the left, or to the right where it is negative.</summary>
    [Theory]
    [InlineData(16, 8)]
    [InlineData(8, 8)]
    [InlineData(8, 16)]
    [InlineData(4, 16)]
    [InlineData(4, 32)]
    [InlineData(2, 32)]
    [InlineData(2, 64)]
    public void AShiftByCountsWithASignIsOneCall(int count, int bits)
    {
        string type = $"<{count} x i{bits}>";
        foreach (bool isSigned in (bool[])[false, true])
        {
            foreach (var (name, method, rounds, saturates) in ((string, string, bool, bool)[])
            [
                ("shl", "", false, false), ("rshl", "Rounded", true, false), ("qshl", "Saturated", false, true), ("qrshl", "RoundedSaturated", true, true),
            ])
            {
                BigInteger Expected(BigInteger value, BigInteger counts)
                {
                    int by = (sbyte)(byte)(counts & 0xFF);
                    var shifted = by >= 0 ? value << by : (value + (rounds ? BigInteger.One << (-by - 1) : 0)) >> -by;
                    var most = (BigInteger.One << (isSigned ? bits - 1 : bits)) - 1;
                    return saturates ? BigInteger.Clamp(shifted, isSigned ? -most - 1 : 0, most) : shifted;
                }

                // (each by its own and, where one is known to be the count of all, by that)
                string shift = $"call {type} @llvm.aarch64.neon.{(isSigned ? "s" : "u")}{name}.v{count}i{bits}({type} %a, {type}";
                var calls = Run(count, bits, count, bits, bits, $"%r = {shift} %b)", (i, a, b, _) => Expected(a(i), b(i)), isSigned);
                Assert.Single(calls, "VectorShiftBySigned" + method);
                calls = Run(
                    count, bits, count, bits, bits, $"%s = shufflevector {type} %b, {type} poison, <{count} x i32> zeroinitializer\n%r = {shift} %s)", (i, a, b, _) => Expected(a(i), b(0)), isSigned);
                Assert.Single(calls, "VectorShiftAllBySigned" + method);
            }
        }
    }

    /// <summary>No instruction takes so much, and LLVM has no code for it either. It is no other result, and no message that says something else.</summary>
    [Theory]
    [InlineData("sshl")]
    [InlineData("uhadd")]
    [InlineData("smax")]
    public void AnIntrinsicOfVectorsThatAreTooWideIsRefused(string operation) =>
        Assert.Contains(
            $"'llvm.aarch64.neon.{operation}.v8i32' of vectors that have more than 128 bits",
            Assert.Throws<CompileException>(() => Run(8, 32, 8, 32, 32, $"%r = call <8 x i32> @llvm.aarch64.neon.{operation}.v8i32(<8 x i32> %a, <8 x i32> %b)", static (_, _, _, _) => 0, false)).Message,
            StringComparison.Ordinal);

    /// <summary>Elements that are shifted, cut to half of their bits and put behind each other, by all shifts that there are.</summary>
    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void ShiftedElementsAreCut(int bits)
    {
        int count = 128 / bits, half = bits / 2;
        string type = $"<{count} x i{bits}>", cut = $"<{count} x i{half}>", both = $"<{2 * count} x i{half}>";
        string All(BigInteger number) => $"<{string.Join(", ", Enumerable.Repeat($"i{bits} {number}", count))}>";
        string places = string.Join(", ", Enumerable.Range(0, 2 * count).Select(static i => $"i32 {i}"));
        foreach (int by in (int[])[1, half - 1, half, half + 1])
        {
            // Without a limit: from a shift of either kind, and one to the nearest
            foreach (string shift in (string[])["lshr", "ashr"])
            {
                var calls = Run(count, bits, count, half, half, $"%s = {shift} {type} %a, {All(by)}\n%r = trunc {type} %s to {cut}", (i, a, _, _) => a(i) >> by, shift == "ashr");
                Assert.Contains(by < half ? "VectorShiftRightNarrowed" : by == half ? "VectorPermuteUnzipOdd" : "VectorPermuteUnzipEven", calls);
                calls = Run(
                    count, bits, 2 * count, half, half,
                    $"%s = {shift} {type} %a, {All(by)}\n%x = trunc {type} %s to {cut}\n%t = {shift} {type} %b, {All(by)}\n%y = trunc {type} %t to {cut}\n%r = shufflevector {cut} %x, {cut} %y, <{2 * count} x i32> <{places}>",
                    (i, a, b, _) => (i < count ? a(i) : b(i - count)) >> by, shift == "ashr");
                Assert.Contains(by < half ? "VectorShiftRightNarrowed" : by == half ? "VectorUnzipOdd" : "VectorUnzipEven", calls);
                string rounds = shift == "ashr" ? "srshl" : "urshl";
                Run(count, bits, count, half, half, $"%s = call {type} @llvm.aarch64.neon.{rounds}.v{count}i{bits}({type} %a, {type} {All(-by)})\n%r = trunc {type} %s to {cut}", (i, a, _, _) => (a(i) + (BigInteger.One << (by - 1))) >> by, shift == "ashr");
            }

            // To the nearest number that there is: with a sign, of such to one without, and without one
            if (bits == 64)
            {
                continue;
            }

            foreach (var (shift, least, most, name) in ((string, BigInteger, BigInteger, string)[])
            [
                ("ashr", -(BigInteger.One << (half - 1)), (BigInteger.One << (half - 1)) - 1, "NarrowSaturated"),
                ("ashr", 0, (BigInteger.One << half) - 1, "NarrowToUnsigned"),
                ("lshr", 0, (BigInteger.One << half) - 1, "NarrowSaturated"),
            ])
            {
                string sign = shift == "ashr" ? "s" : "u";
                string Limited(string from, string to) => $"""
                    {(sign == "s" ? $"%l{to} = call {type} @llvm.smax.v{count}i{bits}({type} %{from}, {type} {All(least)})" : "")}
                    %h{to} = call {type} @llvm.{sign}min.v{count}i{bits}({type} %{(sign == "s" ? "l" + to : from)}, {type} {All(most)})
                    %{to} = trunc {type} %h{to} to {cut}

                    """;
                foreach (bool isRounded in (bool[])[false, true])
                {
                    string Shifted(string from, string to) => isRounded
                        ? $"%{to} = call {type} @llvm.aarch64.neon.{sign}rshl.v{count}i{bits}({type} %{from}, {type} {All(-by)})\n"
                        : $"%{to} = {shift} {type} %{from}, {All(by)}\n";
                    BigInteger Expected(BigInteger value) =>
                        BigInteger.Clamp((value + (isRounded ? BigInteger.One << (by - 1) : 0)) >> by, least, most);
                    string method = "VectorShiftRight" + (isRounded ? "Rounded" : "") + "And" + name;
                    var calls = Run(count, bits, count, half, half, Shifted("a", "s") + Limited("s", "r"), (i, a, _, _) => Expected(a(i)), shift == "ashr");
                    Assert.Equal(by <= half, calls.Contains(method));
                    calls = Run(
                        count, bits, 2 * count, half, half,
                        $"{Shifted("a", "s")}{Limited("s", "x")}{Shifted("b", "t")}{Limited("t", "y")}%r = shufflevector {cut} %x, {cut} %y, <{2 * count} x i32> <{places}>",
                        (i, a, b, _) => Expected(i < count ? a(i) : b(i - count)), shift == "ashr");
                    Assert.Equal(by <= half ? 1 : 0, calls.Count(call => call == method));
                }
            }
        }
    }

    /// <summary>
    /// Elements that are widened and added to what an instruction of Arm64's gives in half a register. (The JIT of .NET 11.0 took
    /// the instruction there that widens both.)
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WidenedElementsAreAddedToHalfARegister(bool isAll)
    {
        string All(int number) => $"<{string.Join(", ", Enumerable.Repeat($"i16 {number}", 8))}>";
        string limited = $"""
            %h = call <8 x i16> @llvm.umin.v8i16(<8 x i16> %a, <8 x i16> {All(255)})
            %t = trunc <8 x i16> %h to <8 x i8>

            """;
        static BigInteger Pair(int i, Func<int, BigInteger> a) => BigInteger.Min(a(2 * i), 255) + (BigInteger.Min(a((2 * i) + 1), 255) << 8);
        if (isAll)
        {
            // (what is in the upper half of the register is nothing's value)
            Run(8, 16, 4, 16, 8, $"""
                {limited}
                %w = shufflevector <8 x i8> %t, <8 x i8> poison, <16 x i32> <i32 0, i32 1, i32 2, i32 3, i32 4, i32 5, i32 6, i32 7, i32 poison, i32 poison, i32 poison, i32 poison, i32 poison, i32 poison, i32 poison, i32 poison>
                %x = bitcast <16 x i8> %w to <8 x i16>
                %d = shufflevector <4 x i8> %c, <4 x i8> poison, <8 x i32> <i32 0, i32 1, i32 2, i32 3, i32 poison, i32 poison, i32 poison, i32 poison>
                %y = zext <8 x i8> %d to <8 x i16>
                %s = add <8 x i16> %x, %y
                %r = shufflevector <8 x i16> %s, <8 x i16> poison, <4 x i32> <i32 0, i32 1, i32 2, i32 3>
                """, (i, a, _, c) => Pair(i, a) + c(i), isSigned: false);
        }
        else
        {
            Run(8, 16, 4, 16, 8, $"""
                {limited}
                %x = bitcast <8 x i8> %t to <4 x i16>
                %y = zext <4 x i8> %c to <4 x i16>
                %r = add <4 x i16> %x, %y
                """, (i, a, _, c) => Pair(i, a) + c(i), isSigned: false);
        }
    }

    /// <summary>
    /// The same of two vectors of less than 128 bits, whose elements are not one half each of what the instruction for two
    /// vectors gives.
    /// </summary>
    [Theory]
    [InlineData(2, 16)]
    [InlineData(4, 16)]
    [InlineData(2, 32)]
    public void ShiftedElementsOfSmallVectorsAreCut(int count, int bits)
    {
        int half = bits / 2;
        string type = $"<{count} x i{bits}>", cut = $"<{2 * count} x i{half}>";
        string All(BigInteger number) => $"<{string.Join(", ", Enumerable.Repeat($"i{bits} {number}", count))}>";
        string places = string.Join(", ", Enumerable.Range(0, 2 * count).Select(static i => $"i32 {2 * i}"));
        foreach (int by in (int[])[1, half - 1, half, half + 1])
        {
            foreach (string shift in (string[])["lshr", "ashr"])
            {
                Run(
                    count, bits, 2 * count, half, half,
                    $"""
                    %s = {shift} {type} %a, {All(by)}
                    %t = {shift} {type} %b, {All(by)}
                    %x = bitcast {type} %s to {cut}
                    %y = bitcast {type} %t to {cut}
                    %r = shufflevector {cut} %x, {cut} %y, <{2 * count} x i32> <{places}>
                    """,
                    (i, a, b, _) => (i < count ? a(i) : b(i - count)) >> by, shift == "ashr");
            }
        }
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(16, false)]
    [InlineData(16, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void SumsOfPairsAreAdded(int bits, bool isSigned)
    {
        foreach (int count in (int[])[64 / bits, 128 / bits])
        {
            string type = $"<{count} x i{bits}>", wide = $"<{count / 2} x i{2 * bits}>", suffix = $"v{count / 2}i{2 * bits}.v{count}i{bits}";
            string pairs = $"%p = call {wide} @llvm.aarch64.neon.{(isSigned ? "s" : "u")}addlp.{suffix}({type} %a)\n";
            var calls = Run(count, bits, count / 2, 2 * bits, 2 * bits, $"{pairs}%r = add {wide} %p, %c", (i, a, _, c) => c(i) + a(2 * i) + a((2 * i) + 1), isSigned);
            Assert.Contains("VectorAddPairsWidenedAndAdd", calls);
            calls = Run(count, bits, count / 2, 2 * bits, 2 * bits, $"{pairs}%q = add {wide} %c, %p\n%r = xor {wide} %p, %q", (i, a, _, c) => (c(i) + a(2 * i) + a((2 * i) + 1)) ^ (a(2 * i) + a((2 * i) + 1)), isSigned);
            Assert.Contains("VectorAddPairsWidened", calls);
        }
    }

    /// <summary>Bytes of two vectors in any order, and by the places that a vector has, where one that there is not gives zero.</summary>
    [Fact]
    public void BytesOfTwoVectorsAreLookedUp()
    {
        int[] places = [3, 17, 30, 0, 9, 9, 31, 16, 2, 25, 11, 4, 19, 6, 22, 13];
        const string Declared = "call <16 x i8> @llvm.aarch64.neon.tbl2.v16i8(<16 x i8> %a, <16 x i8> %b, <16 x i8> ";
        var calls = Run(16, 8, 16, 8, 8, $"%r = {Declared}<{string.Join(", ", places.Select(static i => $"i8 {i}"))}>)", (i, a, b, _) => places[i] < 16 ? a(places[i]) : b(places[i] - 16), false);
        Assert.Equal(["VectorLookUp"], calls.Where(static call => call is "VectorLookUp" or "Shuffle"));
        calls = Run(16, 8, 16, 8, 8, $"%r = shufflevector <16 x i8> %a, <16 x i8> %b, <16 x i32> <{string.Join(", ", places.Select(static i => $"i32 {i}"))}>", (i, a, b, _) => places[i] < 16 ? a(places[i]) : b(places[i] - 16), false);
        Assert.Equal(["VectorLookUp"], calls.Where(static call => call is "VectorLookUp" or "Shuffle"));
        Run(16, 8, 16, 8, 8, $"%r = {Declared}%c)", static (i, a, b, c) => c(i) < 16 ? a((int)c(i)) : c(i) < 32 ? b((int)c(i) - 16) : 0, false);
        Run(16, 8, 16, 8, 8, $"%p = and <16 x i8> %c, <{string.Join(", ", Enumerable.Repeat("i8 31", 16))}>\n%r = {Declared}%p)", static (i, a, b, c) => (int)(c(i) & 31) is var place && place < 16 ? a(place) : b(place - 16), false);
        Run(16, 8, 16, 8, 8, $"%r = {Declared}<{string.Join(", ", places.Select(static i => $"i8 {2 * i}"))}>)", (i, a, b, _) => 2 * places[i] is var place && place < 16 ? a(place) : place < 32 ? b(place - 16) : 0, false);
    }

    /// <summary>
    /// The higher half of twice a product with a constant, which is that of the product with twice the constant where there
    /// is such a number, and half of it.
    /// </summary>
    [Theory]
    [InlineData(20091, "VectorMultiplyHighByTwiceAndAdd")]
    [InlineData(-30068, "VectorMultiplyHighByTwiceAndSubtract")]
    [InlineData(13933, "VectorMultiplyHighByTwice")]
    [InlineData(-9102, "VectorMultiplyHighByTwice")]
    [InlineData(16385, "VectorMultiplyHighByTwiceAndAdd")]
    [InlineData(-16383, "VectorMultiplyHighByTwice")]
    [InlineData(-16385, "VectorMultiplyHighByTwiceAndSubtract")]
    [InlineData(32767, "VectorMultiplyHighByTwiceAndAdd")]
    public void HighHalvesOfTwiceProductsWithConstants(int number, string method)
    {
        foreach (int count in (int[])[4, 8])
        {
            string type = $"<{count} x i16>", constant = $"<{string.Join(", ", Enumerable.Repeat($"i16 {number}", count))}>";
            string product = $"%p = call {type} @llvm.aarch64.neon.sqdmulh.v{count}i16({type} %a, {type} {constant})\n";
            var calls = Run(count, 16, count, 16, 16, $"{product}%r = add {type} %p, %b", (i, a, b, _) => ((2 * a(i) * number) >> 16) + b(i), isSigned: true);
            Assert.Contains(method, calls);

            // Half of it, added to something and by itself
            string half = $"{product}%h = ashr {type} %p, <{string.Join(", ", Enumerable.Repeat("i16 1", count))}>\n";
            calls = Run(count, 16, count, 16, 16, $"{half}%r = add {type} %h, %b", (i, a, b, _) => ((a(i) * number) >> 16) + b(i), isSigned: true);
            Assert.Contains(int.IsEvenInteger(number) ? "VectorMultiplyHighByTwice" : "VectorMultiplyHighOfOthersAndAdd", calls);
            calls = Run(count, 16, count, 16, 16, $"{half}%r = xor {type} %h, %b", (i, a, b, _) => ((a(i) * number) >> 16) ^ b(i), isSigned: true);
            Assert.Contains(int.IsEvenInteger(number) ? "VectorMultiplyHighByTwice" : "VectorMultiplyHighOfOthers", calls);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SumsOfTwoProductsAreAdded(bool isUpper)
    {
        const string Half = "<4 x i16>", Whole = "<8 x i16>", Type = "<4 x i32>";
        string places = isUpper ? "i32 4, i32 5, i32 6, i32 7" : "i32 0, i32 1, i32 2, i32 3";
        int start = isUpper ? 4 : 0;
        string Part(string name, string of) => $"%{name}.h = shufflevector {Whole} %{of}, {Whole} poison, <4 x i32> <{places}>\n%{name} = sext {Half} %{name}.h to {Type}\n";
        string reversed = $"%d = shufflevector {Whole} %a, {Whole} poison, <8 x i32> <{string.Join(", ", Enumerable.Range(0, 8).Select(static i => $"i32 {7 - i}"))}>\n";
        string factors = $"{reversed}{Part("x", "a")}{Part("y", "b")}{Part("z", "d")}";
        string method = isUpper ? "VectorSumOfProductsUpperAndAdd" : "VectorSumOfProductsAndAdd";
        var calls = Run(
            8, 16, 4, 32, 32, $"{factors}%p = mul {Type} %x, %y\n%q = mul {Type} %z, %y\n%s = add {Type} %p, %q\n%r = add {Type} %s, %c",
            (i, a, b, c) => ((a(start + i) + a(7 - start - i)) * b(start + i)) + c(i), isSigned: true);
        Assert.Contains(method, calls);

        // (with constants)
        int[] numbers = [7, -9, 11, 1234], others = [-7, 3, 5, -4321];
        calls = Run(
            8, 16, 4, 32, 32,
            $"{factors}%p = mul {Type} %x, <i32 7, i32 -9, i32 11, i32 1234>\n%q = mul {Type} %z, <i32 -7, i32 3, i32 5, i32 -4321>\n%s = add {Type} %p, %q\n%r = add {Type} %c, %s",
            (i, a, _, c) => (a(start + i) * numbers[i]) + (a(7 - start - i) * others[i]) + c(i), isSigned: true);
        Assert.Contains(method, calls);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void ElementsOfOneVectorAreLimitedAndCut(int bits)
    {
        int count = 128 / bits, half = bits / 2;
        string type = $"<{count} x i{bits}>", narrow = $"<{count} x i{half}>";
        var most = (BigInteger.One << half) - 1;
        Run(count, bits, count, half, 8, $"%r = call {narrow} @llvm.aarch64.neon.sqxtn.v{count}i{half}({type} %a)", (i, a, _, _) => BigInteger.Clamp(a(i), -(most / 2) - 1, most / 2), isSigned: true);
        Run(count, bits, count, half, 8, $"%r = call {narrow} @llvm.aarch64.neon.sqxtun.v{count}i{half}({type} %a)", (i, a, _, _) => BigInteger.Clamp(a(i), 0, most), isSigned: true);
        Run(count, bits, count, half, 8, $"%r = call {narrow} @llvm.aarch64.neon.uqxtn.v{count}i{half}({type} %a)", (i, a, _, _) => BigInteger.Min(a(i), most), isSigned: false);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void ElementsAreTestedForBits(int bits)
    {
        foreach (int count in (int[])[128 / bits, Math.Max(64 / bits, 2)])
        {
            string type = $"<{count} x i{bits}>";
            var calls = Run(count, bits, count, bits, bits, $"%t = icmp ne {type} %a, zeroinitializer\n%r = sext <{count} x i1> %t to {type}", static (i, a, _, _) => a(i).IsZero ? 0 : -1, isSigned: false);
            Assert.Contains("VectorIsNotZero", calls);
            calls = Run(count, bits, count, bits, bits, $"%n = and {type} %a, %b\n%t = icmp ne {type} %n, zeroinitializer\n%r = select <{count} x i1> %t, {type} %a, {type} %c", static (i, a, b, c) => (a(i) & b(i)).IsZero ? c(i) : a(i), isSigned: false);
            Assert.Contains("VectorHasCommonBits", calls);
        }
    }

    /// <summary>The greatest and the least of all elements.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void ElementsAreComparedAcross(int bits)
    {
        foreach (int count in (int[])[64 / bits, 128 / bits, 256 / bits, 512 / bits])
        {
            foreach (string operation in (string[])["smax", "smin", "umax", "umin"])
            {
                string type = $"<{count} x i{bits}>";
                var calls = Run(
                    count, bits, 1, bits, bits, $"%n = call i{bits} @llvm.vector.reduce.{operation}.v{count}i{bits}({type} %a)\n%r = insertelement <1 x i{bits}> poison, i{bits} %n, i32 0",
                    (_, a, _, _) => Enumerable.Range(0, count).Select(a).Aggregate(operation[1..] == "max" ? BigInteger.Max : BigInteger.Min), isSigned: operation[0] == 's');
                Assert.Equal(count * bits >= 128, calls.Contains(operation[1..] == "max" ? "VectorMaxAcross" : "VectorMinAcross"));
            }
        }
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
