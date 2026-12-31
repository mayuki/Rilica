using System.Diagnostics;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The JIT makes one load of an integer that is loaded and then taken as the bits of a <c>float</c>, and does not look at its size: of an integer of 8 or 16
/// bits it reads 32 (<c>Lowering::TryRemoveBitCast</c>). So such an integer is computed with before it is taken as a <c>float</c>.
/// </summary>
public class NarrowIntegerAsFloatTests
{
    // (each of what lies at p, whose next bytes are not 0)
    private static readonly (string Expression, uint Bits)[] s_cases =
    [
        ("*(unsigned short *)p", 0x8182), ("*(short *)p", 0xffff8182), ("*(unsigned char *)p", 0x82), ("*(signed char *)p", 0xffffff82),
        ("*p & 0xffff", 0x8182), ("*p & 0xff", 0x82), ("(unsigned short)*p", 0x8182), ("(short)*p", 0xffff8182), ("*p >> 16", 0x8384), ("*p >> 24", 0x83),
        ("*(volatile unsigned short *)p", 0x8182), ("__atomic_load_n((unsigned short *)p, __ATOMIC_ACQUIRE)", 0x8182),
        ("(unsigned short)*(unsigned long *)p", 0x8182), ("(unsigned)*(unsigned long *)p", 0x83848182), ("*p", 0x83848182), ("(*p & 0xffff) + 1", 0x8183),
        ("((unsigned short *)p)[i]", 0x8384), ("load(p)", 0x8182), ("((struct pair *)p)->second", 0x8384), ("i ? *(unsigned short *)p : 7", 0x8182),
    ];

    private static CompiledProgram Build(string source, string optimization) => CompiledProgram.Build([source], new CompiledProgram.Options
    {
        ClangOptions = [optimization],
        Triple = Clang.TripleAArch64,
        Link = static options => options.AddressModel = Rilica.Linker.AddressModel.Host,
        Initialize = false,
    });

    [Theory]
    [InlineData("-O2")]
    [InlineData("-O0")]
    public void TheBitsAboveANarrowIntegerAreItsOwn(string optimization)
    {
        string functions = string.Concat(s_cases.Select(static (each, i) =>
            $$"""
            __attribute__((noinline)) float direct{{i}}(unsigned *p, long i) { union { unsigned bits; float number; } as = { .bits = {{each.Expression}} }; return as.number; }
            __attribute__((noinline)) float called{{i}}(unsigned *p, long i) { return as_float({{each.Expression}}); }

            """));
        string calls = string.Concat(s_cases.Select(static (each, i) =>
            $$"""
            if (bits_of(direct{{i}}(p, i)) != {{each.Bits}}u) return {{(2 * i) + 1}};
            if (bits_of(called{{i}}(p, i)) != {{each.Bits}}u) return {{(2 * i) + 2}};

            """));
        using var program = Build(
            $$"""
            struct pair { unsigned short first, second; };
            static unsigned bits_of(float number) { union { float number; unsigned bits; } as = { .number = number }; return as.bits; }
            __attribute__((noinline)) static float as_float(unsigned bits) { union { unsigned bits; float number; } as = { .bits = bits }; return as.number; }
            __attribute__((noinline)) static unsigned load(unsigned *p) { return *(unsigned short *)p; }
            {{functions}}
            int check(int i) { unsigned p[2] = { 0x83848182, 0x85868788 }; __asm__ volatile("" : : "r"(p) : "memory"); {{calls}} return 0; }
            """,
            optimization);
        var check = program.Type("Exports").GetMethod("check")!.CreateDelegate<Func<int, int>>();

        // (the fault is one of optimized code, which .NET makes of a method that has been called for a while)
        for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 700;)
        {
            Assert.Equal(0, check(1));
        }
    }
    [Theory]
    [InlineData("*p | 1", false)]
    [InlineData("x ^ 0x80000000", false)]
    [InlineData("x & 0x7fffffff", false)]
    [InlineData("(x << 23) + 0x3f800000", false)]
    [InlineData("*(unsigned short *)p", true)]
    [InlineData("x & 0xffff", true)]
    [InlineData("x", true)]
    public void OnlyAnIntegerThatMayBeNarrowTakesAnotherWay(string expression, bool isNarrow)
    {
        using var program = Build($$"""float number(unsigned *p, unsigned x) { union { unsigned bits; float number; } as = { .bits = {{expression}} }; return as.number; }""", "-O2");
        Assert.Equal([isNarrow ? "NarrowInt32BitsToSingle" : "Int32BitsToSingle"], MethodCode.CallsOf(program, "number"));
    }
}
