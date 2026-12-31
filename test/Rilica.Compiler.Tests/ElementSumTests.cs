using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Loops that add up elements, or products of them (<c>ElementSums</c>): that the runtime's sums of 128 bits are what they
/// call, and that the results are those of adding one after another. Beside them are loops that look alike and are left alone.
/// </summary>
public abstract unsafe class ElementSumTests(int widest)
{
    /// <summary>How many elements of each of the two arrays are added up: several turns of a loop, in vectors of 8, 16 or 32.</summary>
    private const int Count = 448;

    private static readonly int[] s_numbers = [0, 1, 2, 127, 128, 129, 254, 255, 256, 32767, 32768, 32769, 65279, 65534, 65535, 77, 1000, 20091, 45000];

    /// <summary>
    /// A loop that adds vectors <c>%v</c>, which code makes of two vectors <c>%a</c> and <c>%b</c> of the arrays' elements, to
    /// sums, and all of those together. It starts with a number that it is given. (There may be fewer sums than elements.)
    /// </summary>
    private static string Loop(string code, int elementBits, int count, int bits, int elements = 0) => $$"""
        define i{{bits}} @run(ptr %first, ptr %second, i{{bits}} %start) {
        entry:
          %s0 = insertelement <{{count}} x i{{bits}}> <{{string.Join(", ", Enumerable.Repeat($"i{bits} poison", 1).Concat(Enumerable.Repeat($"i{bits} 0", count - 1)))}}>, i{{bits}} %start, i64 0
          br label %loop
        loop:
          %i = phi i64 [ 0, %entry ], [ %next, %loop ]
          %s = phi <{{count}} x i{{bits}}> [ %s0, %entry ], [ %t, %loop ]
          %x = getelementptr inbounds i{{elementBits}}, ptr %first, i64 %i
          %y = getelementptr inbounds i{{elementBits}}, ptr %second, i64 %i
          %a = load <{{Math.Max(count, elements)}} x i{{elementBits}}>, ptr %x, align 1
          %b = load <{{Math.Max(count, elements)}} x i{{elementBits}}>, ptr %y, align 1
          {{code}}
          %t = add <{{count}} x i{{bits}}> %s, %v
          %next = add nuw i64 %i, {{Math.Max(count, elements)}}
          %more = icmp ult i64 %next, {{Count}}
          br i1 %more, label %loop, label %done
        done:
          %r = call i{{bits}} @llvm.vector.reduce.add.v{{count}}i{{bits}}(<{{count}} x i{{bits}}> %t)
          ret i{{bits}} %r
        }
        """;

