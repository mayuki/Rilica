using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Conditions in loops that take a digit out of a number and correct how likely it is (<c>DigitsWithoutJumps</c>): that both ways are computed without a jump, that other
/// conditions stay jumps, and that each gives what the IR says.
/// </summary>
public unsafe class DigitsWithoutJumpsTests
{
    private static readonly int[] s_numbers = [0, 1, 2, 5, 31, 100, 127, 128, 255, 256, 2047, 2048, 32767, 32768, 65535, 65536, int.MaxValue, int.MinValue, int.MinValue + 1, -65536, -32768, -100, -1];

    private static readonly (int[] Left, int[] Right) s_pairs = ([.. s_numbers.SelectMany(static a => s_numbers.Select(_ => a))], [.. s_numbers.SelectMany(static _ => s_numbers)]);

    /// <summary>What comes out of the condition beside the number: on the way where that is less and on the other, of <c>%a</c> and <c>%b</c>.</summary>
    private static readonly (string Code, string Less, string Other, string Type, Func<int, int, bool, long> Value)[] s_values =
    [
        ("", "5", "-9", "i32", static (_, _, isLess) => isLess ? 5 : -9),
        ("", "-7000000000", "9000000000", "i64", static (_, _, isLess) => isLess ? -7000000000 : 9000000000),
        ("%o1 = or i32 %twice, 1", "%twice", "%o1", "i32", static (a, _, isLess) => (a << 1) | (isLess ? 0 : 1)),
        ("%o1 = add i32 %a, %b", "%a", "%o1", "i32", static (a, b, isLess) => isLess ? a : a + b),
        ("%o1 = sub i32 %a, %b", "%a", "%o1", "i32", static (a, b, isLess) => isLess ? a : a - b),
        ("%l1 = add i32 %a, %b", "%l1", "%a", "i32", static (a, b, isLess) => isLess ? a + b : a),
        ("%l1 = sub i32 %a, %b", "%l1", "%a", "i32", static (a, b, isLess) => isLess ? a - b : a),
        ("%o1 = sub i32 %a, %b", "%b", "%o1", "i32", static (a, b, isLess) => isLess ? b : a - b),
        ("%l1 = xor i32 %a, %b\n%o1 = and i32 %a, %b", "%l1", "%o1", "i32", static (a, b, isLess) => isLess ? a ^ b : a & b),
        ("%l1 = ashr i32 %a, 3\n%l2 = sext i32 %l1 to i64\n%o1 = zext i32 %b to i64", "%l2", "%o1", "i64", static (a, b, isLess) => isLess ? a >> 3 : (uint)b),
        ("%l1 = trunc i32 %b to i8", "%l1", "%byte", "i8", static (a, b, isLess) => (sbyte)(isLess ? b : a)),
        ("", "%b", "%b", "i32", static (_, b, _) => b),
        Estimate("ashr", 5, 2048), Estimate("lshr", 5, 2048), Estimate("lshr", 4, 2048), Estimate("ashr", 5, 2017), Estimate("lshr", 5, 2017), Estimate("ashr", 11, 65535), Estimate("lshr", 11, 65535),
        Estimate("ashr", 1, 0), Estimate("lshr", 1, 0), Estimate("ashr", 7, -5), Estimate("lshr", 7, -5),
    ];

