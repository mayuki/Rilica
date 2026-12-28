using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Numbers by themselves that stop at the ends of their type (<c>llvm.sadd.sat</c> and the others, <c>llvm.fptosi.sat</c>) and
/// the opposite order of bits: what the code computes in place, without a call.
/// </summary>
public sealed class SaturatingArithmeticTests
{
    /// <summary>Numbers at and beside the ends of every width, cut to the one that is asked.</summary>
    private static readonly long[] s_numbers =
    [
        0, 1, -1, 2, -2, 5, 63, 64, -64, -65, 127, 128, -127, -128, -129, 255, 256, 32767, 32768, -32767, -32768, -32769, 65535, 65536,
        0xFFFFFF, 0x3FFFFFFF, 0x40000000, 0x7FFFFFFF, 0x80000000, -0x80000000L, -0x80000001L, 0xFFFFFFFF, 0x100000000, 0xFFFFFFFFFF, 0x7FFFFFFFFF,
        long.MaxValue, long.MaxValue - 1, long.MinValue, long.MinValue + 1, 0x4000000000000000, -0x4000000000000001, 0x123456789ABCDEF0,
    ];

    private static CompiledProgram Build(string ir) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                    target triple = "aarch64-unknown-linux-musl"

                    {ir}
                    """),
                "saturating.ll"),
        ],
        new CompiledProgram.Options());

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    [InlineData(40)]
    [InlineData(64)]
    public void ASumOrADifferenceStopsAtTheEndsOfItsType(int bits)
    {
        // The result with its sign and without, and one that is an operand of what follows
        string Of(string name, string extension) => $$"""
            declare i{{bits}} @llvm.{{name}}.sat.i{{bits}}(i{{bits}}, i{{bits}})
            define i64 @{{name}}(i64 %x, i64 %y) {
              %a = {{(bits == 64 ? "add i64 %x, 0" : $"trunc i64 %x to i{bits}")}}
              %b = {{(bits == 64 ? "add i64 %y, 0" : $"trunc i64 %y to i{bits}")}}
              %r = call i{{bits}} @llvm.{{name}}.sat.i{{bits}}(i{{bits}} %a, i{{bits}} %b)
              %w = {{(bits == 64 ? "add i64 %r, 0" : $"{extension} i{bits} %r to i64")}}
              ret i64 %w
            }
            define i64 @{{name}}.used(i64 %x, i64 %y) {
              %a = {{(bits == 64 ? "xor i64 %x, 5" : $"trunc i64 %x to i{bits}")}}
              %b = {{(bits == 64 ? "xor i64 %y, 9" : $"trunc i64 %y to i{bits}")}}
              %c = xor i{{bits}} %a, 3
              %r = call i{{bits}} @llvm.{{name}}.sat.i{{bits}}(i{{bits}} %a, i{{bits}} %b)
              %s = call i{{bits}} @llvm.{{name}}.sat.i{{bits}}(i{{bits}} %c, i{{bits}} %r)
              %d = sub i{{bits}} %c, %s
              %w = {{(bits == 64 ? "add i64 %d, 0" : $"{extension} i{bits} %d to i64")}}
              ret i64 %w
            }

