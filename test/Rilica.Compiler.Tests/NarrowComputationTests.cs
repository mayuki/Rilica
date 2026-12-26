using System.Reflection;
using System.Runtime.Intrinsics;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Vectors that C computes in 32 bits though 16 are enough (<c>NarrowComputations</c>): that no vector of 32 bits is left,
/// and that the results are what 32 bits give. Beside each is what looks like it and needs the 32 bits.
/// </summary>
public abstract unsafe class NarrowComputationTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        declare <16 x i32> @llvm.abs.v16i32(<16 x i32>, i1)
        declare <16 x i32> @llvm.umin.v16i32(<16 x i32>, <16 x i32>)
        declare <16 x i32> @llvm.umax.v16i32(<16 x i32>, <16 x i32>)
        declare <16 x i32> @llvm.smin.v16i32(<16 x i32>, <16 x i32>)
        declare <16 x i32> @llvm.smax.v16i32(<16 x i32>, <16 x i32>)
        declare <16 x i32> @llvm.usub.sat.v16i32(<16 x i32>, <16 x i32>)

        """;

    private const int Count = 16;

    /// <summary>The numbers at the ends of each size, and some between.</summary>
    private static readonly int[] s_numbers = [0, 1, 2, 127, 128, 129, 254, 255, 256, 32767, 32768, 32769, 65279, 65534, 65535, 77, 1000, 20091, 45000];

    private static string Splat(int number) => $"<{string.Join(", ", Enumerable.Repeat($"i32 {number}", Count))}>";

    /// <summary>
    /// Compiles code that makes <c>%r</c>, a vector of 16 elements of so many bits, of vectors of 32 bits that were widened from
    /// bytes (<c>%a</c>, <c>%b</c>) and from shorts (<c>%c</c> without a sign, <c>%d</c> with one), compares each element
    /// with what is expected, and gives the methods that the code calls.
    /// </summary>
    private MethodBase[] Run(string code, Func<int, int, int, int, int> expected, int bits = 8)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            {{Header}}
            define void @run(ptr %first, ptr %second, ptr %third, ptr %to, ptr %other, i32 %n) {
              %a8 = load <16 x i8>, ptr %first, align 1
              %b8 = load <16 x i8>, ptr %second, align 1
              %c16 = load <16 x i16>, ptr %third, align 1
              %a = zext <16 x i8> %a8 to <16 x i32>
              %b = zext <16 x i8> %b8 to <16 x i32>
              %c = zext <16 x i16> %c16 to <16 x i32>
              %d = sext <16 x i16> %c16 to <16 x i32>
              {{code}}
              store <16 x i{{bits}}> %r, ptr %to, align 1
              ret void
            }
            """), "narrow.ll")],
            new CompiledProgram.Options
            {
                Link = static options => options.AddressModel = AddressModel.Host,
                Compile = options => options.WidestVector = widest,
            });

        byte[] first = new byte[Count], second = new byte[Count], result = new byte[Count * bits / 8];
        var third = new ushort[Count];
        var other = new int[Count];
        for (int round = 0; round < 80; round++)
        {
            for (int i = 0; i < Count; i++)
            {
                first[i] = (byte)s_numbers[(round + i) % s_numbers.Length];
                second[i] = (byte)s_numbers[((round * 5) + (i * 3) + (round / 19)) % s_numbers.Length];
                third[i] = (ushort)s_numbers[((round * 7) + (i * 11) + (round / 7)) % s_numbers.Length];
            }

            fixed (byte* a = first, b = second, r = result)
            fixed (ushort* c = third)
            fixed (int* o = other)
            {
                program.Call("run", (nint)a, (nint)b, (nint)c, (nint)r, (nint)o, 1234567);
            }

            for (int i = 0; i < Count; i++)
            {
                int value = expected(first[i], second[i], third[i], (short)third[i]) & ((1 << bits) - 1);
                int found = bits == 8 ? result[i] : BitConverter.ToUInt16(result, 2 * i);
                Assert.True(value == found, $"{found} and not {value} of {first[i]}, {second[i]}, {third[i]} by {code}");
            }
        }

        return MethodCode.MethodsOf(program, "run");
    }

    /// <summary>Whether a method takes or gives vectors with elements of 32 bits.</summary>
    private static bool IsWide(MethodBase method) =>
        method.GetParameters().Select(static parameter => parameter.ParameterType).Append((method as MethodInfo)?.ReturnType ?? typeof(void)).Concat(method.DeclaringType!.IsGenericType ? [method.DeclaringType] : [])
            .Any(static type => type.IsGenericType && type.GetGenericArguments()[0] is var element && (element == typeof(int) || element == typeof(uint)) &&
                type.GetGenericTypeDefinition() is var vector && (vector == typeof(Vector128<>) || vector == typeof(Vector256<>) || vector == typeof(Vector512<>)));

    private void IsNarrow(string code, Func<int, int, int, int, int> expected, int bits = 8) => Assert.DoesNotContain(Run(code, expected, bits), IsWide);

    private void IsNotNarrow(string code, Func<int, int, int, int, int> expected, int bits = 8) => Assert.Contains(Run(code, expected, bits), IsWide);

    [Fact]
    public void TheEdgesOfAnImage() => IsNarrow(
        $"""
          %m = and <16 x i32> %c, {Splat(255)}
          %x = sub <16 x i32> %a, %b
          %y = sub <16 x i32> %m, %a
          %z = shl <16 x i32> %y, {Splat(1)}
          %across = add <16 x i32> %x, %z
          %t = sub <16 x i32> %x, %m
          %down = shl <16 x i32> %t, {Splat(2)}
          %p = call <16 x i32> @llvm.abs.v16i32(<16 x i32> %across, i1 true)
          %q = call <16 x i32> @llvm.abs.v16i32(<16 x i32> %down, i1 true)
          %s = add <16 x i32> %p, %q
          %l = call <16 x i32> @llvm.umin.v16i32(<16 x i32> %s, <16 x i32> {Splat(255)})
          %r = trunc <16 x i32> %l to <16 x i8>
        """,
        static (a, b, c, _) => Math.Min(Math.Abs(a - b + (2 * ((c & 255) - a))) + Math.Abs(4 * (a - b - (c & 255))), 255));

    /// <summary>The bits that are kept are of the lower 16, whatever is above them.</summary>
    [Theory]
    [InlineData("lshr", 8, true)]
    [InlineData("ashr", 8, true)]
    [InlineData("lshr", 3, true)]
    [InlineData("lshr", 9, false)]
    [InlineData("ashr", 9, false)]
    [InlineData("lshr", 16, false)]
    public void BitsOfASumOfProducts(string shift, int by, bool isNarrow)
    {
        string code = $"""
              %x = mul <16 x i32> %a, {Splat(177)}
              %y = mul <16 x i32> %b, {Splat(-250)}
              %z = mul <16 x i32> %c, {Splat(2229)}
              %s = add <16 x i32> %x, {Splat(128)}
              %t = add <16 x i32> %s, %y
              %u = add <16 x i32> %z, %t
              %v = {shift} <16 x i32> %u, {Splat(by)}
              %r = trunc <16 x i32> %v to <16 x i8>
            """;
        int Expected(int a, int b, int c, int d) => ((a * 177) + 128 + (b * -250) + (c * 2229)) >> by;
        if (isNarrow)
        {
            IsNarrow(code, Expected);
        }
        else
        {
            IsNotNarrow(code, Expected);
        }
    }

    /// <summary>A shift to the right of a number that has 16 bits is right in all of them, with a sign or without one.</summary>
    [Fact]
    public void ShiftsOfNumbersThatHave16Bits()
    {
        IsNarrow(
            $"%x = mul <16 x i32> %a, {Splat(257)}\n%y = lshr <16 x i32> %x, {Splat(3)}\n%z = add <16 x i32> %y, %b\n%r = trunc <16 x i32> %z to <16 x i16>",
            static (a, b, _, _) => ((a * 257) >> 3) + b, bits: 16);
        IsNarrow(
            $"%x = mul <16 x i32> %a, {Splat(257)}\n%y = ashr <16 x i32> %x, {Splat(3)}\n%z = add <16 x i32> %y, %b\n%r = trunc <16 x i32> %z to <16 x i16>",
            static (a, b, _, _) => ((a * 257) >> 3) + b, bits: 16);
        IsNarrow(
            $"%x = sub <16 x i32> %a, %b\n%y = ashr <16 x i32> %x, {Splat(3)}\n%z = mul <16 x i32> %y, %c\n%r = trunc <16 x i32> %z to <16 x i16>",
            static (a, b, c, _) => ((a - b) >> 3) * c, bits: 16);

        // (the bits that come in from above are ones here, and the 13 lowest are not enough)
        IsNotNarrow(
            $"%x = sub <16 x i32> %a, %b\n%y = lshr <16 x i32> %x, {Splat(3)}\n%z = add <16 x i32> %y, %c\n%r = trunc <16 x i32> %z to <16 x i16>",
            static (a, b, c, _) => (int)((uint)(a - b) >> 3) + c, bits: 16);
        IsNotNarrow(
            $"%x = add <16 x i32> %d, %a\n%y = ashr <16 x i32> %x, {Splat(1)}\n%r = trunc <16 x i32> %y to <16 x i16>",
            static (a, _, _, d) => (d + a) >> 1, bits: 16);
    }

    [Theory]
    [InlineData("umin", 0, 1, true)]
    [InlineData("umax", 0, 1, true)]
    [InlineData("smin", 0, 1, true)]
    [InlineData("smax", 0, 1, true)]
    [InlineData("smin", -300, 1, true)]
    [InlineData("smax", -300, 1, true)]
    [InlineData("umin", -300, 1, false)]
    [InlineData("umax", 0, 258, false)]
    [InlineData("smax", -300, 200, false)]
    public void LimitsOfNumbers(string operation, int added, int by, bool isNarrow)
    {
        string code = $"""
              %x = mul <16 x i32> %a, {Splat(by)}
              %y = add <16 x i32> %x, {Splat(added)}
              %l = call <16 x i32> @llvm.{operation}.v16i32(<16 x i32> %y, <16 x i32> %b)
              %k = add <16 x i32> %l, %b
              %r = trunc <16 x i32> %k to <16 x i8>
            """;
        int Expected(int a, int b, int c, int d) => b + operation switch
        {
            "umin" => (int)uint.Min((uint)((a * by) + added), (uint)b),
            "umax" => (int)uint.Max((uint)((a * by) + added), (uint)b),
            "smin" => int.Min((a * by) + added, b),
            _ => int.Max((a * by) + added, b),
        };
        if (isNarrow)
        {
            IsNarrow(code, Expected);
        }
        else
        {
            IsNotNarrow(code, Expected);
        }
    }

    /// <summary>Without a sign the least number of 16 bits has one that is a number of 16 bits too.</summary>
    [Fact]
    public void DistancesFromZero()
    {
        const string Distance = "%x = call <16 x i32> @llvm.abs.v16i32(<16 x i32> %d, i1 true)\n";
        IsNarrow($"{Distance}%y = lshr <16 x i32> %x, {Splat(4)}\n%z = add <16 x i32> %y, %a\n%r = trunc <16 x i32> %z to <16 x i16>", static (a, _, _, d) => (Math.Abs(d) >> 4) + a, bits: 16);
        IsNarrow($"{Distance}%y = call <16 x i32> @llvm.umin.v16i32(<16 x i32> %x, <16 x i32> %c)\n%r = trunc <16 x i32> %y to <16 x i16>", static (_, _, c, d) => Math.Min(Math.Abs(d), c), bits: 16);

        // (of what may be more or less than numbers of 16 bits it is another one)
        IsNotNarrow(
            "%w = sub <16 x i32> %d, %a\n%x = call <16 x i32> @llvm.abs.v16i32(<16 x i32> %w, i1 true)\n%r = trunc <16 x i32> %x to <16 x i16>", static (a, _, _, d) => Math.Abs(d - a), bits: 16);
    }

    [Fact]
    public void ASubtractionThatStopsAtZero() => IsNarrow(
        $"%x = shl <16 x i32> %a, {Splat(1)}\n%y = call <16 x i32> @llvm.usub.sat.v16i32(<16 x i32> %x, <16 x i32> %b)\n%z = lshr <16 x i32> %y, {Splat(1)}\n%r = trunc <16 x i32> %z to <16 x i8>",
        static (a, b, _, _) => Math.Max((2 * a) - b, 0) >> 1);

    [Theory]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(255)]
    public void AMeanOfNumbers(int by) => IsNarrow(
        $"%x = mul <16 x i32> %a, {Splat(200)}\n%y = add <16 x i32> %x, %b\n%q = udiv <16 x i32> %y, {Splat(by)}\n%s = urem <16 x i32> %y, {Splat(by)}\n%z = sub <16 x i32> %q, %s\n%r = trunc <16 x i32> %z to <16 x i8>",
        (a, b, _, _) => (((a * 200) + b) / by) - (((a * 200) + b) % by));

    /// <summary>A number that is divided by another that is not known, but is never 0.</summary>
    [Fact]
    public void ADivisionByNumbers() => IsNarrow(
        $"%x = mul <16 x i32> %a, {Splat(257)}\n%y = call <16 x i32> @llvm.umax.v16i32(<16 x i32> %b, <16 x i32> {Splat(1)})\n%q = udiv <16 x i32> %x, %y\n%s = urem <16 x i32> %x, %y\n%z = xor <16 x i32> %q, %s\n%r = trunc <16 x i32> %z to <16 x i16>",
        static (a, b, _, _) => (a * 257 / Math.Max(b, 1)) ^ (a * 257 % Math.Max(b, 1)),
        bits: 16);

    [Theory]
    [InlineData("ult")]
    [InlineData("sge")]
    [InlineData("eq")]
    public void AChoiceByAComparison(string predicate) => IsNarrow(
        $"""
          %x = add <16 x i32> %a, %b
          %y = shl <16 x i32> %x, {Splat(1)}
          %i = icmp {predicate} <16 x i32> %y, {Splat(256)}
          %s = select <16 x i1> %i, <16 x i32> %y, <16 x i32> %c
          %t = xor <16 x i32> %s, %a
          %r = trunc <16 x i32> %t to <16 x i8>
        """,
        (a, b, c, _) => a ^ (predicate switch { "ult" => 2 * (a + b) < 256, "sge" => 2 * (a + b) >= 256, _ => 2 * (a + b) == 256 } ? 2 * (a + b) : c));

    /// <summary>A comparison of numbers of which some are above and some below the half of what 16 bits hold.</summary>
    [Fact]
    public void ComparisonsWithAndWithoutASign()
    {
        IsNarrow(
            "%i = icmp slt <16 x i32> %c, %a\n%s = select <16 x i1> %i, <16 x i32> %c, <16 x i32> %b\n%t = add <16 x i32> %s, %a\n%r = trunc <16 x i32> %t to <16 x i8>",
            static (a, b, c, _) => a + (c < a ? c : b));
        IsNarrow(
            "%i = icmp slt <16 x i32> %d, %a\n%s = select <16 x i1> %i, <16 x i32> %c, <16 x i32> %b\n%t = add <16 x i32> %s, %a\n%r = trunc <16 x i32> %t to <16 x i8>",
            static (a, b, c, d) => a + (d < a ? c : b));
        IsNotNarrow(
            "%i = icmp slt <16 x i32> %d, %c\n%s = select <16 x i1> %i, <16 x i32> %a, <16 x i32> %b\n%t = add <16 x i32> %s, %a\n%r = trunc <16 x i32> %t to <16 x i8>",
            static (a, b, c, d) => a + (d < c ? a : b));
    }

    /// <summary>One number in all elements, of which nothing is known, and elements in another order.</summary>
    [Fact]
    public void NumbersThatAreNotOfAVectorAndOtherOrders()
    {
        const string Broadcast = "%o = insertelement <16 x i32> poison, i32 %n, i64 0\n%m = shufflevector <16 x i32> %o, <16 x i32> poison, <16 x i32> zeroinitializer\n";
        IsNarrow(
            $"{Broadcast}%x = mul <16 x i32> %a, %m\n%y = add <16 x i32> %x, %m\n%z = lshr <16 x i32> %y, {Splat(6)}\n%r = trunc <16 x i32> %z to <16 x i8>",
            static (a, _, _, _) => ((a * 1234567) + 1234567) >> 6);
        IsNotNarrow(
            $"{Broadcast}%x = call <16 x i32> @llvm.smax.v16i32(<16 x i32> %a, <16 x i32> %m)\n%y = add <16 x i32> %x, %b\n%r = trunc <16 x i32> %y to <16 x i8>",
            static (_, b, _, _) => 1234567 + b);
        string order = $"<16 x i32> <{string.Join(", ", Enumerable.Range(0, 16).Select(static i => $"i32 {i ^ 1}"))}>";
        IsNarrow(
            $"%x = mul <16 x i32> %a, {Splat(300)}\n%y = shufflevector <16 x i32> %x, <16 x i32> poison, {order}\n%w = shufflevector <16 x i32> %y, <16 x i32> poison, {order}\n%z = add <16 x i32> %w, %b\n%r = trunc <16 x i32> %z to <16 x i16>",
            static (a, b, _, _) => (a * 300) + b, bits: 16);
    }

    /// <summary>What something else takes in 32 bits is computed in them, and only once.</summary>
    [Fact]
    public void WhatIsNeededIn32BitsStays()
    {
        const string Sum = "%x = add <16 x i32> %a, %b\n";
        IsNotNarrow(
            $"{Sum}store <16 x i32> %x, ptr %other, align 4\n%y = shl <16 x i32> %x, {Splat(1)}\n%z = lshr <16 x i32> %y, {Splat(4)}\n%r = trunc <16 x i32> %z to <16 x i8>",
            static (a, b, _, _) => (a + b) >> 3);

        // (what was widened may be: from the narrow numbers it is widened for each)
        var calls = Run(
            $"store <16 x i32> %a, ptr %other, align 4\n{Sum}%y = shl <16 x i32> %x, {Splat(1)}\n%z = lshr <16 x i32> %y, {Splat(4)}\n%r = trunc <16 x i32> %z to <16 x i8>",
            static (a, b, _, _) => (a + b) >> 3);
        Assert.DoesNotContain(calls, static call => call.Name is "op_Addition" or "ShiftLeft" or "ShiftRightLogical" && IsWide(call));
    }

    /// <summary>Expressions put together by chance, of all that is looked through: the results are those of 32 bits.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void AnyExpression(int seed)
    {
        var random = new Random(seed);
        for (int each = 0; each < 60; each++)
        {
            var code = new StringBuilder();
            var values = new List<(string Name, Func<int, int, int, int, int> Of)>
            {
                ("%a", static (a, _, _, _) => a), ("%b", static (_, b, _, _) => b), ("%c", static (_, _, c, _) => c), ("%d", static (_, _, _, d) => d),
            };
            for (int step = 0; step < 7; step++)
            {
                var (left, x) = values[random.Next(2) == 0 ? values.Count - 1 : random.Next(values.Count)];
                var (right, y) = values[random.Next(values.Count)];
                if (random.Next(3) == 0)
                {
                    int number = random.Next(3) switch { 0 => random.Next(-300, 300), 1 => random.Next(256), _ => random.Next(-40000, 70000) };
                    (right, y) = (Splat(number), (_, _, _, _) => number);
                }

                int by = random.Next(1, 12);
                string name = $"%v{step}", type = "<16 x i32>";
                string Intrinsic(string operation) => $"call {type} @llvm.{operation}.v16i32({type} {left}, {type} {right})";
                (string text, Func<int, int, int> of) = random.Next(15) switch
                {
                    0 or 1 => ($"add {type} {left}, {right}", (Func<int, int, int>)(static (p, q) => p + q)),
                    2 or 3 => ($"sub {type} {left}, {right}", static (p, q) => p - q),
                    4 => ($"mul {type} {left}, {right}", static (p, q) => p * q),
                    5 => ($"shl {type} {left}, {Splat(by)}", (p, _) => p << by),
                    6 => ($"lshr {type} {left}, {Splat(by)}", (p, _) => p >>> by),
                    7 => ($"ashr {type} {left}, {Splat(by)}", (p, _) => p >> by),
                    8 => ($"and {type} {left}, {right}", static (p, q) => p & q),
                    9 => ($"xor {type} {left}, {right}", static (p, q) => p ^ q),
                    10 => (Intrinsic("smin"), int.Min),
                    11 => (Intrinsic("smax"), int.Max),
                    12 => (Intrinsic("umin"), static (p, q) => (int)uint.Min((uint)p, (uint)q)),
                    13 => ($"call {type} @llvm.abs.v16i32({type} {left}, i1 false)", static (p, _) => p < 0 ? unchecked(-p) : p),
                    _ => (Intrinsic("usub.sat"), static (p, q) => (uint)p < (uint)q ? 0 : p - q),
                };
                code.Append(name).Append(" = ").Append(text).Append('\n');
                values.Add((name, (a, b, c, d) => of(x(a, b, c, d), y(a, b, c, d))));
            }

            int bits = random.Next(2) == 0 ? 8 : 16;
            code.Append($"%r = trunc <16 x i32> {values[^1].Name} to <16 x i{bits}>");
            Run(code.ToString(), values[^1].Of, bits);
        }
    }
}

public class NarrowComputationTestsWith128Bits() : NarrowComputationTests(128);

public class NarrowComputationTestsWith256Bits() : NarrowComputationTests(256);

public class NarrowComputationTestsWith512Bits() : NarrowComputationTests(512);