    /// <summary>How likely a digit is: a number that goes a part of the way to one end, or to the other.</summary>
    private static (string Code, string Less, string Other, string Type, Func<int, int, bool, long> Value) Estimate(string shift, int by, int end) =>
        ($"%l1 = sub i32 {end}, %wide\n%l2 = {shift} i32 %l1, {by}\n%l3 = trunc i32 %l2 to i16\n%l4 = add i16 %half, %l3\n%o1 = lshr i16 %half, {by}\n%o2 = sub i16 %half, %o1",
            "%l4", "%o2", "i16", (a, _, isLess) => (short)(isLess ? (ushort)a + ((end - (ushort)a) >> by) : (ushort)a - ((ushort)a >> by)));

    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "digits.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>
    /// A function that goes over pairs of numbers, and for each takes the bound from the number where that is not less, and has another value
    /// come out of the same condition. Both are written to a third array, with how likely the outcome is.
    /// </summary>
    /// <param name="weights">How often the two ways are taken.</param>
    /// <param name="step">What goes up and down with the outcome: <c>(number >> step)</c> of it, or as much of what is left to 2048.</param>
    private static string Loop(string predicate, int bits, (string Code, string Less, string Other, string Type) value, bool isLoop = true, string? taken = null, string more = "", string? weights = null, string step = "5")
    {
        // (a > b is b < a: the number that is taken from is the lesser one)
        var (number, bound) = predicate is "ugt" or "sgt" or "ule" or "sle" ? ("%r", "%l") : ("%l", "%r");
        var (then, otherwise) = predicate is "uge" or "sge" or "ule" or "sle" ? ("other", "less") : ("less", "other");
        string ofWay(char way) => string.Join('\n', value.Code.Split('\n').Where(line => line.StartsWith($"%{way}")));
        string narrow(string from, string to) => bits == 32 ? $"%{to} = add i32 %{from}, 0" : bits < 32 ? $"%{to} = trunc i32 %{from} to i{bits}" : $"%{to} = sext i32 %{from} to i64";
        return $$"""
            declare void @llvm.assume(i1)
            define void @run(ptr %as, ptr %bs, ptr %to, i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ]{{(isLoop ? ", [ %j, %end ]" : "")}}
              %pa = getelementptr i32, ptr %as, i64 %i
              %pb = getelementptr i32, ptr %bs, i64 %i
              %pv = getelementptr i64, ptr %to, i64 %i
              %a = load i32, ptr %pa
              %b = load i32, ptr %pb
              %twice = shl i32 %a, 1
              %half = trunc i32 %a to i16
              %wide = zext i16 %half to i32
              %byte = trunc i32 %a to i8
              {{narrow("a", "l")}}
              {{narrow("b", "r")}}
              %c = icmp {{predicate}} i{{bits}} %l, %r
              br i1 %c, label %{{then}}, label %{{otherwise}}{{(weights is null ? "" : ", !prof !0")}}
            less:
              {{ofWay('l')}}
              %up = sub i32 2048, %wide
              %part = lshr i32 %up, {{step}}
              %much = trunc i32 %part to i16
              %more = add i16 %half, %much
              br label %end
            other:
              %rest = {{taken ?? $"sub i{bits} {number}, {bound}"}}
              {{more}}
              {{ofWay('o')}}
              %down = lshr i16 %half, 5
              %fewer = sub i16 %half, %down
              br label %end
            end:
              %x = phi i{{bits}} [ {{number}}, %less ], [ %rest, %other ]
              %y = phi {{value.Type}} [ {{value.Less}}, %less ], [ {{value.Other}}, %other ]
              %p = phi i16 [ %more, %less ], [ %fewer, %other ]
              %xl = {{(bits == 64 ? "add i64 %x, 0" : $"zext i{bits} %x to i64")}}
              %yl = {{(value.Type == "i64" ? "add i64 %y, 0" : $"sext {value.Type} %y to i64")}}
              %m = mul i64 %xl, 1000003
              %s = add i64 %m, %yl
              %pl = zext i16 %p to i64
              %ph = mul i64 %pl, 1000000007
              %v = add i64 %s, %ph
              store i64 %v, ptr %pv
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br {{(isLoop ? "i1 %again, label %loop, " : "")}}label %done
            done:
              ret void
            }
            {{(weights is null ? "" : $"!0 = !{{!\"branch_weights\", {weights}}}")}}
            """;
    }

