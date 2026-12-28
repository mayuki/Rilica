using System.Globalization;
using System.Numerics;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// What no processor does with all elements of a vector at once (a division, a sum in the order of the elements), and what the
/// runtime has no method for: that it is computed in place, of a number of elements that a vector has and of others.
/// </summary>
public abstract unsafe class VectorByElementsTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>The helpers that take each element in turn, which are there for assemblies that were compiled before.</summary>
    private static readonly string[] s_loops = ["VectorBinary", "VectorUnary", "VectorReduce", "VectorReduceFloat", "VectorInt64ToSingle", "BitReverse"];

    private static readonly double[] s_reals =
    [
        1.5, -2.25, 3e7, 1e-7, -0.0, 0.0, 0.5, -0.5, 1.5, 2.5, -2.5, 16777217, 0.49999997, 0.49999999999999994, -0.49999997, 4194304.5, 8388609, -8388607.5,
        4503599627370497.5, 1e30, -1e30, 123.456, -7.75, 3.1415926, 0.1, 0.2, 0.3, 1e20, -1e20, 7, 11, 13,
    ];

    /// <summary>Compiles a function <c>run</c> of the addresses of two vectors that it reads (<c>%a</c>, <c>%b</c>) and of what it stores (<c>%r</c>).</summary>
    private CompiledProgram Build(string from, string to, string code, string declarations = "") => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $$"""
                    {{Header}}{{declarations}}
                    define void @run(ptr %first, ptr %second, ptr %to) {
                      %a = load {{from}}, ptr %first, align 1
                      %b = load {{from}}, ptr %second, align 1
                      {{code}}
                      store {{to}} %r, ptr %to, align 1
                      ret void
                    }
                    """),
                "elements.ll"),
        ],
        new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });

    /// <summary>Runs it, and looks that nothing after the end is written and none of the loops is called.</summary>
    private static TTo[] Run<TFrom, TTo>(CompiledProgram program, TFrom[] first, TFrom[] second, int count) where TFrom : unmanaged where TTo : unmanaged
    {
        var made = new TTo[count + 1];
        fixed (TFrom* a = first, b = second)
        fixed (TTo* r = made)
        {
            program.Call("run", (nint)a, (nint)b, (nint)r);
        }

        Assert.Equal(default, made[count]);
        string[] calls = MethodCode.CallsOf(program, "run");
        Assert.DoesNotContain(calls, static name => Array.IndexOf(s_loops, name) >= 0);
        return made[..count];
    }

    private static string TypeOf<T>() where T : unmanaged =>
        typeof(T) == typeof(float) ? "float" : typeof(T) == typeof(double) ? "double" : $"i{8 * sizeof(T)}";

    private static string SuffixOf<T>(int count) where T : unmanaged =>
        $"v{count}{(typeof(T) == typeof(float) || typeof(T) == typeof(double) ? "f" : "i")}{8 * sizeof(T)}";

    private static T[] Reals<T>(int count, int start = 0) where T : unmanaged, IFloatingPointIeee754<T> =>
        [.. Enumerable.Range(start, count).Select(static i => T.CreateTruncating(s_reals[i % s_reals.Length]))];

    /// <summary>Numbers of an integer's type at both ends of it and between.</summary>
    private static T[] Integers<T>(int count, int seed) where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T> =>
        [.. Enumerable.Range(seed, count).Select(static i => (i % 7) switch
        {
            0 => T.MaxValue,
            1 => T.MinValue,
            2 => T.CreateTruncating(i),
            3 => T.CreateTruncating(-i),
            _ => T.CreateTruncating((ulong)i * 0x9E3779B97F4A7C15),
        })];

    // ---- Divisions ----

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(25)]
    [InlineData(64)]
    public void ADivisionByOtherNumbersIsOneOfEachElement(int count)
    {
        Divides<sbyte, byte>();
        Divides<short, ushort>();
        Divides<int, uint>();
        Divides<long, ulong>();

        void Divides<TSigned, TUnsigned>()
            where TSigned : unmanaged, IBinaryInteger<TSigned>, IMinMaxValue<TSigned>
            where TUnsigned : unmanaged, IBinaryInteger<TUnsigned>, IMinMaxValue<TUnsigned>
        {
            Divide<TSigned>("sdiv", static (a, b) => a / b);
            Divide<TSigned>("srem", static (a, b) => a % b);
            Divide<TUnsigned>("udiv", static (a, b) => a / b);
            Divide<TUnsigned>("urem", static (a, b) => a % b);
        }

        void Divide<T>(string op, Func<T, T, T> expected) where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
        {
            // (nothing is divided by zero, and the least number not by -1)
            var first = Integers<T>(count, 3);
            T[] second = [.. Integers<T>(count, 11).Select(static each => T.IsZero(each) || each == T.Zero - T.One ? T.CreateTruncating(3) : each)];
            string type = $"<{count} x {TypeOf<T>()}>";
            using var program = Build(type, type, $"%r = {op} {type} %a, %b");
            Assert.Equal(first.Zip(second, expected), Run<T, T>(program, first, second, count));
        }
    }

    /// <summary>An odd number of bytes, which are not divided as numbers of 16 bits, and each by its own constant.</summary>
    [Theory]
    [InlineData(9, true)]
    [InlineData(25, true)]
    [InlineData(8, false)]
    [InlineData(32, false)]
    public void ADivisionByConstantsIsOneOfEachElement(int count, bool isSame)
    {
        var first = Integers<sbyte>(count, 5);
        sbyte[] by = [.. Enumerable.Range(0, count).Select(i => (sbyte)(isSame ? 7 : i - 20 is var number and not (0 or -1) ? number : 9))];
        string type = $"<{count} x i8>", constants = $"<{string.Join(", ", by.Select(static each => $"i8 {each}"))}>";
        using var program = Build(type, type, $"%q = sdiv {type} %a, {constants}\n%m = srem {type} %a, {constants}\n%r = xor {type} %q, %m");
        Assert.Equal(first.Zip(by, static (a, b) => (sbyte)((a / b) ^ (a % b))), Run<sbyte, sbyte>(program, first, first, count));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(16)]
    public void ARemainderOfFloatingPointIsOneOfEachElement(int count)
    {
        Of<float>();
        Of<double>();

        void Of<T>() where T : unmanaged, IFloatingPointIeee754<T>
        {
            T[] first = Reals<T>(count), second = [.. Reals<T>(count, 9).Select(static each => T.IsZero(each) ? T.One : each)];
            string type = $"<{count} x {TypeOf<T>()}>";
            using var program = Build(type, type, $"%r = frem {type} %a, %b");
            Assert.Equal(first.Zip(second, static (a, b) => a % b), Run<T, T>(program, first, second, count));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(16)]
    public void AnIntegerOf64BitsIsRoundedToAFloatOnce(int count)
    {
        // (the first is a tie of two floats as a double, and is more than that)
        long[] numbers = [.. Enumerable.Range(0, count).Select(static i => (i % 4) switch
        {
            0 => (1L << 60) + (1L << 36) + 1,
            1 => -((1L << 60) + (1L << 36) + 1),
            2 => long.MaxValue - i,
            _ => -i,
        })];
        foreach (bool isSigned in (bool[])[true, false])
        {
            using var program = Build($"<{count} x i64>", $"<{count} x float>", $"%r = {(isSigned ? "sitofp" : "uitofp")} <{count} x i64> %a to <{count} x float>");
            Assert.Equal(numbers.Select(each => isSigned ? each : (float)(ulong)each), Run<long, float>(program, numbers, numbers, count));
        }
    }

    // ---- All elements as one ----

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(20)]
    public void ASumOfNumbersThatAreRoundedIsInTheirOrder(int count)
    {
        Of<float>();
        Of<double>();

        void Of<T>() where T : unmanaged, IFloatingPointIeee754<T>
        {
            var numbers = Reals<T>(count);
            foreach (var (operation, start, from) in ((string, string, double)[])
                [("fadd", "-0.0", -0.0), ("fadd", "0.0", 0.0), ("fadd", "2.5", 2.5), ("fmul", "1.0", 1), ("fmul", "-0.5", -0.5)])
            {
                string type = TypeOf<T>(), all = $"<{count} x {type}>", name = $"@llvm.vector.reduce.{operation}.{SuffixOf<T>(count)}";
                using var program = Build(all, type, $"%r = call {type} {name}({type} {start}, {all} %a)", $"declare {type} {name}({type}, {all})\n");
                var expected = numbers.Aggregate(T.CreateTruncating(from), (sum, each) => operation == "fadd" ? sum + each : sum * each);
                Assert.Equal(expected, Assert.Single(Run<T, T>(program, numbers, numbers, 1)));

                // From a zero that is not negative a sum of negative zeros is none
                if (operation == "fadd" && from == 0)
                {
                    T[] zeros = [.. Enumerable.Repeat(T.NegativeZero, count)];
                    Assert.Equal(double.IsNegative(from), T.IsNegative(Assert.Single(Run<T, T>(program, zeros, zeros, 1))));
                }
            }

            // And from a number that is known when it runs
            {
                string type = TypeOf<T>(), all = $"<{count} x {type}>", name = $"@llvm.vector.reduce.fadd.{SuffixOf<T>(count)}";
                using var program = Build(
                    all, type, $"%s = extractelement {all} %b, i32 1\n%r = call {type} {name}({type} %s, {all} %a)", $"declare {type} {name}({type}, {all})\n");
                Assert.Equal(numbers.Aggregate(T.CreateTruncating(s_reals[1]), static (sum, each) => sum + each), Assert.Single(Run<T, T>(program, numbers, numbers, 1)));
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(20)]
    public void TheGreatestAndTheLeastPassOverWhatIsNoNumber(int count)
    {
        Of<float>();
        Of<double>();

        void Of<T>() where T : unmanaged, IFloatingPointIeee754<T>
        {
            string type = TypeOf<T>(), all = $"<{count} x {type}>";
            foreach (string operation in (string[])["fmax", "fmin", "fmaximum", "fminimum"])
            {
                string name = $"@llvm.vector.reduce.{operation}.{SuffixOf<T>(count)}";
                using var program = Build(all, type, $"%r = call {type} {name}({all} %a)", $"declare {type} {name}({all})\n");
                for (int place = 0; place <= count; place++)
                {
                    var numbers = Reals<T>(count, place);
                    if (place < count)
                    {
                        numbers[place] = T.NaN;
                    }

                    var expected = numbers.Aggregate(operation switch
                    {
                        "fmax" => T.MaxNumber,
                        "fmin" => T.MinNumber,
                        "fmaximum" => T.Max,
                        _ => (Func<T, T, T>)T.Min,
                    });
                    Assert.Equal(expected, Assert.Single(Run<T, T>(program, numbers, numbers, 1)));
                }
            }
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(20)]
    [InlineData(35)]
    public void IntegersThatFillNoVectorAreOneByOperationsOfThem(int count)
    {
        Of<sbyte, byte>();
        Of<short, ushort>();
        Of<int, uint>();
        Of<long, ulong>();

        void Of<TSigned, TUnsigned>()
            where TSigned : unmanaged, IBinaryInteger<TSigned>, IMinMaxValue<TSigned>
            where TUnsigned : unmanaged, IBinaryInteger<TUnsigned>, IMinMaxValue<TUnsigned>
        {
            Reduce<TUnsigned>("add", static (a, b) => a + b);
            Reduce<TUnsigned>("mul", static (a, b) => a * b);
            Reduce<TUnsigned>("and", static (a, b) => a & b);
            Reduce<TUnsigned>("or", static (a, b) => a | b);
            Reduce<TUnsigned>("xor", static (a, b) => a ^ b);
            Reduce<TUnsigned>("umax", TUnsigned.Max);
            Reduce<TUnsigned>("umin", TUnsigned.Min);
            Reduce<TSigned>("smax", TSigned.Max);
            Reduce<TSigned>("smin", TSigned.Min);
        }

        void Reduce<T>(string operation, Func<T, T, T> expected) where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
        {
            string type = TypeOf<T>(), all = $"<{count} x {type}>", name = $"@llvm.vector.reduce.{operation}.{SuffixOf<T>(count)}";
            using var program = Build(all, type, $"%r = call {type} {name}({all} %a)", $"declare {type} {name}({all})\n");
            for (int seed = 2; seed < 9; seed += 3)
            {
                var numbers = Integers<T>(count, seed);
                Assert.Equal(numbers.Aggregate(expected), Assert.Single(Run<T, T>(program, numbers, numbers, 1)));
            }
        }
    }

    // ---- Of one vector ----

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(32)]
    public void ANumberBetweenTwoIntegersIsRoundedAwayFromZero(int count)
    {
        Of<float>();
        Of<double>();

        void Of<T>() where T : unmanaged, IFloatingPointIeee754<T>
        {
            string all = $"<{count} x {TypeOf<T>()}>", name = $"@llvm.round.{SuffixOf<T>(count)}";
            using var program = Build(all, all, $"%r = call {all} {name}({all} %a)", $"declare {all} {name}({all})\n");
            for (int start = 0; start < s_reals.Length; start += count)
            {
                var numbers = Reals<T>(count, start);
                var made = Run<T, T>(program, numbers, numbers, count);
                Assert.Equal(numbers.Select(static each => T.Round(each, MidpointRounding.AwayFromZero)), made);
                Assert.Equal(numbers.Select(T.IsNegative), made.Select(T.IsNegative));
            }

            T[] others = [.. Enumerable.Range(0, count).Select(static i => (i % 3) switch { 0 => T.NaN, 1 => T.PositiveInfinity, _ => T.NegativeInfinity })];
            Assert.Equal(others, Run<T, T>(program, others, others, count));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(64)]
    public void TheBitsOfEachElementAreTurnedRound(int count)
    {
        Of<byte>();
        Of<ushort>();
        Of<uint>();
        Of<ulong>();

        void Of<T>() where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
        {
            string all = $"<{count} x {TypeOf<T>()}>", name = $"@llvm.bitreverse.{SuffixOf<T>(count)}";
            using var program = Build(all, all, $"%r = call {all} {name}({all} %a)", $"declare {all} {name}({all})\n");
            var numbers = Integers<T>(count, 2);
            Assert.Equal(numbers.Select(Turned), Run<T, T>(program, numbers, numbers, count));
        }

        static T Turned<T>(T number) where T : unmanaged, IBinaryInteger<T>
        {
            string digits = ulong.CreateTruncating(number).ToString($"B{8 * sizeof(T)}", CultureInfo.InvariantCulture);
            return T.CreateTruncating(ulong.Parse([.. digits.Reverse()], NumberStyles.BinaryNumber, CultureInfo.InvariantCulture));
        }
    }
}

public class VectorByElementsTestsWith128Bits() : VectorByElementsTests(128);

public class VectorByElementsTestsWith256Bits() : VectorByElementsTests(256);

public class VectorByElementsTestsWith512Bits() : VectorByElementsTests(512);