    /// <summary>Compiles a function of two arrays and a number, compares what it gives with what is expected, and gives the methods that it calls.</summary>
    private MethodBase[] Run(string function, int elementBits, Func<int, int, long> added, int bits = 32, int start = 12345)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{string.Join("\n", from size in (int[])[2, 4, 8, 16, 32] from sum in (int[])[16, 32, 64] select $"declare i{sum} @llvm.vector.reduce.add.v{size}i{sum}(<{size} x i{sum}>)")}}
            {{string.Join("\n", from size in (int[])[4, 8, 16, 32] from element in (int[])[16, 32] select $"declare <{size} x i{element}> @llvm.abs.v{size}i{element}(<{size} x i{element}>, i1)")}}

            {{function}}
            """), "sums.ll")],
            new CompiledProgram.Options
            {
                Link = static options => options.AddressModel = AddressModel.Host,
                Compile = options => options.WidestVector = widest,
            });

        ushort[] first = new ushort[Count], second = new ushort[Count];
        byte* a = stackalloc byte[Count * 2], b = stackalloc byte[Count * 2];
        for (int round = 0; round < 24; round++)
        {
            // (the last ones are all of the numbers that are the furthest from 0, where a sum could be too much)
            long expected = start;
            for (int i = 0; i < Count; i++)
            {
                first[i] = (ushort)(round switch { 20 or 22 => 0xFFFF, 21 => 0x8080, 23 => 0x8000, _ => s_numbers[(round + i) % s_numbers.Length] });
                second[i] = (ushort)(round switch { 20 => 0xFFFF, 21 => 0x8080, 22 => 0, 23 => 0x8000, _ => s_numbers[((round * 5) + (i * 3) + (i / 19)) % s_numbers.Length] });
                if (elementBits == 8)
                {
                    (a[i], b[i]) = ((byte)first[i], (byte)second[i]);
                    expected += added(a[i], b[i]);
                }
                else
                {
                    (((ushort*)a)[i], ((ushort*)b)[i]) = (first[i], second[i]);
                    expected += added(first[i], second[i]);
                }
            }

            long found = bits == 64 ? (long)program.Call("run", (nint)a, (nint)b, (long)start)! : (int)program.Call("run", (nint)a, (nint)b, start)!;
            Assert.Equal(bits switch { 16 => (short)expected, 32 => (int)expected, _ => expected }, bits == 16 ? (short)found : found);
        }

        return MethodCode.MethodsOf(program, "run");
    }

    private void IsSummedBy(string method, string function, int elementBits, Func<int, int, long> added, int bits = 32)
    {
        var methods = Run(function, elementBits, added, bits);
        Assert.Contains(method, methods.Select(static method => method.Name));
        Assert.DoesNotContain(methods, IsWidening);

        // (to 16 bits they may be widened, as factors)
        static bool IsWidening(MethodBase method) =>
            (method.Name.StartsWith("Widen", StringComparison.Ordinal) || method.Name.StartsWith("ConvertToVector", StringComparison.Ordinal)) &&
            ((MethodInfo)method).ReturnType.GetGenericArguments()[0] is var element && element != typeof(short) && element != typeof(ushort);
    }

    private static string Widened(int count, string op = "zext", int from = 8, int to = 32) =>
        $"%p = {op} <{count} x i{from}> %a to <{count} x i{to}>\n%q = {op} <{count} x i{from}> %b to <{count} x i{to}>\n";

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void Bytes(int count)
    {
        IsSummedBy("VectorSumOfBytesAndAdd", Loop($"%v = zext <{count} x i8> %a to <{count} x i32>", 8, count, 32), 8, static (a, _) => a);
        IsSummedBy("VectorSumOfBytesAndAdd", Loop($"%v = sext <{count} x i8> %a to <{count} x i32>", 8, count, 32), 8, static (a, _) => (sbyte)a);
        IsSummedBy("VectorSumOfBytesTo64AndAdd", Loop($"%v = zext <{count} x i8> %a to <{count} x i64>", 8, count, 64), 8, static (a, _) => a, 64);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void AbsoluteDifferences(int count)
    {
        string code = Widened(count) + $"%d = sub nsw <{count} x i32> %p, %q\n%w = call <{count} x i32> @llvm.abs.v{count}i32(<{count} x i32> %d, i1 true)\n";
        IsSummedBy("VectorSumOfDifferencesAndAdd", Loop($"{code}%v = add <{count} x i32> %w, zeroinitializer", 8, count, 32), 8, static (a, b) => Math.Abs(a - b));
        IsSummedBy("VectorSumOfDifferencesTo64AndAdd", Loop($"{code}%v = zext <{count} x i32> %w to <{count} x i64>", 8, count, 64), 8, static (a, b) => Math.Abs(a - b), 64);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void ProductsOfBytes(int count)
    {
        string product = $"%v = mul <{count} x i32> %p, %q";
        IsSummedBy("VectorSumOfByteProductsAndAdd", Loop(Widened(count) + product, 8, count, 32), 8, static (a, b) => a * b);
        IsSummedBy("VectorSumOfByteProductsAndAdd", Loop(Widened(count, "sext") + product, 8, count, 32), 8, static (a, b) => (sbyte)a * (sbyte)b);

        // (one with a sign and one without)
        IsSummedBy(
            "VectorSumOfProductPairsAndAdd", Loop($"%p = zext <{count} x i8> %a to <{count} x i32>\n%q = sext <{count} x i8> %b to <{count} x i32>\n{product}", 8, count, 32), 8,
            static (a, b) => a * (sbyte)b);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void SquaresOfDifferences(int count)
    {
        string code = Widened(count) + $"%d = sub nsw <{count} x i32> %p, %q\n%w = mul nsw <{count} x i32> %d, %d\n";
        IsSummedBy("VectorSumOfByteProductsAndAdd", Loop($"{code}%v = add <{count} x i32> %w, zeroinitializer", 8, count, 32), 8, static (a, b) => (a - b) * (a - b));
        foreach (string op in (string[])["zext", "sext"])
        {
            IsSummedBy("VectorSumOfByteProducts", Loop($"{code}%v = {op} <{count} x i32> %w to <{count} x i64>", 8, count, 64), 8, static (a, b) => (a - b) * (a - b), 64);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void Numbers16Bits(int count)
    {
        IsSummedBy("VectorAddPairsWidenedAndAdd", Loop($"%v = sext <{count} x i16> %a to <{count} x i32>", 16, count, 32), 16, static (a, _) => (short)a);
        IsSummedBy("VectorSumOfProductPairsAndAdd", Loop($"{Widened(count, "sext", 16)}%v = mul <{count} x i32> %p, %q", 16, count, 32), 16, static (a, b) => (short)a * (short)b);
        IsSummedBy("VectorSumOfProductPairsAndAdd", Loop($"{Widened(count, "sext", 16)}%v = mul <{count} x i32> %p, {Splat(count, -32768)}", 16, count, 32), 16, static (a, _) => (short)a * -32768);

        // (two of the furthest number's squares are 2 to the 31st: a number without a sign)
        IsSummedBy(
            "VectorSumOfProductPairs", Loop($"{Widened(count, "sext", 16)}%w = mul <{count} x i32> %p, %p\n%v = zext <{count} x i32> %w to <{count} x i64>", 16, count, 64), 16,
            static (a, _) => (short)a * (short)a, 64);
    }

    /// <summary>Differences and sums of bytes have 16 bits, and may be the factors.</summary>
    [Fact]
    public void ProductsOfDifferences() => IsSummedBy(
        "VectorSumOfProductPairsAndAdd", Loop($"{Widened(16)}%d = sub <16 x i32> %p, %q\n%e = add <16 x i32> %q, %p\n%v = mul <16 x i32> %d, %e", 8, 16, 32), 8, static (a, b) => (a - b) * (a + b));

    /// <summary>What is not added to a sum of its own is added to the one that there is, and bytes to that of numbers of 16 bits too.</summary>
    [Fact]
    public void SeveralAddends()
    {
        IsSummedBy("VectorSumOfBytesAndAdd", Loop($"{Widened(16)}%v = add <16 x i32> %p, %q", 8, 16, 32), 8, static (a, b) => a + b);
        IsSummedBy(
            "VectorSumOfBytesAndAdd", Loop($"{Widened(16)}%m = mul <16 x i32> %q, {Splat(16, -3)}\n%n = add <16 x i32> %m, %p\n%v = add <16 x i32> %n, {Splat(16, 7)}", 8, 16, 32), 8,
            static (a, b) => a + (b * -3) + 7);
    }

    /// <summary>A loop of a loop, and one that adds to two sums in a turn and those together after it.</summary>
    [Fact]
    public void SeveralSums()
    {
        IsSummedBy("VectorSumOfBytesAndAdd", $$"""
            define i32 @run(ptr %first, ptr %second, i32 %start) {
            entry:
              br label %outer
            outer:
              %j = phi i64 [ 0, %entry ], [ %j1, %next ]
              %u = phi <16 x i32> [ {{Splat(16, 100)}}, %entry ], [ %s1, %next ]
              br label %inner
            inner:
              %i = phi i64 [ %j, %outer ], [ %i1, %inner ]
              %s = phi <16 x i32> [ %u, %outer ], [ %s1, %inner ]
              %x = getelementptr inbounds i8, ptr %first, i64 %i
              %a = load <16 x i8>, ptr %x, align 1
              %v = zext <16 x i8> %a to <16 x i32>
              %s1 = add <16 x i32> %v, %s
              %i1 = add i64 %i, 64
              %more = icmp ult i64 %i1, {{Count}}
              br i1 %more, label %inner, label %next
            next:
              %j1 = add i64 %j, 16
              %again = icmp ult i64 %j1, 64
              br i1 %again, label %outer, label %done
            done:
              %all = call i32 @llvm.vector.reduce.add.v16i32(<16 x i32> %s1)
              %less = sub i32 %all, 1600
              %r = add i32 %less, %start
              ret i32 %r
            }
            """, 8, static (a, _) => a);
        IsSummedBy("VectorSumOfDifferencesAndAdd", $$"""
            define i32 @run(ptr %first, ptr %second, i32 %start) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %s = phi <16 x i32> [ undef, %entry ], [ %s1, %loop ]
              %t = phi <16 x i32> [ zeroinitializer, %entry ], [ %t1, %loop ]
              %x = getelementptr inbounds i8, ptr %first, i64 %i
              %y = getelementptr inbounds i8, ptr %second, i64 %i
              %x1 = getelementptr inbounds i8, ptr %x, i64 16
              %y1 = getelementptr inbounds i8, ptr %y, i64 16
              {{string.Join("\n  ", from part in (string[])["", "1"] from line in (string[])[
                  "%a# = load <16 x i8>, ptr %x#, align 1", "%b# = load <16 x i8>, ptr %y#, align 1", "%p# = zext <16 x i8> %a# to <16 x i32>",
                  "%q# = zext <16 x i8> %b# to <16 x i32>", "%d# = sub <16 x i32> %q#, %p#", "%w# = call <16 x i32> @llvm.abs.v16i32(<16 x i32> %d#, i1 false)"] select line.Replace("#", part))}}
              %s1 = add <16 x i32> %s, %w
              %t1 = add <16 x i32> %t, %w1
              %next = add i64 %i, 32
              %more = icmp ult i64 %next, {{Count}}
              br i1 %more, label %loop, label %done
            done:
              %all = add <16 x i32> %s1, %t1
              %sum = call i32 @llvm.vector.reduce.add.v16i32(<16 x i32> %all)
              %r = add i32 %sum, %start
              ret i32 %r
            }
            """, 8, static (a, b) => Math.Abs(a - b));
    }

    /// <summary>The same by the intrinsic with which clang adds to fewer sums, and what there is no operation for.</summary>
    [Fact]
    public void PartialSums()
    {
        IsSummedBy("VectorSumOfByteProductsAndAdd", Partial($"{Widened(16)}%v = mul nuw nsw <16 x i32> %p, %q", 8, 16, 4, 32), 8, static (a, b) => a * b);
        IsSummedBy("VectorSumOfByteProductsAndAdd", Partial($"{Widened(32, "sext")}%v = mul nsw <32 x i32> %p, %q", 8, 32, 4, 32), 8, static (a, b) => (sbyte)a * (sbyte)b);
        IsSummedBy("VectorSumOfBytesTo64AndAdd", Partial("%v = zext <16 x i8> %a to <16 x i64>", 8, 16, 2, 64), 8, static (a, _) => a, 64);
        Run(Partial($"{Widened(16, "sext", 16)}%w = mul <16 x i32> %p, %q\n%v = sext <16 x i32> %w to <16 x i64>", 16, 16, 2, 64), 16, static (a, b) => (short)a * (short)b, 64);
        Run(Partial($"{Widened(16, "zext", 16)}%w = mul <16 x i32> %p, %q\n%v = sub <16 x i32> zeroinitializer, %w", 16, 16, 8, 32), 16, static (a, b) => -(a * (long)b));
        Run(Partial("%v = zext <8 x i8> %a to <8 x i32>", 8, 8, 2, 32), 8, static (a, _) => a);

        // Sums of 16 bits, which there is no operation for (C adds bytes to a short of its own in them)
        Run(Partial("%v = zext <16 x i8> %a to <16 x i16>", 8, 16, 8, 16), 8, static (a, _) => a, 16);
        Run(Partial("%v = sext <16 x i8> %a to <16 x i16>", 8, 16, 8, 16), 8, static (a, _) => (sbyte)a, 16);
        Run(Partial("%p = zext <16 x i8> %a to <16 x i16>\n%q = zext <16 x i8> %b to <16 x i16>\n%v = mul <16 x i16> %p, %q", 8, 16, 8, 16), 8, static (a, b) => a * b, 16);

        static string Partial(string code, int elementBits, int count, int sums, int bits)
        {
            string sum = $"<{sums} x i{bits}>", to = $"v{sums}i{bits}", vector = $"<{count} x i{bits}>";
            return $"declare {sum} @llvm.vector.partial.reduce.add.{to}.v{count}i{bits}({sum}, {vector})\n" +
                Loop(code, elementBits, sums, bits, count).Replace($"%t = add {sum} %s, %v", $"%t = call {sum} @llvm.vector.partial.reduce.add.{to}.v{count}i{bits}({sum} %s, {vector} %v)");
        }
    }

    /// <summary>
    /// A block of rows of so many elements, each of which has a sum <c>%r</c> of vectors that code makes of <c>%a</c> and <c>%b</c>. The sums
    /// are added to each other as numbers, and to the number that is given after some of them.
    /// </summary>
    private static string Rows(string code, int elementBits, int count, bool isOfWider = false, string? last = null)
    {
        var text = new StringBuilder("define i32 @run(ptr %first, ptr %second, i32 %start) {\n");
        string sum = "0";
        for (int row = 0; row < Count / count; row++)
        {
            string body = $"%x = getelementptr inbounds i{elementBits}, ptr %first, i64 {row * count}\n%y = getelementptr inbounds i{elementBits}, ptr %second, i64 {row * count}\n";
            foreach (var (vector, from) in (ReadOnlySpan<(string, string)>)[("%a", "%x"), ("%b", "%y")])
            {
                // (the rest of a wider vector is still in the register then)
                body += isOfWider
                    ? $"%w{vector[1..]} = load <16 x i8>, ptr {from}, align 1\n{vector} = shufflevector <16 x i8> %w{vector[1..]}, <16 x i8> poison, <{count} x i32> <{string.Join(", ", Enumerable.Range(0, count).Select(static i => $"i32 {i}"))}>\n"
                    : $"{vector} = load <{count} x i{elementBits}>, ptr {from}, align 1\n";
            }

            body += $"{code}\n%r = call i32 @llvm.vector.reduce.add.v{count}i32(<{count} x i32> %v)\n%s = add i32 {sum}, %r\n";
            if (row == 2)
            {
                body += "%n = add i32 %start, %s\n";
                sum = "%n";
            }
            else
            {
                sum = "%s";
            }

            text.Append(Regex.Replace(body, "%(?!first|second|start)([a-z]+)", match => match.Index > 0 && body.LastIndexOf($"add i32 {match.Value}, %r", StringComparison.Ordinal) == match.Index - 8
                ? $"{match.Value}{row - 1}"
                : $"{match.Value}{row}"));
        }

        return text.Append(last ?? $"ret i32 {sum}{(Count / count) - 1}\n").Append('}').ToString();
    }

    private static string Differences(int count) =>
        $"{Widened(count, to: 16)}%d = sub nsw <{count} x i16> %p, %q\n%f = call <{count} x i16> @llvm.abs.v{count}i16(<{count} x i16> %d, i1 false)\n%v = zext <{count} x i16> %f to <{count} x i32>";

    /// <summary>The rows of a block of pixels: added up in one vector for no more rows than its sums of 16 bits can take.</summary>
    [Theory]
    [InlineData(4, "Of4", 4)]
    [InlineData(8, "Of8", 2)]
    [InlineData(16, "", 1)]
    [InlineData(32, "", 1)]
    public void RowsOfDifferences(int count, string of, int vectors)
    {
        foreach (bool isOfWider in (bool[])[false, true])
        {
            if (isOfWider && count > 8)
            {
                continue;
            }

            var methods = Run(Rows(Differences(count), 8, count, isOfWider), 8, static (a, b) => Math.Abs(a - b)).Select(static method => method.Name).ToArray();
            Assert.Equal(vectors, methods.Count(name => name == $"VectorSumOfDifferences{of}To16"));
            Assert.Equal(vectors, methods.Count(name => name == $"VectorSumOfAll{of}"));
            Assert.Contains($"VectorSumOfDifferences{of}To16AndAdd", methods);
            Assert.DoesNotContain("Sum", methods);
        }
    }

    /// <summary>One row by itself in each turn of a loop.</summary>
    [Theory]
    [InlineData(4, "VectorSumOfAllDifferencesOf4")]
    [InlineData(8, "VectorSumOfAllDifferencesOf8")]
    [InlineData(16, "VectorSumOfAllDifferences")]
    [InlineData(32, "VectorSumOfDifferencesTo16AndAdd")]
    public void ARowInALoop(int count, string method)
    {
        var methods = Run($$"""
            define i32 @run(ptr %first, ptr %second, i32 %start) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %s = phi i32 [ %start, %entry ], [ %t, %loop ]
              %x = getelementptr inbounds i8, ptr %first, i64 %i
              %y = getelementptr inbounds i8, ptr %second, i64 %i
              %a = load <{{count}} x i8>, ptr %x, align 1
              %b = load <{{count}} x i8>, ptr %y, align 1
              {{Differences(count)}}
              %r = call i32 @llvm.vector.reduce.add.v{{count}}i32(<{{count}} x i32> %v)
              %t = add i32 %s, %r
              %next = add nuw i64 %i, {{count}}
              %more = icmp ult i64 %next, {{Count}}
              br i1 %more, label %loop, label %done
            done:
              ret i32 %t
            }
            """, 8, static (a, b) => Math.Abs(a - b)).Select(static method => method.Name).ToArray();
        Assert.Contains(method, methods);
        Assert.DoesNotContain("Sum", methods);
    }

    /// <summary>Rows of other numbers, which are added up in sums of 32 bits.</summary>
    [Fact]
    public void RowsOfOthers()
    {
        Assert.Single(Run(Rows($"{Widened(16, "sext", 16)}%v = mul <16 x i32> %p, %q", 16, 16), 16, static (a, b) => (short)a * (short)b), static method => method.Name == "Sum");
        Assert.Single(Run(Rows($"{Widened(8, "sext", 16)}%v = mul <8 x i32> %p, %q", 16, 8), 16, static (a, b) => (short)a * (short)b), static method => method.Name == "Sum");
        Assert.Single(Run(Rows("%v = zext <16 x i8> %a to <16 x i32>", 8, 16), 8, static (a, _) => a), static method => method.Name == "Sum");
    }

    /// <summary>A row whose sum something else takes too, or that is taken from another, is added up by itself, and the others together.</summary>
    [Fact]
    public void RowsThatAreTakenTwice()
    {
        const int Last = (Count / 16) - 1;
        string twice = $"%m = xor i32 %r1, %r{Last - 1}\n%o = xor i32 %m, %r{Last - 1}\n%u = sub i32 %s{Last}, %o\n%z = add i32 %u, %r1\nret i32 %z\n";
        var methods = Run(Rows(Differences(16), 8, 16, last: twice), 8, static (a, b) => Math.Abs(a - b)).Select(static method => method.Name).ToArray();
        Assert.Equal(2, methods.Count(static name => name == "VectorSumOfAllDifferences"));
        Assert.Single(methods, "VectorSumOfAll");
    }

    /// <summary>Many vectors that are added one after the other, with no loop.</summary>
    [Fact]
    public void ALongChainOfVectors()
    {
        const int Turns = 5000;
        var text = new StringBuilder($"define i32 @run(ptr %first, ptr %second, i32 %start) {{\n%a = load <16 x i8>, ptr %first, align 1\n%b = load <16 x i8>, ptr %second, align 1\n{Differences(16)}\n");
        for (int i = 0; i < Turns; i++)
        {
            text.Append($"%s{i} = add <16 x i32> {(i == 0 ? "%v" : $"%s{i - 1}")}, %v\n");
        }

        text.Append($"%r = call i32 @llvm.vector.reduce.add.v16i32(<16 x i32> %s{Turns - 1})\n%t = add i32 %r, %start\nret i32 %t\n}}");
        int turn = 0;
        Run(text.ToString(), 8, (a, b) => turn++ % Count < 16 ? (Turns + 1) * Math.Abs(a - b) : 0);
    }

    /// <summary>What the sums cannot give, or what something else takes.</summary>
    [Fact]
    public void WhatIsLeftAlone()
    {
        // A sum of 64 bits of products that may be below zero, or of numbers that are too large for 32 bits together
        IsLeft(Loop($"{Widened(16, "sext", 16)}%w = mul <16 x i32> %p, %q\n%v = sext <16 x i32> %w to <16 x i64>", 16, 16, 64), 16, static (a, b) => (short)a * (short)b, 64);
        IsLeft(Loop("%v = sext <16 x i8> %a to <16 x i64>", 8, 16, 64), 8, static (a, _) => (sbyte)a, 64);

        // Factors that do not have 16 bits with a sign
        IsLeft(Loop($"{Widened(16, "zext", 16)}%v = mul <16 x i32> %p, %q", 16, 16, 32), 16, static (a, b) => a * (long)b);
        IsLeft(Loop($"{Widened(16, "sext", 16)}%v = mul <16 x i32> %p, {Splat(16, 32768)}", 16, 16, 32), 16, static (a, _) => (short)a * 32768L);
        IsLeft(Loop($"{Widened(16, "sext", 16)}%d = sub <16 x i32> %p, %q\n%v = mul <16 x i32> %d, %d", 16, 16, 32), 16, static (a, b) => ((short)a - (short)b) * (long)((short)a - (short)b));

        // Sums that are looked at one by one
        IsLeft(
            Loop("%v = zext <16 x i8> %a to <16 x i32>", 8, 16, 32).Replace("ret i32 %r", "%o = extractelement <16 x i32> %t, i64 15\n%k = sub i32 %r, %o\n%r1 = add i32 %k, %o\nret i32 %r1"), 8,
            static (a, _) => a);

        void IsLeft(string function, int elementBits, Func<int, int, long> added, int bits = 32) =>
            Assert.DoesNotContain(Run(function, elementBits, added, bits), static method => method.Name.StartsWith("VectorSumOf", StringComparison.Ordinal));
    }

    private static string Splat(int count, int number) => $"<{string.Join(", ", Enumerable.Repeat($"i32 {number}", count))}>";
}

public class ElementSumTestsWith128Bits() : ElementSumTests(128);

public class ElementSumTestsWith256Bits() : ElementSumTests(256);

public class ElementSumTestsWith512Bits() : ElementSumTests(512);
