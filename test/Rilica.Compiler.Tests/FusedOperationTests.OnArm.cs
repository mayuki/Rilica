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

    /// <summary>A shuffle, by the places that it takes (of a negative one nothing is said).</summary>
    private static string Shuffle(int count, int bits, string first, string? second, IEnumerable<int> places) =>
        $"shufflevector <{count} x i{bits}> {first}, <{count} x i{bits}> {second ?? "poison"}, <{places.Count()} x i32> <{string.Join(", ", places.Select(static i => i < 0 ? "i32 poison" : $"i32 {i}"))}>";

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

    /// <summary>
    /// A vector of six elements has room for eight in its register: its last three are not the register's upper half, for
    /// which processors have instructions, and what is put behind three does not go there.
    /// </summary>
    [Theory]
    [InlineData(6, 16, false)]
    [InlineData(6, 16, true)]
    [InlineData(10, 8, false)]
    [InlineData(12, 8, true)]
    [InlineData(14, 8, false)]
    [InlineData(14, 8, true)]
    public void VectorsThatFillNoRegisterHaveNoUpperHalf(int count, int bits, bool isSigned)
    {
        int half = count / 2;
        string narrow = $"<{half} x i{bits}>", wide = $"<{half} x i{2 * bits}>", widen = isSigned ? "sext" : "zext";
        string product = $"""
            %l = {UpperHalf(count, bits, "%a")}
            %h = {UpperHalf(count, bits, "%b")}
            %x = {widen} {narrow} %l to {wide}
            %y = {widen} {narrow} %h to {wide}
            %p = mul {wide} %x, %y

            """;
        string squares = $"{product}%q = mul {wide} %x, %x\n%s = add {wide} %p, %q\n";
        string difference = $"%l = {UpperHalf(count, bits, "%a")}\n%h = {UpperHalf(count, bits, "%b")}\n%x = {widen} {narrow} %l to {wide}\n%y = {widen} {narrow} %h to {wide}\n%d = sub {wide} %x, %y\n";
        string[] calls =
        [
            .. Run(count, bits, half, 2 * bits, 2 * bits, $"{product}%r = or {wide} %p, {All(half, 2 * bits, 0)}", (i, a, b, _) => a(half + i) * b(half + i), isSigned),
            .. Run(count, bits, half, 2 * bits, 2 * bits, $"{product}%r = add {wide} %c, %p", (i, a, b, c) => c(i) + (a(half + i) * b(half + i)), isSigned),
            .. Run(count, bits, half, 2 * bits, 2 * bits, $"{squares}%r = add {wide} %c, %s", (i, a, b, c) => c(i) + (a(half + i) * (a(half + i) + b(half + i))), isSigned),
            .. Run(count, bits, half, 2 * bits, 2 * bits, $"{difference}%r = add {wide} %c, %d", (i, a, b, c) => c(i) + a(half + i) - b(half + i), isSigned),
        ];

        Assert.DoesNotContain(calls, static name => name.Contains("Upper", StringComparison.Ordinal));
    }

    /// <summary>The same of vectors that are cut to half of their bits and put behind each other.</summary>
    [Theory]
    [InlineData(3, 32)]
    [InlineData(6, 16)]
    [InlineData(7, 16)]
    public void ElementsThatFillNoRegisterAreCutToBeBehindEachOther(int count, int bits)
    {
        int less = bits / 2;
        string wide = $"<{count} x i{bits}>", narrow = $"<{count} x i{less}>";
        BigInteger least = -(BigInteger.One << (less - 1)), most = -least - 1;
        string limits = string.Concat("ab".Select(of => $"""
            %{of}1 = call {wide} @llvm.smax.v{count}i{bits}({wide} %{of}, {wide} {All(count, bits, least)})
            %{of}2 = call {wide} @llvm.smin.v{count}i{bits}({wide} %{of}1, {wide} {All(count, bits, most)})

            """));
        string shifts = string.Concat("ab".Select(of => $"""
            %{of}3 = lshr {wide} %{of}, {All(count, bits, less - 1)}
            %{of}4 = add {wide} %{of}, {All(count, bits, 4)}
            %{of}5 = lshr {wide} %{of}4, {All(count, bits, 3)}

            """));
        string Cut(string a, string b) => $"""
            %x = trunc {wide} {a} to {narrow}
            %y = trunc {wide} {b} to {narrow}
            %s = {Shuffle(count, less, "%x", "%y", Enumerable.Range(0, 2 * count))}
            %r = add <{2 * count} x i{less}> %s, %c
            """;

        // (with a third added, since what is only stored is stored in parts)
        string[] calls =
        [
            .. Run(count, bits, 2 * count, less, less, Cut("%a", "%b"), (i, a, b, c) => (i < count ? a(i) : b(i - count)) + c(i), true),
            .. Run(count, bits, 2 * count, less, less, limits + Cut("%a2", "%b2"), (i, a, b, c) => Limit(i < count ? a(i) : b(i - count), less, true) + c(i), true),
            .. Run(count, bits, 2 * count, less, less, shifts + Cut("%a3", "%b3"), (i, a, b, c) => ((i < count ? a(i) : b(i - count)) >> (less - 1)) + c(i), false),
            .. Run(count, bits, 2 * count, less, less, shifts + Cut("%a5", "%b5"), (i, a, b, c) => (((i < count ? a(i) : b(i - count)) + 4) >> 3) + c(i), false),
        ];

        Assert.DoesNotContain(calls, static name => name.Contains("Upper", StringComparison.Ordinal));

        // A lower half that has the first elements of the second vector at its end, before all of them, and an upper half that has those of the first
        int half = 64 / less, filled = half + count;
        string parts = $"""
            {limits}%n = trunc {wide} %a to {narrow}
            %x = add {narrow} %n, {All(count, less, 1)}
            %y = trunc {wide} %b2 to {narrow}

            """;
        calls =
        [
            .. Run(
                count, bits, filled, less, less,
                $"""
                {parts}%s = {Shuffle(count, less, "%x", "%y", Enumerable.Range(0, 2 * half).Select(i => i < half ? i : i < filled ? count + i - half : -1))}
                %d = add <{2 * half} x i{less}> %s, {All(2 * half, less, 1)}
                %r = {Shuffle(2 * half, less, "%d", "%d", Enumerable.Range(0, filled))}
                """,
                (i, a, b, _) => (i < count ? a(i) + 1 : Limit(b(i < half ? i - count : i - half), less, true)) + 1, true),
            .. Run(
                count, bits, 2 * half, less, less,
                $"""
                {parts}%l = add <{2 * half} x i{less}> %c, {All(2 * half, less, 1)}
                %u = {Shuffle(count, less, "%y", "%x", Enumerable.Range(0, 2 * half).Select(i => i < half ? i : -1))}
                %s = {Shuffle(2 * half, less, "%l", "%u", Enumerable.Range(0, 2 * half).Select(i => i < half ? i : i + half))}
                %r = add <{2 * half} x i{less}> %s, {All(2 * half, less, 1)}
                """,
                (i, a, b, c) => (i < half ? c(i) : i < filled ? Limit(b(i - half), less, true) - 1 : a(i - filled)) + 2, true),
        ];
        Assert.DoesNotContain(calls, static name => name.Contains("Upper", StringComparison.Ordinal));
    }

    /// <summary>The same of elements in another order, which Arm64 has instructions for in 64 bits.</summary>
    [Theory]
    [InlineData(3, 16)]
    [InlineData(5, 8)]
    [InlineData(6, 8)]
    [InlineData(7, 8)]
    public void ElementsThatFillNoRegisterArePutInAnotherOrder(int count, int bits)
    {
        Func<int, int>[] places = [i => 2 * i, i => ((2 * i) + 1) % (2 * count), i => ((count + i) / 2) + ((i & 1) * count), i => (i & ~1) + ((i & 1) * count), i => 1 + i, i => count - 1 + i];
        foreach (var place in places)
        {
            string[] calls = Run(
                count, bits, count, bits, bits, $"%r = {Shuffle(count, bits, "%a", "%b", Enumerable.Range(0, count).Select(place))}",
                (i, a, b, _) => place(i) < count ? a(place(i)) : b(place(i) - count), false);

            Assert.DoesNotContain(calls, static name => name is "UnzipEven" or "UnzipOdd" or "ZipHigh" or "TransposeEven" or "TransposeOdd" or "ExtractVector64");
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

    /// <summary>
    /// A vector of 128 bits whose upper half is made of another's elements, but for some that are of the first vector or are of no
    /// matter: these are not what an instruction that writes to the upper half would put there.
    /// </summary>
    [Theory]
    [InlineData(4, 5, true)]
    [InlineData(-1, 5, true)]
    [InlineData(4, -1, true)]
    [InlineData(0, 5, false)]
    [InlineData(4, 1, false)]
    [InlineData(1, 0, false)]
    public void AnElementOfTheFirstVectorIsNotOneOfTheHalf(int third, int fourth, bool isHalf)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            {{Header}}
            define void @run(ptr %first, ptr %second, ptr %to) {
              %a = load <4 x float>, ptr %first
              %w = load <2 x double>, ptr %second
              %n = fptrunc <2 x double> %w to <2 x float>
              %l = shufflevector <2 x float> %n, <2 x float> poison, <4 x i32> <i32 0, i32 1, i32 poison, i32 poison>
              %r = shufflevector <4 x float> %a, <4 x float> %l, <4 x i32> <i32 0, i32 1, i32 {{Place(third)}}, i32 {{Place(fourth)}}>
              %s = fadd <4 x float> %r, %r
              store <4 x float> %s, ptr %to
              ret void
            }
            """), "half.ll")],
            new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host, Compile = options => options.WidestVector = widest });
        float[] a = [1, 2, 3, 4], result = new float[4];
        double[] b = [5, 6];
        fixed (float* first = a, to = result)
        fixed (double* second = b)
        {
            program.Call("run", (nint)first, (nint)second, (nint)to);
        }

        float[] all = [.. a, 5, 6];
        Assert.Equal([2, 4, third < 0 ? result[2] : 2 * all[third], fourth < 0 ? result[3] : 2 * all[fourth]], result);
        Assert.Equal(isHalf, MethodCode.CallsOf(program, "run").Contains("ConvertToSingleUpper"));

        static string Place(int place) => place < 0 ? "poison" : place.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// NEON's functions of two values, one of which is known: a constant that is computed with is not a number in the instruction, as
    /// the count of a shift is.
    /// </summary>
    [Fact]
    public void AConstantIsAnOperandLikeAnother()
    {
        string[] integers =
        [
            "sqdmulh", "sqrdmulh", "sqadd", "uqadd", "sqsub", "uqsub", "suqadd", "usqadd", "shadd", "uhadd", "srhadd", "urhadd", "shsub", "uhsub", "sabd", "uabd", "smax", "umin",
            "addp", "smaxp", "uminp", "pmul", "sqshl", "uqshl", "sqrshl", "uqrshl", "sshl", "ushl", "srshl", "urshl",
        ];
        var functions = new List<(string Name, string Type, int Bits, bool IsFloat, string Result, string Code)>();
        foreach (string name in integers)
        {
            foreach (var (count, bits) in ((int, int)[])[(16, 8), (8, 8), (8, 16), (4, 16), (4, 32), (2, 32), (2, 64), (1, 32), (1, 64)])
            {
                bool isScalar = count == 1, isShift = name.Contains("shl", StringComparison.Ordinal), saturates = name.Contains('q', StringComparison.Ordinal);
                bool hasIt = name switch
                {
                    "sqdmulh" or "sqrdmulh" => bits is 16 or 32,
                    "pmul" => bits == 8,
                    "sshl" or "ushl" or "srshl" or "urshl" => !isScalar || bits == 64,
                    _ => isScalar ? saturates : bits < 64 || saturates || isShift || name == "addp",
                };
                if (hasIt)
                {
                    string type = isScalar ? $"i{bits}" : $"<{count} x i{bits}>";
                    functions.Add(($"{name}.{(isScalar ? "" : $"v{count}")}i{bits}", type, bits, false, type, ""));
                }
            }
        }

        foreach (string name in (string[])["fmulx", "frecps", "frsqrts", "fmaxnm", "fminnm", "fabd", "faddp", "fmaxnmp"])
        {
            foreach (var (count, bits) in ((int, int)[])[(4, 32), (2, 32), (2, 64), (1, 32), (1, 64)])
            {
                if (count == 1 && name is not ("fmulx" or "frecps" or "frsqrts"))
                {
                    continue;
                }

                string number = bits == 32 ? "float" : "double", type = count == 1 ? number : $"<{count} x {number}>";
                functions.Add(($"{name}.{(count == 1 ? "" : $"v{count}")}f{bits}", type, bits, true, type, ""));
            }
        }

        foreach (string name in (string[])["facge", "facgt"])
        {
            functions.Add(($"{name}.v4i32.v4f32", "<4 x float>", 32, true, "<4 x i32>", ""));
            functions.Add(($"{name}.i64.f64", "double", 64, true, "i64", ""));
        }

        functions.Add(("sqdmull.v4i32", "<4 x i16>", 16, false, "<4 x i32>", ""));
        functions.Add(("sqdmull.v2i64", "<2 x i32>", 32, false, "<2 x i64>", ""));
        functions.Add(("smull.v2i64", "<2 x i32>", 32, false, "<2 x i64>", ""));
        functions.Add(("pmull.v8i16", "<8 x i8>", 8, false, "<8 x i16>", ""));
        functions.Add(("sqdmulls.scalar", "i32", 32, false, "i64", ""));

        // (a product that is added to something, which is one instruction)
        const string Added = "%s = call i64 @llvm.aarch64.neon.sqadd.i64(i64 -4611686018427387904, i64 %r)\n", Taken = "%s = call i64 @llvm.aarch64.neon.sqsub.i64(i64 -9223372036854775000, i64 %r)\n";
        functions.Add(("sqdmulls.scalar", "i32", 32, false, "i64", Added));
        functions.Add(("sqdmulls.scalar", "i32", 32, false, "i64", Taken));

        foreach (string constant in (string[])["3", "-1", "least", "2"])
        {
            var code = new StringBuilder();
            var declared = new HashSet<string>();
            for (int n = 0; n < functions.Count; n++)
            {
                var (name, type, bits, isFloat, result, more) = functions[n];
                if (declared.Add(name))
                {
                    code.AppendLine($"declare {result} @llvm.aarch64.neon.{name}({type}, {type})");
                }

                foreach (string one in (string[])["ab", "aK", "Kb", "KK"])
                {
                    string known = isFloat ? constant == "least" ? "0x47E0000000000000" : constant + ".0" : constant == "least" ? $"{-(BigInteger.One << (bits - 1))}" : constant;
                    string all = type[0] == '<' ? $"<{string.Join(", ", Enumerable.Repeat($"{type[(type.IndexOf('x') + 2)..^1]} {known}", int.Parse(type[1..type.IndexOf(' ')], System.Globalization.CultureInfo.InvariantCulture)))}>" : known;
                    code.AppendLine($"define void @{one}{n}(ptr %first, ptr %second, ptr %to) {{")
                        .AppendLine($"%a = load {type}, ptr %first, align 1\n%b = load {type}, ptr %second, align 1")
                        .AppendLine($"%r = call {result} @llvm.aarch64.neon.{name}({type} {(one[0] == 'a' ? "%a" : all)}, {type} {(one[1] == 'b' ? "%b" : all)})")
                        .Append(more)
                        .AppendLine($"store {result} {(more.Length > 0 ? "%s" : "%r")}, ptr %to, align 1\nret void\n}}");
                }
            }

            using var program = CompiledProgram.Build(
                [ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + code), "constants.ll")],
                new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host, Compile = options => options.WidestVector = widest });
            var random = new Random(5);
            byte[] any = new byte[16], same = new byte[16], expected = new byte[16], found = new byte[16];
            for (int n = 0; n < functions.Count; n++)
            {
                var (name, _, bits, isFloat, _, _) = functions[n];
                for (int i = 0; i < 128 / bits; i++)
                {
                    BigInteger element = constant == "least" ? -(BigInteger.One << (bits - 1)) : BigInteger.Parse(constant, System.Globalization.CultureInfo.InvariantCulture);
                    ulong all = isFloat
                        ? bits == 32 ? BitConverter.SingleToUInt32Bits(constant == "least" ? MathF.ScaleB(1, 127) : (float)element) : BitConverter.DoubleToUInt64Bits(constant == "least" ? Math.ScaleB(1, 127) : (double)element)
                        : (ulong)Bits(element, bits);
                    for (int at = 0; at < bits / 8; at++)
                    {
                        same[(i * bits / 8) + at] = (byte)(all >> (8 * at));
                    }
                }

                random.NextBytes(any);
                fixed (byte* a = any, k = same, to = expected, result = found)
                {
                    foreach (var (one, first, second) in ((string, nint, nint)[])[("aK", (nint)a, (nint)k), ("Kb", (nint)k, (nint)a), ("KK", (nint)k, (nint)k)])
                    {
                        Array.Clear(expected);
                        Array.Clear(found);
                        program.Call("ab" + n, first, second, (nint)to);
                        program.Call(one + n, first, second, (nint)result);
                        Assert.True(expected.AsSpan().SequenceEqual(found), $"{name} with {constant} as {one}: {Convert.ToHexString(found)} and not {Convert.ToHexString(expected)}");
                    }
                }
            }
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
