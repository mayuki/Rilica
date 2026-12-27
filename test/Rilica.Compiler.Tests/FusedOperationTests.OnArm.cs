using System.Numerics;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

// What only Arm64 has an instruction for (ArmInstructions): that the method for it is called there, and that both ways give
// what the steps do. Which of the ways is run is for the processor that the tests run on to say.
public abstract unsafe partial class FusedOperationTests
{
    /// <summary>A vector of numbers, all the same, as LLVM's assembly has it.</summary>
    private static string All(int count, int bits, BigInteger number) => $"<{string.Join(", ", Enumerable.Repeat($"i{bits} {number}", count))}>";

    /// <summary>A shuffle, by the places that it takes.</summary>
    private static string Shuffle(int count, int bits, string first, string? second, IEnumerable<int> places) =>
        $"shufflevector <{count} x i{bits}> {first}, <{count} x i{bits}> {second ?? "poison"}, <{places.Count()} x i32> <{string.Join(", ", places.Select(static i => $"i32 {i}"))}>";

    private static string UpperHalf(int count, int bits, string of) => Shuffle(count, bits, of, null, Enumerable.Range(count / 2, count / 2));

    private static string One(int count, int bits, string of, int place, int resultCount) => Shuffle(count, bits, of, null, Enumerable.Repeat(place, resultCount));

    private static BigInteger Limit(BigInteger value, int bits, bool isSigned) => BigInteger.Clamp(
        value, isSigned ? -(BigInteger.One << (bits - 1)) : 0, (BigInteger.One << (isSigned ? bits - 1 : bits)) - 1);

    /// <summary>A number without a sign of so many bits.</summary>
    private static BigInteger Bits(BigInteger value, int bits) => value & ((BigInteger.One << bits) - 1);

    private static void CheckOnArm(string[] calls, string method)
    {
        Assert.True(calls.Count(call => call == method) == 1, $"{method} is not called once: {string.Join(", ", calls)}");
        Assert.True(Array.IndexOf(calls, "get_IsSupported") is var asked && asked >= 0 && asked < Array.IndexOf(calls, method), "the processor is not asked first");
    }

    /// <summary>Products with one element of a vector, by themselves, added to a number, and taken from one.</summary>
    [Theory]
    [InlineData(8, 16)]
    [InlineData(4, 16)]
    [InlineData(4, 32)]
    [InlineData(2, 32)]
    public void ProductsByOneElement(int count, int bits)
    {
        string type = $"<{count} x i{bits}>", product = $"%s = {One(count, bits, "%b", 1, count)}\n%p = mul {type} %a, %s\n";
        CheckOnArm(Run(count, bits, count, bits, bits, $"{product}%r = or {type} %p, {All(count, bits, 0)}", static (i, a, b, _) => a(i) * b(1), false), "MultiplyBySelectedScalar");
        CheckOnArm(Run(count, bits, count, bits, bits, $"{product}%r = add {type} %p, %c", static (i, a, b, c) => c(i) + (a(i) * b(1)), false), "MultiplyAddBySelectedScalar");
        CheckOnArm(Run(count, bits, count, bits, bits, $"{product}%r = sub {type} %c, %p", static (i, a, b, c) => c(i) - (a(i) * b(1)), false), "MultiplySubtractBySelectedScalar");
    }