    private static long[] Run(CompiledProgram program, int[] left, int[] right)
    {
        var result = new long[left.Length];
        fixed (int* a = left, b = right)
        fixed (long* to = result)
        {
            program.Call("run", (nint)a, (nint)b, (nint)to, (long)left.Length);
        }

        return result;
    }

    /// <summary>How many jumps a function has beside the one of its loop.</summary>
    private static int Jumps(CompiledProgram program, string function = "run") => MethodCode.Of(program, function).Count(static code => code.FlowControl is FlowControl.Cond_Branch) - 1;

    private static bool IsLess(string predicate, int left, int right, int bits)
    {
        var (a, b) = bits switch { 8 => ((sbyte)left, (sbyte)right), 16 => ((short)left, (short)right), _ => (left, right) };
        var (ua, ub) = bits switch { 8 => ((byte)left, (byte)right), 16 => ((ushort)left, (ushort)right), _ => ((uint)left, (uint)right) };
        return predicate switch { "ult" or "uge" => ua < ub, "ugt" or "ule" => ub < ua, "slt" or "sge" => a < b, _ => b < a };
    }

    public static TheoryData<string, int> Conditions =>
        [.. ((string[])["ult", "ule", "ugt", "uge", "slt", "sle", "sgt", "sge"]).SelectMany(static predicate => ((int[])[8, 16, 32]).Select(bits => new TheoryDataRow<string, int>(predicate, bits)))];

    [Theory]
    [MemberData(nameof(Conditions))]
    public void BothWaysAreComputed(string predicate, int bits)
    {
        var (left, right) = s_pairs;
        uint mask = bits == 32 ? uint.MaxValue : (1u << bits) - 1;
        foreach (var (code, less, other, type, value) in s_values)
        {
            using var program = Build(Loop(predicate, bits, (code, less, other, type)));
            Assert.Equal(0, Jumps(program));

            // (one shift makes the mask, and one what the likelihood goes up or down by)
            Assert.True(code != "" || type != "i32" || bits != 32 || MethodCode.Of(program, "run").Count(static each => each == OpCodes.Shr || each == OpCodes.Shr_Un) == 2);
            Assert.Equal(
                left.Zip(right, (a, b) =>
                {
                    var (number, bound) = predicate is "ugt" or "sgt" or "ule" or "sle" ? (b, a) : (a, b);
                    bool isLess = IsLess(predicate, a, b, bits);
                    int odds = (ushort)a;
                    return unchecked((((uint)(isLess ? number : number - bound) & mask) * 1000003L) + value(a, b, isLess) +
                        ((ushort)(isLess ? odds + ((2048 - odds) >> 5) : odds - (odds >> 5)) * 1000000007L));
                }),
                Run(program, left, right));
        }
    }