            """;

        using var program = Build(Of("sadd", "sext") + Of("ssub", "sext") + Of("uadd", "zext") + Of("usub", "zext"));
        long mask = bits == 64 ? 0 : 1;
        foreach (string name in (string[])["sadd", "ssub", "uadd", "usub"])
        {
            bool isSigned = name[0] == 's', isSum = name.EndsWith("add", StringComparison.Ordinal);
            Assert.Empty(MethodCode.CallsOf(program, name));
            foreach (long x in s_numbers)
            {
                foreach (long y in s_numbers)
                {
                    Int128 a = Cut(x, isSigned), b = Cut(y, isSigned);
                    Assert.True(
                        (long)Limited(a, b) == program.Call<long>(name, x, y), $"{name} of {a} and {b}: {program.Call<long>(name, x, y)} and not {Limited(a, b)}");

                    (a, b) = mask == 0 ? (Cut(x ^ 5, isSigned), Cut(y ^ 9, isSigned)) : (a, b);
                    var c = Cut((long)a ^ 3, isSigned);
                    Assert.Equal((long)Cut((long)(c - Limited(c, Limited(a, b))), isSigned), program.Call<long>(name + ".used", x, y));
                }
            }

            Int128 Limited(Int128 a, Int128 b)
            {
                Int128 most = (Int128.One << (isSigned ? bits - 1 : bits)) - 1;
                return Int128.Clamp(isSum ? a + b : a - b, isSigned ? -most - 1 : 0, most);
            }
        }

        Int128 Cut(long number, bool isSigned) =>
            isSigned ? number << (64 - bits) >> (64 - bits) : (ulong)number << (64 - bits) >> (64 - bits);
    }

    [Fact]
    public void ANumberIsCutToAnIntegerInOneStep()
    {
        string Of(string from, int bits, bool isSigned) => $$"""
            declare i{{bits}} @llvm.fpto{{(isSigned ? "s" : "u")}}i.sat.i{{bits}}.{{(from == "float" ? "f32" : "f64")}}({{from}})
            define i{{bits}} @{{Name(from, bits, isSigned)}}({{from}} %x) {
              %r = call i{{bits}} @llvm.fpto{{(isSigned ? "s" : "u")}}i.sat.i{{bits}}.{{(from == "float" ? "f32" : "f64")}}({{from}} %x)
              ret i{{bits}} %r
            }

            """;

        (string From, int Bits, bool IsSigned)[] all =
            [.. from type in (string[])["float", "double"] from bits in (int[])[32, 64] from isSigned in (bool[])[true, false] select (type, bits, isSigned)];
        using var program = Build(string.Concat(all.Select(each => Of(each.From, each.Bits, each.IsSigned))));
        foreach (var (from, bits, isSigned) in all)
        {
            string name = Name(from, bits, isSigned);
            Assert.Empty(MethodCode.CallsOf(program, name));
            foreach (double number in (double[])
                [
                    0, -0.0, 0.99, -0.99, -1, 1.5, -7.9, 2147483520, 2147483648, -2147483648, -2147483904, 4294967040, 4294967296, 9223371487098961920,
                    9223372036854775808.0, -9223372036854775808.0, -9223373136366403584.0, 18446742974197923840, 18446744073709551616.0, 1e30, -1e30,
                    double.PositiveInfinity, double.NegativeInfinity, double.NaN,
                ])
            {
                Int128 least = isSigned ? -(Int128.One << (bits - 1)) : 0, most = (Int128.One << (isSigned ? bits - 1 : bits)) - 1;
                var expected = double.IsNaN(number) ? 0 : number <= (double)least ? least : number >= (double)most ? most : (Int128)number;
                object argument = from == "float" ? (object)(float)number : number;
                Assert.Equal((long)(bits == 32 ? (int)expected : (long)expected), bits == 32 ? program.Call<int>(name, argument) : program.Call<long>(name, argument));
            }
        }

        static string Name(string from, int bits, bool isSigned) => $"{from}{(isSigned ? "s" : "u")}{bits}";
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    [InlineData(40)]
    [InlineData(64)]
    public void TheBitsOfANumberAreTurnedRound(int bits)
    {
        using var program = Build(
            $$"""
            declare i{{bits}} @llvm.bitreverse.i{{bits}}(i{{bits}})
            define i64 @run(i64 %x) {
              %a = {{(bits == 64 ? "add i64 %x, 0" : $"trunc i64 %x to i{bits}")}}
              %r = call i{{bits}} @llvm.bitreverse.i{{bits}}(i{{bits}} %a)
              %w = {{(bits == 64 ? "add i64 %r, 0" : $"zext i{bits} %r to i64")}}
              ret i64 %w
            }
            """);
        foreach (long number in s_numbers)
        {
            ulong expected = 0;
            for (int i = 0; i < bits; i++)
            {
                expected |= (((ulong)number >> i) & 1) << (bits - 1 - i);
            }

            Assert.Equal((long)expected, program.Call<long>("run", number));
        }
    }
}