    /// <summary>Those of elements that are widened for it, of either half of a vector.</summary>
    [Theory]
    [InlineData(16, false)]
    [InlineData(16, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void ProductsOfWidenedElementsByOneElement(int bits, bool isSigned)
    {
        int count = 128 / bits, half = count / 2;
        string narrow = $"<{half} x i{bits}>", wide = $"<{half} x i{2 * bits}>", widen = isSigned ? "sext" : "zext";
        foreach (bool isUpper in (bool[])[false, true])
        {
            string part = isUpper ? "Upper" : "Lower";
            int from = isUpper ? half : 0;
            string product = $"""
                %h = {Shuffle(count, bits, "%a", null, Enumerable.Range(from, half))}
                %s = {One(count, bits, "%b", count - 1, half)}
                %x = {widen} {narrow} %h to {wide}
                %y = {widen} {narrow} %s to {wide}
                %p = mul {wide} %x, %y

                """;
            CheckOnArm(
                Run(count, bits, half, 2 * bits, 2 * bits, $"{product}%r = or {wide} %p, {All(half, 2 * bits, 0)}", (i, a, b, _) => a(from + i) * b(count - 1), isSigned),
                $"MultiplyBySelectedScalarWidening{part}");
            CheckOnArm(
                Run(count, bits, half, 2 * bits, 2 * bits, $"{product}%r = add {wide} %c, %p", (i, a, b, c) => c(i) + (a(from + i) * b(count - 1)), isSigned),
                $"MultiplyBySelectedScalarWidening{part}AndAdd");
            CheckOnArm(
                Run(count, bits, half, 2 * bits, 2 * bits, $"{product}%r = sub {wide} %c, %p", (i, a, b, c) => c(i) - (a(from + i) * b(count - 1)), isSigned),
                $"MultiplyBySelectedScalarWidening{part}AndSubtract");
        }

        // Sums of products of 64 bits, which are by no method of the runtime
        if (bits == 32)
        {
            string both = $"%x = {widen} <2 x i32> %a to <2 x i64>\n%y = {widen} <2 x i32> %b to <2 x i64>\n%p = mul <2 x i64> %x, %y\n";
            CheckOnArm(Run(2, 32, 2, 64, 64, $"{both}%r = add <2 x i64> %p, %c", static (i, a, b, c) => c(i) + (a(i) * b(i)), isSigned), "MultiplyWideningLowerAndAdd");
            CheckOnArm(Run(2, 32, 2, 64, 64, $"{both}%r = sub <2 x i64> %c, %p", static (i, a, b, c) => c(i) - (a(i) * b(i)), isSigned), "MultiplyWideningLowerAndSubtract");
        }
    }

    /// <summary>Products of floating point that are added to a number by one rounding.</summary>
    [Fact]
    public void FusedProductsByOneElement()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            {{Header}}
            declare <4 x float> @llvm.fma.v4f32(<4 x float>, <4 x float>, <4 x float>)
            define void @run(ptr %first, ptr %second, ptr %third, ptr %to) {
              %a = load <4 x float>, ptr %first
              %b = load <4 x float>, ptr %second
              %c = load <4 x float>, ptr %third
              %s = shufflevector <4 x float> %b, <4 x float> poison, <4 x i32> <i32 2, i32 2, i32 2, i32 2>
              %n = fneg <4 x float> %a
              %1 = call <4 x float> @llvm.fma.v4f32(<4 x float> %s, <4 x float> %a, <4 x float> %c)
              %2 = call <4 x float> @llvm.fma.v4f32(<4 x float> %n, <4 x float> %s, <4 x float> %c)
              %3 = call <4 x float> @llvm.fma.v4f32(<4 x float> %n, <4 x float> %b, <4 x float> %c)
              %4 = fmul <4 x float> %a, %s
              store <4 x float> %1, ptr %to
              %to2 = getelementptr i8, ptr %to, i64 16
              store <4 x float> %2, ptr %to2
              %to3 = getelementptr i8, ptr %to, i64 32
              store <4 x float> %3, ptr %to3
              %to4 = getelementptr i8, ptr %to, i64 48
              store <4 x float> %4, ptr %to4
              ret void
            }
            """), "fused.ll")],
            new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host, Compile = options => options.WidestVector = widest });
        float[] a = [1.1f, -2.3f, 3e20f, 0.1f], b = [0.7f, 5.5f, 1.3f, -9f], c = [-1.43f, 2.99f, 1e-20f, -0.13f], result = new float[16];
        fixed (float* first = a, second = b, third = c, to = result)
        {
            program.Call("run", (nint)first, (nint)second, (nint)third, (nint)to);
        }

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal([MathF.FusedMultiplyAdd(a[i], b[2], c[i]), MathF.FusedMultiplyAdd(-a[i], b[2], c[i]), MathF.FusedMultiplyAdd(-a[i], b[i], c[i]), a[i] * b[2]], (float[])[result[i], result[4 + i], result[8 + i], result[12 + i]]);
        }

        string[] calls = MethodCode.CallsOf(program, "run");
        foreach (string method in (string[])["FusedMultiplyAddBySelectedScalar", "FusedMultiplySubtractBySelectedScalar", "FusedMultiplySubtract", "MultiplyBySelectedScalar"])
        {
            CheckOnArm(calls, method);
        }
    }

    /// <summary>The bits of one vector or another, by those of a third.</summary>
    [Theory]
    [InlineData(16, 8)]
    [InlineData(8, 8)]
    [InlineData(4, 32)]
    public void BitsAreChosen(int count, int bits)
    {
        string type = $"<{count} x i{bits}>", masked = $"%m = and {type} %c, %a\n%n = xor {type} %c, {All(count, bits, -1)}\n%o = and {type} %b, %n\n";
        static BigInteger Chosen(int i, Func<int, BigInteger> a, Func<int, BigInteger> b, Func<int, BigInteger> c) => (a(i) & c(i)) | (b(i) & ~c(i));
        CheckOnArm(Run(count, bits, count, bits, bits, $"{masked}%r = or {type} %o, %m", Chosen, false), "BitwiseSelect");

        // (one of the steps is a value that something else takes too)
        CheckOnArm(Run(count, bits, count, bits, bits, $"{masked}%q = or {type} %m, %o\n%r = add {type} %q, %m", static (i, a, b, c) => Chosen(i, a, b, c) + (a(i) & c(i)), false), "BitwiseSelect");
    }

    /// <summary>Shifted elements that are added to others: of 8 bits, and by a shift to the nearest number.</summary>
    [Theory]
    [InlineData(16, 8)]
    [InlineData(8, 8)]
    [InlineData(4, 32)]
    [InlineData(2, 64)]
    public void ElementsShiftedToTheNearestAreAdded(int count, int bits)
    {
        string type = $"<{count} x i{bits}>";
        foreach (bool isSigned in (bool[])[false, true])
        {
            string method = isSigned ? "ShiftRightArithmetic" : "ShiftRightLogical";
            foreach (int by in (int[])[1, bits - 1])
            {
                if (bits == 8)
                {
                    CheckOnArm(
                        Run(count, bits, count, bits, bits, $"%s = {(isSigned ? "ashr" : "lshr")} {type} %a, {All(count, bits, by)}\n%r = add {type} %s, %b", (i, a, b, _) => b(i) + (a(i) >> by), isSigned),
                        method + "Add");
                }

                CheckOnArm(
                    Run(
                        count, bits, count, bits, bits,
                        $"%s = call {type} @llvm.aarch64.neon.{(isSigned ? 's' : 'u')}rshl.v{count}i{bits}({type} %a, {type} {All(count, bits, -by)})\n%r = add {type} %b, %s",
                        (i, a, b, _) => b(i) + ((a(i) + (BigInteger.One << (by - 1))) >> by), isSigned),
                    method + "RoundedAdd");
            }
        }
    }

    /// <summary>Absolute differences that are added to something, widened, and both.</summary>
    [Theory]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(16, false)]
    [InlineData(32, true)]
    public void AbsoluteDifferencesAreAdded(int bits, bool isSigned)
    {
        int count = 128 / bits, half = count / 2;
        string type = $"<{count} x i{bits}>", narrow = $"<{half} x i{bits}>", wide = $"<{half} x i{2 * bits}>";
        string Difference(int count) => $"call <{count} x i{bits}> @llvm.aarch64.neon.{(isSigned ? 's' : 'u')}abd.v{count}i{bits}(<{count} x i{bits}>";
        CheckOnArm(
            Run(count, bits, count, bits, bits, $"%d = {Difference(count)} %a, {type} %b)\n%r = add {type} %c, %d", static (i, a, b, c) => c(i) + BigInteger.Abs(a(i) - b(i)), isSigned),
            "AbsoluteDifferenceAdd");
        foreach (bool isUpper in (bool[])[false, true])
        {
            int from = isUpper ? half : 0;
            string part = isUpper ? "Upper" : "Lower", widened = $"""
                %x = {Shuffle(count, bits, "%a", null, Enumerable.Range(from, half))}
                %y = {Shuffle(count, bits, "%b", null, Enumerable.Range(from, half))}
                %d = {Difference(half)} %x, {narrow} %y)
                %w = zext {narrow} %d to {wide}

                """;
            CheckOnArm(
                Run(count, bits, half, 2 * bits, 2 * bits, $"{widened}%r = xor {wide} %w, %c", (i, a, b, c) => BigInteger.Abs(a(from + i) - b(from + i)) ^ c(i), isSigned),
                "AbsoluteDifferenceWidening" + part);
            CheckOnArm(
                Run(count, bits, half, 2 * bits, 2 * bits, $"{widened}%r = add {wide} %w, %c", (i, a, b, c) => BigInteger.Abs(a(from + i) - b(from + i)) + c(i), isSigned),
                $"AbsoluteDifferenceWidening{part}AndAdd");
        }
    }

    /// <summary>Elements that are widened to be taken from others.</summary>
    [Theory]
    [InlineData(8, false)]
    [InlineData(16, true)]
    [InlineData(32, false)]
    public void WidenedElementsAreTakenAway(int bits, bool isSigned)
    {
        int count = 128 / bits, half = count / 2;
        foreach (bool isUpper in (bool[])[false, true])
        {
            int from = isUpper ? half : 0;
            CheckOnArm(
                Run(
                    count, bits, half, 2 * bits, 2 * bits,
                    $"""
                    %x = {Shuffle(count, bits, "%a", null, Enumerable.Range(from, half))}
                    %w = {(isSigned ? "sext" : "zext")} <{half} x i{bits}> %x to <{half} x i{2 * bits}>
                    %r = sub <{half} x i{2 * bits}> %c, %w
                    """,
                    (i, a, _, c) => c(i) - a(from + i), isSigned),
                "SubtractWidening" + (isUpper ? "Upper" : "Lower"));
        }
    }

    /// <summary>Elements that are cut to half of their bits, after different steps, into half a register and behind another half.</summary>
    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void ElementsAreCutIntoTheUpperHalf(int bits)
    {
        int count = 128 / bits, half = bits / 2;
        string type = $"<{count} x i{bits}>", cut = $"<{count} x i{half}>";
        string trunc = $"%t = trunc {type} %s to {cut}\n";
        var nearest = BigInteger.One << (half - 1);
        var cases = new List<(string? Lower, string Upper, string Code, Func<BigInteger, BigInteger, BigInteger> Value, bool IsSigned)>
        {
            (null, "ExtractNarrowing", $"%t = trunc {type} %a to {cut}\n", static (a, _) => a, false),
            (null, "ShiftRightLogicalNarrowing", $"%s = lshr {type} %a, {All(count, bits, 3)}\n{trunc}", static (a, _) => a >> 3, false),
            (null, "ShiftRightLogicalNarrowing", $"%s = lshr {type} %a, {All(count, bits, half)}\n{trunc}", (a, _) => a >> half, false),
            ("AddHighNarrowing", "AddHighNarrowing", $"%x = add {type} %a, %b\n%s = lshr {type} %x, {All(count, bits, half)}\n{trunc}", (a, b) => (a + b) >> half, false),
            ("SubtractHighNarrowing", "SubtractHighNarrowing", $"%x = sub {type} %a, %b\n%s = ashr {type} %x, {All(count, bits, half)}\n{trunc}", (a, b) => (a - b) >> half, false),
            ("AddRoundedHighNarrowing", "AddRoundedHighNarrowing",
                $"%x = add {type} %a, %b\n%y = add {type} %x, {All(count, bits, nearest)}\n%s = lshr {type} %y, {All(count, bits, half)}\n{trunc}", (a, b) => (a + b + nearest) >> half, false),
            ("SubtractRoundedHighNarrowing", "SubtractRoundedHighNarrowing",
                $"%x = sub {type} %a, %b\n%y = add {type} %x, {All(count, bits, nearest)}\n%s = lshr {type} %y, {All(count, bits, half)}\n{trunc}", (a, b) => (a - b + nearest) >> half, false),
            (null, "ExtractNarrowingSaturate", $"%t = call {cut} @llvm.aarch64.neon.sqxtn.v{count}i{half}({type} %a)\n", (a, _) => Limit(a, half, true), true),
            (null, "ExtractNarrowingSaturateUnsigned", $"%t = call {cut} @llvm.aarch64.neon.sqxtun.v{count}i{half}({type} %a)\n", (a, _) => Limit(a, half, false), true),
            (null, "ShiftRightArithmeticRoundedNarrowingSaturateUnsigned", $"%t = call {cut} @llvm.aarch64.neon.sqrshrun.v{count}i{half}({type} %a, i32 2)\n", (a, _) => Limit((a + 2) >> 2, half, false), true),
            (null, "ShiftRightLogicalNarrowingSaturate", $"%t = call {cut} @llvm.aarch64.neon.uqshrn.v{count}i{half}({type} %a, i32 5)\n", (a, _) => Limit(a >> 5, half, false), false),
        };
        foreach (var (lower, upper, code, value, isSigned) in cases)
        {
            var calls = Run(count, bits, count, half, half, $"{code}%r = xor {cut} %t, %c", (i, a, b, c) => value(a(i), b(i)) ^ c(i), isSigned);
            if (lower is not null)
            {
                CheckOnArm(calls, lower + "Lower");
            }

            // (added to something: two halves that are only stored are stored as such)
            string both = $"<{2 * count} x i{half}>";
            calls = Run(
                count, bits, 2 * count, half, half,
                $"{code}%l = {Shuffle(2 * count, half, "%c", null, Enumerable.Range(0, count))}\n%j = {Shuffle(count, half, "%l", "%t", Enumerable.Range(0, 2 * count))}\n%r = add {both} %j, %c",
                (i, a, b, c) => c(i) + (i < count ? c(i) : value(a(i - count), b(i - count))), isSigned);
            CheckOnArm(calls, upper + "Upper");
        }
    }

    /// <summary>Elements in another order that the steps take a table for, or two.</summary>
    [Theory]
    [InlineData(16, 8)]
    [InlineData(8, 8)]
    [InlineData(8, 16)]
    [InlineData(4, 16)]
    [InlineData(4, 32)]
    [InlineData(2, 32)]
    public void ElementsAreInAnotherOrder(int count, int bits)
    {
        void Check(string method, Func<int, int> place) => CheckOnArm(
            Run(count, bits, count, bits, bits, "%r = " + Shuffle(count, bits, "%a", "%b", Enumerable.Range(0, count).Select(place)), (i, a, b, _) => place(i) < count ? a(place(i)) : b(place(i) - count), false),
            method);
        for (int group = 2; group * bits <= 64; group *= 2)
        {
            Check("ReverseElement" + bits, i => i ^ (group - 1));
        }

        Check("DuplicateSelectedScalarToVector128", _ => count + 1);
        if (count > 2)
        {
            Check("InsertSelectedScalar", i => i == 1 ? count + 2 : i);
            Check("InsertSelectedScalar", i => i == 2 ? 0 : count + i);
        }

        // (those of 128 bits are one method of the runtime's already)
        if (count * bits == 64)
        {
            Check("UnzipEven", static i => 2 * i);
            Check("UnzipOdd", static i => (2 * i) + 1);
            if (count > 2)
            {
                Check("ZipHigh", i => ((count + i) / 2) + (i % 2 * count));
                Check("TransposeEven", i => (i & ~1) + (i % 2 * count));
                Check("TransposeOdd", i => (i | 1) + (i % 2 * count));
                Check("ExtractVector64", static i => i + 1);
            }
        }
    }

    /// <summary>All elements of one of two vectors, which code without optimization has as a shuffle, are none of those.</summary>
    [Theory]
    [InlineData(8, 8)]
    [InlineData(4, 16)]
    [InlineData(2, 32)]
    [InlineData(4, 32)]
    public void ElementsInTheirOrderAreLeft(int count, int bits)
    {
        foreach (int from in (int[])[0, count])
        {
            var calls = Run(count, bits, count, bits, bits, "%r = " + Shuffle(count, bits, "%a", "%b", Enumerable.Range(from, count)), (i, a, b, _) => from == 0 ? a(i) : b(i), false);
            Assert.DoesNotContain("get_IsSupported", calls);
        }
    }

    /// <summary>The bits of each byte the other way round.</summary>
    [Fact]
    public void BitsAreInTheOtherOrder() => CheckOnArm(
        Run(
            16, 8, 16, 8, 8, "%r = call <16 x i8> @llvm.bitreverse.v16i8(<16 x i8> %a)",
            static (i, a, _, _) => Enumerable.Range(0, 8).Aggregate(BigInteger.Zero, (sum, bit) => sum | (((a(i) >> bit) & 1) << (7 - bit))), false),
        "ReverseElementBits");

    /// <summary>
    /// What a processor asks for costs three blocks, of which the JIT optimizes a method with no more than 2,000: more than a
    /// block of the program can have are computed by the steps.
    /// </summary>
    [Fact]
    public void AMethodStaysWithinWhatIsOptimized()
    {
        var code = new StringBuilder("%x0 = xor <16 x i8> %a, %c\n");
        for (int i = 0; i < 800; i++)
        {
            code.Append($"%y{i} = {Shuffle(16, 8, $"%x{i}", null, Enumerable.Range(0, 16).Select(static place => place ^ 7))}\n%x{i + 1} = add <16 x i8> %y{i}, %c\n");
        }

        var calls = Run(16, 8, 16, 8, 8, code + "%r = or <16 x i8> %x800, zeroinitializer", static (i, a, _, c) => (a(i) ^ c(i)) + (400 * (c(i) + c(i ^ 7))), false);
        Assert.InRange(calls.Count(static call => call == "get_IsSupported"), 200, 500);
        Assert.Equal(calls.Count(static call => call == "get_IsSupported"), calls.Count(static call => call == "ReverseElement8"));
    }
}
