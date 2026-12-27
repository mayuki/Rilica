using System.Numerics;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// What a processor has an instruction for and the IR says with wider elements (<c>VectorIdioms</c>): that the runtime's
/// method for it is called, and computes what the IR does. Beside each is what looks like it and is something else.
/// </summary>
public abstract unsafe class VectorIdiomTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>Elements that are more or less than others by one, and at both ends.</summary>
    private static readonly long[] s_numbers =
    [
        0, 1, -1, 2, 127, 128, 129, 254, 255, 256, -127, -128, -129, 32766, 32767, 32768, -32767, -32768, -32769, 65534, 65535, 65536, 20091, 17734, -20091,
        0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x7FFF8000, 0x12345678, 0x9ABCDEF0, 98765,
    ];

    /// <summary>A function <c>run</c> of two vectors that are read from memory (<c>%a</c>, <c>%b</c>) and one that is stored (<c>%r</c>).</summary>
    private CompiledProgram Build<TFrom, TTo>(int count, string code, string declarations = "")
        where TFrom : unmanaged
        where TTo : unmanaged
    {
        string from = $"<{count} x i{8 * sizeof(TFrom)}>", to = $"<{count} x i{8 * sizeof(TTo)}>";
        string ir = $$"""
            {{Header}}{{declarations}}
            define void @run(ptr %from, ptr %second, ptr %to) {
              %a = load {{from}}, ptr %from, align 1
              %b = load {{from}}, ptr %second, align 1
              {{code}}
              store {{to}} %r, ptr %to, align 1
              ret void
            }
            """;
        return CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(ir), "idiom.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });
    }

    /// <summary>
    /// Compiles a function (<see cref="Build"/>), runs it with every pair of numbers in some place, and gives the methods
    /// that it calls.
    /// </summary>
    private string[] Run<TFrom, TTo>(int count, string code, Func<TFrom, TFrom, TTo> expected, string declarations = "")
        where TFrom : unmanaged, IBinaryInteger<TFrom>
        where TTo : unmanaged, IBinaryInteger<TTo>
    {
        using var program = Build<TFrom, TTo>(count, code, declarations);
        TFrom[] first = new TFrom[count], second = new TFrom[count];
        var result = new TTo[count];
        for (int start = 0; start < s_numbers.Length * s_numbers.Length; start += count)
        {
            for (int i = 0; i < count; i++)
            {
                first[i] = TFrom.CreateTruncating(s_numbers[(start + i) / s_numbers.Length % s_numbers.Length]);
                second[i] = TFrom.CreateTruncating(s_numbers[(start + i) % s_numbers.Length]);
            }

            fixed (TFrom* a = first, b = second)
            fixed (TTo* r = result)
            {
                program.Call("run", (nint)a, (nint)b, (nint)r);
            }

            for (int i = 0; i < count; i++)
            {
                Assert.True(result[i] == expected(first[i], second[i]), $"{first[i]}, {second[i]}: {result[i]} and not {expected(first[i], second[i])}");
            }
        }

        return MethodCode.CallsOf(program, "run");
    }

    private static string Repeat(int count, int bits, long number) => $"<{string.Join(", ", Enumerable.Repeat($"i{bits} {number}", count))}>";

    // ---- Elements that become wider ----

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(32)]
    public void ElementsBecomeSeveralTimesAsWide(int count)
    {
        string Code(string op, int from, int to) => $"%r = {op} <{count} x i{from}> %a to <{count} x i{to}>";
        Run<byte, uint>(count, Code("zext", 8, 32), static (a, _) => a);
        Run<sbyte, int>(count, Code("sext", 8, 32), static (a, _) => a);
        Run<byte, ulong>(count, Code("zext", 8, 64), static (a, _) => a);
        Run<sbyte, long>(count, Code("sext", 8, 64), static (a, _) => a);
        Run<ushort, ulong>(count, Code("zext", 16, 64), static (a, _) => a);
        Run<short, long>(count, Code("sext", 16, 64), static (a, _) => a);
        Run<uint, ulong>(count, Code("zext", 32, 64), static (a, _) => a);
        Run<int, long>(count, Code("sext", 32, 64), static (a, _) => a);
    }

    /// <summary>Four quarters of 16 bytes in 32 bits each: of two halves in 16, not each from the bytes on.</summary>
    [Theory]
    [InlineData("zext")]
    [InlineData("sext")]
    public void TheQuartersOfAVectorShareWhatIsWidenedFirst(string op)
    {
        string code = $"%r = {op} <16 x i8> %a to <16 x i32>";
        var calls = op == "zext" ? Run<byte, uint>(16, code, static (a, _) => a) : Run<sbyte, int>(16, code, static (a, _) => a);
        if (widest == 128)
        {
            Assert.Equal(3, calls.Count(static name => name == "WidenLower"));
            Assert.Equal(3, calls.Count(static name => name == "VectorWidenUpper"));
        }
        else if (widest == 256)
        {
            Assert.Equal(3, calls.Count(static name => name == "WidenLower"));
        }
    }

    [Theory]
    [InlineData("zext")]
    [InlineData("sext")]
    public void TheUpperHalfIsWidenedInPlace(string op)
    {
        // (the function reads 16 bytes and gives as many numbers: those of the half, twice)
        string all = string.Join(", ", Enumerable.Range(0, 16).Select(static i => $"i32 {i % 8}"));
        string Code(int start) => $$"""
            %u = shufflevector <16 x i8> %a, <16 x i8> poison, <8 x i32> <{{string.Join(", ", Enumerable.Range(start, 8).Select(static i => $"i32 {i}"))}}>
            %w = {{op}} <8 x i8> %u to <8 x i16>
            %r = shufflevector <8 x i16> %w, <8 x i16> poison, <16 x i32> <{{all}}>
            """;
        Assert.Contains("VectorWidenUpper", CallsOf(Code(8)));
        Assert.DoesNotContain("VectorWidenUpper", CallsOf(Code(7)));

        string[] CallsOf(string code)
        {
            using var program = Build<sbyte, short>(16, code);
            sbyte[] from = [.. Enumerable.Range(0, 16).Select(static i => (sbyte)((i * 37) - 128))];
            var result = new short[16];
            fixed (sbyte* a = from)
            fixed (short* r = result)
            {
                program.Call("run", (nint)a, (nint)a, (nint)r);
            }

            int start = code.Contains("<i32 8,", StringComparison.Ordinal) ? 8 : 7;
            for (int i = 0; i < 16; i++)
            {
                sbyte value = from[start + (i % 8)];
                Assert.Equal(op == "sext" ? value : (byte)value, result[i]);
            }

            return MethodCode.CallsOf(program, "run");
        }
    }

    /// <summary>
    /// A stretch out of two vectors whose bytes are all widened, as a filter that looks at the points beside each has it: the
    /// upper half is widened where it is, and is not a stretch of its own that is put into the lower half for it.
    /// </summary>
    [Fact]
    public void BothHalvesOfAStretchAreWidenedInPlace()
    {
        using var program = Build<byte, ushort>(16, $"""
            %s = shufflevector <16 x i8> %a, <16 x i8> %b, <16 x i32> <{string.Join(", ", Enumerable.Range(15, 16).Select(static i => $"i32 {i}"))}>
            %w = zext <16 x i8> %s to <16 x i16>
            %n = zext <16 x i8> %b to <16 x i16>
            %r = add <16 x i16> %w, %n
            """);
        byte[] first = [.. Enumerable.Range(0, 16).Select(static i => (byte)(i * 17))], second = [.. Enumerable.Range(0, 16).Select(static i => (byte)(255 - (i * 9)))];
        var result = new ushort[16];
        fixed (byte* a = first, b = second)
        fixed (ushort* r = result)
        {
            program.Call("run", (nint)a, (nint)b, (nint)r);
        }

        Assert.Equal(Enumerable.Range(0, 16).Select(i => (ushort)((i == 0 ? first[15] : second[i - 1]) + second[i])), result);
        if (widest == 128)
        {
            Assert.Equal(["VectorExtract"], MethodCode.CallsOf(program, "run").Where(static name => name.EndsWith("Extract", StringComparison.Ordinal)));
        }
    }

    /// <summary>Truth values of a comparison as numbers of another width than those that were compared.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(32)]
    public void TruthValuesBecomeNumbersOfAnyWidth(int count)
    {
        string Code(string op, int from, int to) => $"%c = icmp ult <{count} x i{from}> %a, %b\n%r = {op} <{count} x i1> %c to <{count} x i{to}>";
        Run<byte, byte>(count, Code("zext", 8, 8), static (a, b) => (byte)(a < b ? 1 : 0));
        Run<byte, ushort>(count, Code("sext", 8, 16), static (a, b) => (ushort)(a < b ? 0xFFFF : 0));
        Run<byte, uint>(count, Code("zext", 8, 32), static (a, b) => a < b ? 1u : 0);
        Run<byte, int>(count, Code("sext", 8, 32), static (a, b) => a < b ? -1 : 0);
        Run<byte, ulong>(count, Code("zext", 8, 64), static (a, b) => a < b ? 1u : 0);
        Run<ushort, long>(count, Code("sext", 16, 64), static (a, b) => a < b ? -1 : 0);
        Run<uint, byte>(count, Code("zext", 32, 8), static (a, b) => (byte)(a < b ? 1 : 0));
        Run<uint, sbyte>(count, Code("sext", 32, 8), static (a, b) => (sbyte)(a < b ? -1 : 0));
        Run<ulong, byte>(count, Code("zext", 64, 8), static (a, b) => (byte)(a < b ? 1 : 0));
        Run<ulong, short>(count, Code("sext", 64, 16), static (a, b) => (short)(a < b ? -1 : 0));
    }

    // ---- Products ----

    /// <summary>The runtime's method for products of so many bits in all.</summary>
    private string Widened(int bits) => Math.Min(bits, widest) is var width && width == 128 ? "VectorMultiplyWidened" : $"VectorMultiplyWidened{width}";

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void AProductOfWidenedNumbersIsOneOfTheirOwnWidth(int count)
    {
        string wide = $"<{count} x i32>", narrow = $"<{count} x i16>", method = Widened(32 * count);
        string Code(string left, string right) => $"%x = {left} {narrow} %a to {wide}\n%y = {right} {narrow} %b to {wide}\n%r = mul {wide} %x, %y";
        var signed = Run<short, int>(count, Code("sext", "sext"), static (a, b) => a * b);
        Assert.Contains(count > 4 && widest == 128 ? "VectorMultiplyWidenedUpper" : method, signed);

        // (without a sign it is less to do for 128 bits only, and for 256 as much; one of each kind is none of both)
        var calls = Run<ushort, uint>(count, Code("zext", "zext"), static (a, b) => (uint)a * b);
        Assert.Equal(Math.Min(32 * count, widest) <= 256, calls.Contains(method));
        Assert.DoesNotContain(method, Run<short, int>(count, Code("sext", "zext"), static (a, b) => a * (ushort)b));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void AProductOfWidened32BitsIsOneOfTheirOwnWidth(int count)
    {
        string wide = $"<{count} x i64>", narrow = $"<{count} x i32>", method = Widened(64 * count);
        string Code(string op) => $"%x = {op} {narrow} %a to {wide}\n%y = {op} {narrow} %b to {wide}\n%r = mul {wide} %x, %y";
        Assert.Contains(method, Run<int, long>(count, Code("sext"), static (a, b) => (long)a * b));
        Assert.Contains(method, Run<uint, ulong>(count, Code("zext"), static (a, b) => (ulong)a * b));
    }

    [Theory]
    [InlineData(4, -20091, true)]
    [InlineData(8, 32767, true)]
    [InlineData(16, -32768, true)]
    [InlineData(8, 32768, false)]
    public void AProductWithAConstantIsToo(int count, int by, bool isFound)
    {
        string wide = $"<{count} x i32>";
        var calls = Run<short, int>(count, $"%x = sext <{count} x i16> %a to {wide}\n%r = mul {wide} {Repeat(count, 32, by)}, %x", (a, _) => a * by);
        Assert.Equal(isFound, calls.Any(static name => name.StartsWith("VectorMultiplyWidened", StringComparison.Ordinal)));

        // Bytes, which are numbers of 16 bits with a sign as well, and without one: there is a product of those too
        calls = Run<byte, int>(count, $"%x = zext <{count} x i8> %a to {wide}\n%r = mul {wide} %x, {Repeat(count, 32, by)}", (a, _) => a * by);
        Assert.Contains(calls, static name => name.StartsWith("VectorMultiplyWidened", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(4, 16)]
    [InlineData(8, 16)]
    [InlineData(8, 19)]
    [InlineData(16, 16)]
    [InlineData(16, 31)]
    [InlineData(16, 15)]
    public void TheHigherHalfOfAProductIsTheOnlyOneComputed(int count, int places)
    {
        string wide = $"<{count} x i32>", narrow = $"<{count} x i16>";
        string Code(string extend, string shift) => $"""
            %x = {extend} {narrow} %a to {wide}
            %y = {extend} {narrow} %b to {wide}
            %p = mul {wide} %x, %y
            %s = {shift} {wide} %p, {Repeat(count, 32, places)}
            %r = trunc {wide} %s to {narrow}
            """;
        foreach (string[] calls in (string[][])
        [
            Run<short, short>(count, Code("sext", "ashr"), (a, b) => (short)((a * b) >> places)),
            Run<short, short>(count, Code("sext", "lshr"), (a, b) => (short)((a * b) >>> places)),
            Run<ushort, ushort>(count, Code("zext", "ashr"), (a, b) => (ushort)((int)((uint)a * b) >> places)),
            Run<ushort, ushort>(count, Code("zext", "lshr"), (a, b) => (ushort)((uint)a * b >> places)),
        ])
        {
            Assert.Equal(places >= 16, calls.Any(static name => name is "VectorMultiplyHigh" or "VectorMultiplyHighOfFour"));
        }
    }

    // ---- The products that AArch64 doubles ----

    private const string Doubled = "declare <8 x i16> @llvm.aarch64.neon.sqdmulh.v8i16(<8 x i16>, <8 x i16>)\n";

    private static short DoubledHigh(int a, int b) => (short)Math.Min((a * b) >> 15, short.MaxValue);

    [Theory]
    [InlineData(20091, "VectorMultiplyDoubledHigh")]
    [InlineData(17734, "VectorMultiplyDoubledHigh")]
    [InlineData(-17734, "VectorMultiplyDoubledHigh")]
    [InlineData(-32767, "VectorMultiplyDoubledHigh")]
    [InlineData(16383, "VectorMultiplyDoubledHigh")]
    [InlineData(-32768, "VectorMultiplyHigh")]
    public void TwiceAProductWithAConstantIsOneWithTwiceTheConstant(int by, string without)
    {
        string product = $"%p = call <8 x i16> @llvm.aarch64.neon.sqdmulh.v8i16(<8 x i16> %a, <8 x i16> {Repeat(8, 16, by)})\n";
        Assert.DoesNotContain(without, Run<short, short>(8, product.Replace("%p", "%r"), (a, _) => DoubledHigh(a, by), Doubled));

        // Half of that is the higher half as it is
        Assert.DoesNotContain(
            without, Run<short, short>(8, product + $"%r = ashr <8 x i16> %p, {Repeat(8, 16, 1)}", (a, _) => (short)(DoubledHigh(a, by) >> 1), Doubled));
    }

    [Fact]
    public void TwiceAProductStopsAtTheGreatestNumber()
    {
        Assert.Contains("VectorMultiplyDoubledHigh", Run<short, short>(
            8, "%r = call <8 x i16> @llvm.aarch64.neon.sqdmulh.v8i16(<8 x i16> %a, <8 x i16> %b)", static (a, b) => DoubledHigh(a, b), Doubled));
        string rounded = Doubled.Replace("sqdmulh", "sqrdmulh");
        Assert.Contains("VectorMultiplyRoundedHigh", Run<short, short>(
            8, "%r = call <8 x i16> @llvm.aarch64.neon.sqrdmulh.v8i16(<8 x i16> %a, <8 x i16> %b)", static (a, b) => DoubledHigh2(a, b), rounded));
        Assert.Contains("VectorMultiplyRounded", Run<short, short>(
            8, $"%r = call <8 x i16> @llvm.aarch64.neon.sqrdmulh.v8i16(<8 x i16> %a, <8 x i16> {Repeat(8, 16, -32767)})", static (a, _) => DoubledHigh2(a, -32767), rounded));

        static short DoubledHigh2(int a, int b) => (short)Math.Min(((a * b) + (1 << 14)) >> 15, short.MaxValue);
    }

    // ---- Elements of half the bits ----

    [Theory]
    [InlineData(8, 16, 8)]
    [InlineData(16, 16, 8)]
    [InlineData(32, 16, 8)]
    [InlineData(4, 32, 16)]
    [InlineData(8, 32, 16)]
    [InlineData(16, 32, 16)]
    [InlineData(4, 32, 8)]
    [InlineData(8, 32, 8)]
    [InlineData(16, 32, 8)]
    public void ElementsThatAreLimitedAndCutStopAtTheEnds(int count, int from, int to)
    {
        string wide = $"<{count} x i{from}>", suffix = $"v{count}i{from}";
        string declarations = string.Concat(((string[])["smin", "smax", "umin"]).Select(name => $"declare {wide} @llvm.{name}.{suffix}({wide}, {wide})\n"));
        string Limit(string name, string result, string of, long by) => $"%{result} = call {wide} @llvm.{name}.{suffix}({wide} %{of}, {wide} {Repeat(count, from, by)})\n";
        string cut = $"%r = trunc {wide} %y to <{count} x i{to}>";
        long most = (1L << to) - 1, mostSigned = most >> 1, leastSigned = -mostSigned - 1;

        // With the lower end first or last, and one that stops one before it
        Check("VectorNarrowSaturated", Limit("smin", "x", "a", mostSigned) + Limit("smax", "y", "x", leastSigned), a => Math.Clamp(a, leastSigned, mostSigned));
        Check("VectorNarrowSaturated", Limit("smax", "x", "a", leastSigned) + Limit("smin", "y", "x", mostSigned), a => Math.Clamp(a, leastSigned, mostSigned));
        Check(null, Limit("smax", "x", "a", leastSigned + 1) + Limit("smin", "y", "x", mostSigned), a => Math.Clamp(a, leastSigned + 1, mostSigned));

        // To numbers without a sign, of such with one and of such without
        Check("VectorNarrowToUnsigned", Limit("smax", "x", "a", 0) + Limit("smin", "y", "x", most), a => Math.Clamp(a, 0, most));
        Check("VectorNarrowToUnsigned", Limit("smax", "x", "a", 0) + Limit("umin", "y", "x", most), a => Math.Clamp(a, 0, most));
        Check("VectorNarrowSaturated", Limit("umin", "y", "a", most), a => Math.Min(from == 16 ? (ushort)a : (uint)a, most));

        void Check(string? method, string code, Func<long, long> expected)
        {
            string[] calls = (from, to) switch
            {
                (16, 8) => Run<short, byte>(count, code + cut, (a, _) => (byte)expected(a), declarations),
                (32, 16) => Run<int, ushort>(count, code + cut, (a, _) => (ushort)expected(a), declarations),
                _ => Run<int, byte>(count, code + cut, (a, _) => (byte)expected(a), declarations),
            };
            if (method is not null)
            {
                Assert.Contains(method, calls);
                Assert.DoesNotContain("Min", calls);
            }
            else
            {
                Assert.DoesNotContain("VectorNarrowSaturated", calls);
            }
        }
    }

    // ---- Products of upper halves, sums of products, averages ----

    private static string Half(string name, string of, int bits, bool isUpper) =>
        $"%{name} = shufflevector <{128 / bits} x i{bits}> %{of}, <{128 / bits} x i{bits}> poison, " +
        $"<{64 / bits} x i32> <{string.Join(", ", Enumerable.Range(isUpper ? 64 / bits : 0, 64 / bits).Select(static i => $"i32 {i}"))}>\n";

    private static string Joined(int count, int bits) =>
        $"%r = shufflevector <{count} x i{bits}> %low, <{count} x i{bits}> %high, " +
        $"<{2 * count} x i32> <{string.Join(", ", Enumerable.Range(0, 2 * count).Select(static i => $"i32 {i}"))}>";

    [Fact]
    public void TheProductsOfBothHalvesShareWhatIsMultiplied()
    {
        static string Code(string op, int bits)
        {
            string half = $"<{64 / bits} x i{bits}>", wide = $"<{64 / bits} x i{2 * bits}>";
            string Product(string name, string a, string b) =>
                $"%w{a} = {op} {half} %{a} to {wide}\n%w{b} = {op} {half} %{b} to {wide}\n%{name} = mul {wide} %w{a}, %w{b}\n";
            return Half("al", "a", bits, false) + Half("bl", "b", bits, false) + Half("au", "a", bits, true) + Half("bu", "b", bits, true) +
                Product("low", "al", "bl") + Product("high", "au", "bu") + Joined(64 / bits, 2 * bits);
        }

        var calls = Run<short, int>(8, Code("sext", 16), static (a, b) => a * b);
        Assert.Contains("VectorMultiplyWidenedLower", calls);
        Assert.Contains("VectorMultiplyWidenedUpper", calls);
        Assert.Contains("VectorMultiplyWidenedUpper", Run<ushort, uint>(8, Code("zext", 16), static (a, b) => (uint)a * b));
        Assert.Contains("VectorMultiplyWidenedUpper", Run<int, long>(4, Code("sext", 32), static (a, b) => (long)a * b));
        Assert.Contains("VectorMultiplyWidenedUpper", Run<uint, ulong>(4, Code("zext", 32), static (a, b) => (ulong)a * b));
    }

    /// <summary>What a transformation of an image's block is made of: two products with constants, added or not, and a rounding between.</summary>
    [Theory]
    [InlineData("add", 2217, 5352, 14500, true)]
    [InlineData("sub", 2217, 5352, 7500, true)]
    [InlineData("add", 32767, -32768, 0, true)]
    [InlineData("add", -32768, -32768, 0, true)]
    [InlineData("sub", -32768, 32767, 1, true)]
    [InlineData("sub", 5, -32768, 0, false)]
    public void TheSumOfTwoProductsIsOneOperation(string op, int first, int second, int between, bool isFound)
    {
        int Expected(short a, short b) => unchecked((a * first) + between + (op == "add" ? b * second : -(b * second)));
        string Sum(string name, string a, string b) => $"""
            %w{a} = sext <4 x i16> %{a} to <4 x i32>
            %w{b} = sext <4 x i16> %{b} to <4 x i32>
            %p{a} = mul <4 x i32> %w{a}, {Repeat(4, 32, first)}
            %p{b} = mul <4 x i32> %w{b}, {Repeat(4, 32, second)}
            {(between == 0 ? "" : $"%s{a} = add <4 x i32> %p{a}, {Repeat(4, 32, between)}")}
            %{name} = {op} <4 x i32> {(between == 0 ? $"%p{a}" : $"%s{a}")}, %p{b}

            """;
        var calls = Run<short, int>(
            8,
            Half("al", "a", 16, false) + Half("bl", "b", 16, false) + Half("au", "a", 16, true) + Half("bu", "b", 16, true) +
                Sum("low", "al", "bl") + Sum("high", "au", "bu") + Joined(4, 32),
            Expected);
        Assert.Equal(isFound, calls.Contains("VectorSumOfProducts"));
        Assert.Equal(isFound, calls.Contains("VectorSumOfProductsUpper"));
    }

    [Fact]
    public void TheSumOfTwoProductsOfVectorsIsOneOperation()
    {
        // (a product that something else takes too is made anyway)
        static string Code(string last) => $"""
            %wa = sext <4 x i16> %a to <4 x i32>
            %wb = sext <4 x i16> %b to <4 x i32>
            %ab = mul <4 x i32> %wa, %wb
            %bb = mul <4 x i32> %wb, %wb
            %s = add <4 x i32> %bb, %ab
            {last}
            """;
        Assert.Contains("VectorSumOfProducts", Run<short, int>(4, Code("%r = xor <4 x i32> %s, zeroinitializer"), static (a, b) => unchecked((a * b) + (b * b))));
        Assert.DoesNotContain("VectorSumOfProducts", Run<short, int>(4, Code("%r = xor <4 x i32> %s, %ab"), static (a, b) => unchecked((a * b) + (b * b)) ^ (a * b)));
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(16, 8)]
    [InlineData(32, 8)]
    [InlineData(4, 16)]
    [InlineData(8, 16)]
    [InlineData(16, 16)]
    public void HalfASumOfTwoNumbersIsOneOperation(int count, int bits)
    {
        string narrow = $"<{count} x i{bits}>", wide = $"<{count} x i{2 * bits}>";
        string Code(int more) => $"""
            %wa = zext {narrow} %a to {wide}
            %wb = zext {narrow} %b to {wide}
            %o = add {wide} %wa, {Repeat(count, 2 * bits, more)}
            %s = add {wide} %o, %wb
            %h = lshr {wide} %s, {Repeat(count, 2 * bits, 1)}
            %r = trunc {wide} %h to {narrow}
            """;
        string Without() => Code(0).Replace($"%o = add {wide} %wa, {Repeat(count, 2 * bits, 0)}\n", "", StringComparison.Ordinal).Replace("%o, %wb", "%wa, %wb", StringComparison.Ordinal);
        string Intrinsic(string name) => $"%r = call {narrow} @llvm.aarch64.neon.{name}.v{count}i{bits}({narrow} %a, {narrow} %b)";
        string Declared(string name) => $"declare {narrow} @llvm.aarch64.neon.{name}.v{count}i{bits}({narrow}, {narrow})";

        void Check(string code, int more, string? method, string declarations = "")
        {
            var calls = bits == 8
                ? Run<byte, byte>(count, code, (a, b) => (byte)((a + b + more) >> 1), declarations)
                : Run<ushort, ushort>(count, code, (a, b) => (ushort)((a + b + more) >> 1), declarations);
            if (method is null)
            {
                Assert.DoesNotContain(calls, static name => name.StartsWith("VectorAverage", StringComparison.Ordinal));
            }
            else
            {
                Assert.Contains(method, calls);
            }
        }

        Check(Code(1), 1, "VectorAverageRounded");
        Check(Without(), 0, "VectorAverage");
        Check(Code(2), 2, null);
        if (count * bits <= 128)
        {
            Check(Intrinsic("urhadd"), 1, "VectorAverageRounded", Declared("urhadd"));
            Check(Intrinsic("uhadd"), 0, "VectorAverage", Declared("uhadd"));
        }
    }

    // ---- Divisions by a constant ----

    /// <summary>
    /// What takes each of the ways: powers of two, factors that an element has and ones of a bit more, even numbers, and those at
    /// the end of what an element has.
    /// </summary>
    public static TheoryData<int, int, int> Divisors
    {
        get
        {
            var data = new TheoryData<int, int, int>();
            foreach (var (count, bits) in ((int, int)[])[(4, 8), (8, 8), (16, 8), (64, 8), (4, 16), (8, 16), (32, 16), (2, 32), (4, 32), (16, 32)])
            {
                foreach (int divisor in (int[])[1, 2, 3, 5, 7, 9, 10, 14, 25, 28, 64, 100, 125, 127, 128, 255, 641, 1000, 32767, 32768, 65535, 1_000_000_007, int.MaxValue])
                {
                    if (divisor >> bits == 0)
                    {
                        data.Add(count, bits, divisor);
                    }
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Divisors))]
    public void ADivisionByAConstantIsAProduct(int count, int bits, int divisor)
    {
        switch (bits)
        {
            case 8:
                Check<byte, sbyte>();
                break;
            case 16:
                Check<ushort, short>();
                break;
            default:
                Check<uint, int>();
                break;
        }

        void Check<TUnsigned, TSigned>()
            where TUnsigned : unmanaged, IBinaryInteger<TUnsigned>
            where TSigned : unmanaged, IBinaryInteger<TSigned>
        {
            TUnsigned by = TUnsigned.CreateTruncating(divisor), all = TUnsigned.AllBitsSet;
            Of("udiv", by, x => x / by);
            Of("urem", by, x => x % by);
            Of("udiv", all, x => x / all);
            Of("urem", all, x => x % all);

            // (the least number divided by -1 is none)
            var signed = TSigned.CreateTruncating(divisor);
            foreach (var number in (TSigned[])[signed, unchecked(-signed)])
            {
                if (number != TSigned.AllBitsSet)
                {
                    Of("sdiv", number, x => x / number);
                    Of("srem", number, x => x % number);
                }
            }
        }

        void Of<T>(string op, T by, Func<T, T> expected) where T : unmanaged, IBinaryInteger<T> => Assert.DoesNotContain(
            "VectorBinary",
            Run<T, T>(count, $"%r = {op} <{count} x i{bits}> %a, {Repeat(count, bits, long.CreateTruncating(by))}", (a, _) => expected(a)));
    }

    [Fact]
    public void ADivisionByOtherNumbersIsDoneByElements()
    {
        Assert.Contains("VectorBinary", Run<ushort, ushort>(8, $"%one = or <8 x i16> %b, {Repeat(8, 16, 1)}\n%r = udiv <8 x i16> %a, %one", static (a, b) => (ushort)(a / (b | 1))));
    }

    // ---- What a loop's vectors were given for how it was written (VectorNarrowing) ----

    /// <summary>
    /// Elements that are widened for a subtraction that stops at zero, and cut: what is subtracted is also more than the narrow
    /// ones can be.
    /// </summary>
    [Theory]
    [InlineData(8, 16)]
    [InlineData(16, 16)]
    [InlineData(32, 16)]
    [InlineData(16, 8)]
    public void ASubtractionThatStopsAtZeroIsOneOfTheNarrowNumbers(int count, int bits)
    {
        string wide = $"<{count} x i32>", narrow = $"<{count} x i{bits}>", declaration = $"declare {wide} @llvm.usub.sat.v{count}i32({wide}, {wide})";
        string Code(string amount) => $"""
            %x = zext {narrow} %a to {wide}
            {amount}
            %d = call {wide} @llvm.usub.sat.v{count}i32({wide} %x, {wide} %by)
            %r = trunc {wide} %d to {narrow}
            """;
        string three = $"%y = zext {narrow} %b to {wide}\n%by = mul {wide} %y, {Repeat(count, 32, 3)}", number = $"%by = or {wide} zeroinitializer, {Repeat(count, 32, 300)}";
        if (bits == 16)
        {
            Assert.Equal(1, Subtractions(Run<ushort, ushort>(count, Code(three), static (a, b) => (ushort)Math.Max(a - (3 * b), 0), declaration)));
            Run<ushort, ushort>(count, Code(number), static (a, _) => (ushort)Math.Max(a - 300, 0), declaration);
        }
        else
        {
            Assert.Equal(1, Subtractions(Run<byte, byte>(count, Code(three), static (a, b) => (byte)Math.Max(a - (3 * b), 0), declaration)));
            Run<byte, byte>(count, Code(number), static (_, _) => 0, declaration);
        }

        // (as many as there are vectors of the narrow numbers)
        int Subtractions(string[] calls) => calls.Count(static name => name.Contains("Subtract", StringComparison.Ordinal)) / Math.Max(count * bits / widest, 1);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void VectorsThatAreTurnedRoundTwiceAreNotTurned(int count)
    {
        string type = $"<{count} x i16>", declaration = $"declare {type} @llvm.umax.v{count}i16({type}, {type})";
        string Turned(string to, string from) =>
            $"{to} = shufflevector {type} {from}, {type} poison, <{count} x i32> <{string.Join(", ", Enumerable.Range(0, count).Reverse().Select(static i => $"i32 {i}"))}>\n";
        string both = Turned("%x", "%a") + Turned("%y", "%b") + $"%s = add {type} %x, {Repeat(count, 16, 77)}\n";
        Assert.DoesNotContain(
            "Shuffle",
            Run<ushort, ushort>(
                count, both + $"%m = call {type} @llvm.umax.v{count}i16({type} %s, {type} %y)\n" + Turned("%r", "%m"), static (a, b) => Math.Max((ushort)(a + 77), b), declaration));

        // One that is wanted as it is as well, and one that is not turned
        Run<ushort, ushort>(count, both + $"%d = sub {type} %s, %y\n" + Turned("%t", "%d") + Turned("%u", "%d") + $"%r = or {type} %t, %u", static (a, b) => (ushort)(a + 77 - b));
        using var program = Build<ushort, ushort>(count, Turned("%x", "%a") + $"%s = sub {type} %x, %b\n" + Turned("%r", "%s"));
        ushort[] first = [.. Enumerable.Range(0, count).Select(static i => (ushort)(i * 1000))], second = [.. Enumerable.Range(0, count).Select(static i => (ushort)(i * i))];
        var result = new ushort[count];
        fixed (ushort* a = first, b = second, r = result)
        {
            program.Call("run", (nint)a, (nint)b, (nint)r);
        }

        Assert.Equal([.. Enumerable.Range(0, count).Select(i => (ushort)(first[i] - second[count - 1 - i]))], result);
    }

    [Fact]
    public void TwoVectorsThatAreCutAndPutTogetherAreOneInstruction()
    {
        const string Declarations = """
            declare <8 x i16> @llvm.smin.v8i16(<8 x i16>, <8 x i16>)
            declare <8 x i16> @llvm.smax.v8i16(<8 x i16>, <8 x i16>)

            """;
        string low = Repeat(8, 16, 0), high = Repeat(8, 16, 255);
        string halves = $"""
            %lower = shufflevector <16 x i16> %a, <16 x i16> poison, <8 x i32> <i32 0, i32 1, i32 2, i32 3, i32 4, i32 5, i32 6, i32 7>
            %upper = shufflevector <16 x i16> %a, <16 x i16> poison, <8 x i32> <i32 8, i32 9, i32 10, i32 11, i32 12, i32 13, i32 14, i32 15>
            """;
        string Cut(string of, string to) => $"""

            {to}.x = call <8 x i16> @llvm.smax.v8i16(<8 x i16> {of}, <8 x i16> {low})
            {to}.y = call <8 x i16> @llvm.smin.v8i16(<8 x i16> {to}.x, <8 x i16> {high})
            {to} = trunc <8 x i16> {to}.y to <8 x i8>

            """;
        string both = $"%r = shufflevector <8 x i8> %c, <8 x i8> %d, <16 x i32> <{string.Join(", ", Enumerable.Range(0, 16).Select(static i => $"i32 {i}"))}>";
        var calls = Run<short, byte>(
            16, halves + Cut("%lower", "%c") + Cut("%upper", "%d") + both, static (a, _) => (byte)Math.Clamp(a, (short)0, (short)255), Declarations);
        Assert.Single(calls, "VectorNarrowToUnsigned");
        Assert.DoesNotContain("Shuffle", calls);

        // Cut without a limit they are the even elements of both
        calls = Run<short, byte>(
            16, $"{halves}\n%c = trunc <8 x i16> %lower to <8 x i8>\n%d = trunc <8 x i16> %upper to <8 x i8>\n{both}", static (a, _) => (byte)a);
        Assert.Single(calls, "VectorUnzipEven");
        Assert.DoesNotContain("Narrow", calls);
    }
}

public class VectorIdiomTestsWith128Bits() : VectorIdiomTests(128);

public class VectorIdiomTestsWith256Bits() : VectorIdiomTests(256);

public class VectorIdiomTestsWith512Bits() : VectorIdiomTests(512);
