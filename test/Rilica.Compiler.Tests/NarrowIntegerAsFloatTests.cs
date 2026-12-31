using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The JIT makes one load of an integer that is loaded and then taken as the bits of a <c>float</c>, and does not look at its size: of an integer of 8 or 16
/// bits it reads 32 (dotnet/runtime#133580). So the integer goes to an element of a vector first.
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
        ClangOptions = [optimization, "-fno-strict-aliasing"],
        Triple = Clang.TripleAArch64,
        Link = static options => options.AddressModel = AddressModel.Host,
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

    // (what LLVM leaves out in one function is left where two functions have it, of which the JIT makes one)
    [Theory]
    [InlineData("%a = xor i32 %bits, -2147483648 %b = xor i32 %a, -2147483648")]
    [InlineData("%a = add i32 %bits, 5 %b = sub i32 %a, 5")]
    [InlineData("%place = alloca i32 store i32 %bits, ptr %place %b = load i32, ptr %place")]
    public unsafe void ALoadBehindOtherOperationsIsOfItsSize(string operations)
    {
        string code = Regex.Replace(operations, @" (?=(%\w+ =|store) )", "\n");
        using var program = CompiledProgram.Build(
            [
                ModuleLoader.Load(
                    Encoding.UTF8.GetBytes(
                        $$"""
                        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                        target triple = "{{Clang.TripleAArch64}}"

                        define float @called(i32 %bits) {
                          {{code}}
                          %number = bitcast i32 %b to float
                          ret float %number
                        }

                        define float @caller(ptr %p) {
                          %narrow = load i16, ptr %p, align 2
                          %bits = zext i16 %narrow to i32
                          %number = call float @called(i32 %bits)
                          ret float %number
                        }

                        define float @direct(ptr %p) {
                          %narrow = load i16, ptr %p, align 2
                          %bits = zext i16 %narrow to i32
                          {{code}}
                          %number = bitcast i32 %b to float
                          ret float %number
                        }
                        """),
                    "narrow.ll"),
            ],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        var caller = (delegate* managed<void*, float>)program.Type("Exports").GetMethod("caller")!.MethodHandle.GetFunctionPointer();
        var direct = (delegate* managed<void*, float>)program.Type("Exports").GetMethod("direct")!.MethodHandle.GetFunctionPointer();
        uint bits = 0x83848182;
        for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 700;)
        {
            Assert.Equal((0x8182, 0x8182), (BitConverter.SingleToInt32Bits(caller(&bits)), BitConverter.SingleToInt32Bits(direct(&bits))));
        }
    }
}
