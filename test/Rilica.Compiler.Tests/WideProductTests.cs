using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The parts of a product of 128 bits that has factors of 64 are computed without a number of 128 bits: a processor has an
/// instruction for its upper half, and the lower one is a product of 64 bits.
/// </summary>
public class WideProductTests
{
    private static CompiledProgram Build(string body) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define i64 @run(i64 %a, i64 %b) {
              {{body.ReplaceLineEndings("\n  ")}}
              ret i64 %r
            }
            """), "product.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    private static readonly long[] s_numbers =
        [0, 1, 2, 3, -1, -2, 0x1234_5678, 0xFFFF_FFFF, 0x1_0000_0000, long.MaxValue, long.MinValue, long.MinValue + 1, 0x0123_4567_89AB_CDEF, -0x7EDC_BA98_7654_3211];

    private static UInt128 Unsigned(long value) => (ulong)value;

    private static UInt128 Signed(long value) => (UInt128)(Int128)value;

    /// <summary>What is computed of two numbers, whether numbers of 128 bits are left, and what comes out.</summary>
    public static TheoryData<string, bool, Func<long, long, long>> Products => new()
    {
        // The upper half, and both
        { Upper("zext", "zext"), false, static (a, b) => (long)((Unsigned(a) * Unsigned(b)) >> 64) },
        { Upper("sext", "sext"), false, static (a, b) => (long)((Signed(a) * Signed(b)) >> 64) },
        {
            Upper("zext", "zext", "%u") + "\n%l = trunc i128 %p to i64\n%r = xor i64 %u, %l", false,
            static (a, b) => (long)((Unsigned(a) * Unsigned(b)) >> 64) ^ (a * b)
        },
        {
            Upper("sext", "sext", "%u", shift: "ashr") + "\n%l = trunc i128 %p to i64\n%r = xor i64 %u, %l", false,
            static (a, b) => (long)((Signed(a) * Signed(b)) >> 64) ^ (a * b)
        },

        // Other places than the middle: of the upper half only, and of both
        { Upper("zext", "zext", by: 67), false, static (a, b) => (long)((Unsigned(a) * Unsigned(b)) >> 67) },
        { Upper("sext", "sext", by: 67, shift: "ashr"), false, static (a, b) => (long)((Int128)(Signed(a) * Signed(b)) >> 67) },
        { Upper("sext", "sext", by: 67), false, static (a, b) => (long)((Signed(a) * Signed(b)) >> 67) },
        { Upper("zext", "zext", by: 51), false, static (a, b) => (long)((Unsigned(a) * Unsigned(b)) >> 51) },
        { Upper("sext", "sext", by: 1, shift: "ashr"), false, static (a, b) => (long)((Int128)(Signed(a) * Signed(b)) >> 1) },

        // Less than 64 bits of it, and factors of less
        {
            "%x = zext i64 %a to i128\n%y = zext i64 %b to i128\n%p = mul i128 %x, %y\n%h = lshr i128 %p, 64\n%t = trunc i128 %h to i32\n%r = zext i32 %t to i64", false,
            static (a, b) => (uint)((Unsigned(a) * Unsigned(b)) >> 64)
        },
        {
            "%n = trunc i64 %b to i32\n%x = zext i64 %a to i128\n%y = zext i32 %n to i128\n%p = mul i128 %x, %y\n%h = lshr i128 %p, 64\n%r = trunc i128 %h to i64", false,
            static (a, b) => (long)((Unsigned(a) * (uint)b) >> 64)
        },
        {
            "%n = trunc i64 %b to i32\n%x = sext i64 %a to i128\n%y = sext i32 %n to i128\n%p = mul i128 %x, %y\n%h = lshr i128 %p, 64\n%r = trunc i128 %h to i64", false,
            static (a, b) => (long)((Signed(a) * Signed((int)b)) >> 64)
        },

        // By a constant, as a division by one is
        { ByConstant("zext", "14757395258967641293"), false, static (a, _) => (long)((Unsigned(a) * 14757395258967641293) >> 64) },
        { ByConstant("sext", "7378697629483820647"), false, static (a, _) => (long)((Signed(a) * 7378697629483820647) >> 64) },
        { ByConstant("sext", "-3"), false, static (a, _) => (long)((Signed(a) * Signed(-3)) >> 64) },

        // What is not such a product, or of which more is needed, stays
        { Upper("zext", "sext"), true, static (a, b) => (long)((Unsigned(a) * Signed(b)) >> 64) },
        { ByConstant("sext", "14757395258967641293"), true, static (a, _) => (long)((Signed(a) * 14757395258967641293) >> 64) },
        {
            "%x = zext i64 %a to i128\n%y = zext i64 %b to i128\n%p = mul i128 %x, %y\n%q = add i128 %p, %x\n%h = lshr i128 %q, 64\n%r = trunc i128 %h to i64", true,
            static (a, b) => (long)(((Unsigned(a) * Unsigned(b)) + Unsigned(a)) >> 64)
        },
    };

    private static string Upper(string first, string second, string to = "%r", int by = 64, string shift = "lshr") => $"""
        %x = {first} i64 %a to i128
        %y = {second} i64 %b to i128
        %p = mul i128 %x, %y
        %h = {shift} i128 %p, {by}
        {to} = trunc i128 %h to i64
        """;

    private static string ByConstant(string extension, string number) => $"""
        %x = {extension} i64 %a to i128
        %p = mul i128 %x, {number}
        %h = lshr i128 %p, 64
        %r = trunc i128 %h to i64
        """;

    [Theory]
    [MemberData(nameof(Products))]
    public void PartsOfAProductAreComputedByHalves(string body, bool isWide, Func<long, long, long> value)
    {
        using var program = Build(body);
        Assert.Equal(isWide, MethodCode.CallsOf(program, "run").Any(static method => method.Contains("128", StringComparison.Ordinal)));
        foreach (long a in s_numbers)
        {
            foreach (long b in s_numbers)
            {
                Assert.Equal(value(a, b), program.Call("run", a, b));
            }
        }
    }
}