    [Fact]
    public void OtherConditionsStayJumps()
    {
        var bit = ("", "0", "1", "i32");
        Assert.Equal(0, Jumps(Loop("ult", 32, bit)));

        // Whether two numbers are the same, numbers whose difference does not fit in 64 bits, and a number that something else is taken from
        Assert.Equal(1, Jumps(Loop("eq", 32, bit)));
        Assert.Equal(1, Jumps(Loop("ult", 64, bit)));
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, taken: "sub i32 %l, %twice")));
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, taken: "sub i32 %r, %l")));
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, taken: "add i32 %l, %r")));

        // What may not be computed where it is not asked for, or takes long
        Assert.Equal(1, Jumps(Loop("ult", 32, ("%o1 = udiv i32 %a, %b", "0", "%o1", "i32"))));
        Assert.Equal(1, Jumps(Loop("ult", 32, ("%o1 = load i32, ptr %as", "0", "%o1", "i32"))));
        Assert.Equal(1, Jumps(Loop("ult", 32, ("%o1 = mul i32 %a, %b", "0", "%o1", "i32"))));
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, more: "store i32 1, ptr %to")));
        Assert.Equal(1, Jumps(Loop("ult", 32, (string.Concat(Enumerable.Range(1, 14).Select(static i => $"%o{i} = xor i32 {(i == 1 ? "%a" : $"%o{i - 1}")}, %b\n")), "0", "%o14", "i32"))));

        // A number that starts again (`if (at >= size) at -= size`), and what one way is taken for nearly always
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, step: "4")));
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, weights: "i32 2000, i32 1")));
        Assert.Equal(1, Jumps(Loop("uge", 32, bit, weights: "i32 1, i32 8")));
        Assert.Equal(0, Jumps(Loop("ult", 32, bit, weights: "i32 7, i32 1")));

        // Outside of loops, where the JIT has an instruction for it, and with the program's memory in one array
        Assert.Equal(1, Jumps(Loop("ult", 32, bit, isLoop: false)) + 1);
        Assert.Equal(1, Jumps(Loop("ult", 32, bit), AddressModel.Isolated));

        static int Jumps(string function, AddressModel model = AddressModel.Host)
        {
            using var program = Build(function, model);
            return DigitsWithoutJumpsTests.Jumps(program);
        }
    }

    /// <summary>A decoder like LZMA's, where one digit follows the other: the jumps that stay are those of its loops and of reading on.</summary>
    [Fact]
    public void ADecoderGivesWhatItGivesWithJumps()
    {
        const string Decoder = """
            typedef unsigned int u32;
            __attribute__((optnone, noinline)) u32 opaque(u32 x) { return x; }
            #define BIT(p, zero, one) \
                if (range < (1u << 24)) { range <<= 8; code = (code << 8) | in[at++ & 4095]; } \
                bound = (range >> 11) * (p); \
                if (code < bound) { range = bound; (p) += (2048 - (p)) >> 5; zero; } else { range -= bound; code -= TAKEN; (p) -= (p) >> 5; one; }
            u32 decode(const unsigned char *in, unsigned short *odds, unsigned char *to, u32 count)
            {
                u32 range = 0xffffffff, code = 0, bound, at = 0;
                for (int i = 0; i < 4; i++) code = (code << 8) | in[at++];
                for (u32 i = 0; i < count; i++)
                {
                    u32 symbol = 1, distance = 0;
                    do { BIT(odds[symbol], symbol <<= 1, symbol = (symbol << 1) | 1) } while (symbol < 256);
                    for (u32 bit = 0; bit < 4; bit++) { BIT(odds[256 + bit], , distance += 1u << bit) }
                    to[i] = (unsigned char)(symbol + 7 * distance);
                }
                return code ^ range ^ at;
            }
            """;
        var input = new byte[4096];
        new Random(5).NextBytes(input);

        // (what a call gives is not known to be the bound, and is not computed where it is not asked for)
        var (jumps, end, bytes, odds) = Decode("bound");
        var (more, sameEnd, sameBytes, sameOdds) = Decode("opaque(bound)");
        Assert.Equal(2, more - jumps);
        Assert.Equal(sameEnd, end);
        Assert.Equal(sameBytes, bytes);
        Assert.Equal(sameOdds, odds);
        Assert.True(bytes.Distinct().Count() > 100);

        (int Jumps, object? End, byte[] Bytes, ushort[] Odds) Decode(string taken)
        {
            using var program = CompiledProgram.Build(Decoder, new CompiledProgram.Options
            {
                ClangOptions = ["-O2", "-fno-unroll-loops", $"-DTAKEN={taken}"],
                Triple = Clang.TripleAArch64,
                Link = static options => options.AddressModel = AddressModel.Host,
                Initialize = false,
            });
            var (to, odds) = (new byte[3000], new ushort[260]);
            Array.Fill(odds, (ushort)1024);
            fixed (byte* from = input, first = to)
            fixed (ushort* p = odds)
            {
                return (Jumps(program, "decode"), program.Call("decode", (nint)from, (nint)p, (nint)first, to.Length), to, odds);
            }
        }
    }
}
