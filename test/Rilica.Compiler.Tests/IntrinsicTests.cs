using System.Reflection.Emit;
using System.Text;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The intrinsics that the conformance programs do not reach: those that the clang of the tests does not make of C
/// (a later one does, and so does a compiler of another language), written as IR; and those that are calls of a C
/// library's functions, with a library to call.
/// </summary>
public class IntrinsicTests
{
    private const string Header =
        """
        target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm32-unknown-unknown"

        """;

    private static CompiledProgram Build(string ir, CompiledProgram.Options? options = null) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "intrinsics.ll")], options);

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(0, 1, 1)]
    [InlineData(0, 2, 1)]
    [InlineData(0, 3, 1)]
    [InlineData(1, 3, 1)]
    [InlineData(0, 3, 0)]
    public void PrefetchOnlyHintsAtDataAndNeverLoadsIt(int write, int locality, int cache)
    {
        using var program = Build($$"""
            declare void @llvm.prefetch.p0(ptr, i32 immarg, i32 immarg, i32 immarg)
            define i32 @hint(ptr %address) {
              call void @llvm.prefetch.p0(ptr %address, i32 {{write}}, i32 {{locality}}, i32 {{cache}})
              ret i32 42
            }
            """);
        Assert.Equal(cache == 1, MethodCode.CallsOf(program, "hint").Contains(nameof(Ops.Prefetch)));
        Assert.Equal(42, program.Call<int>("hint", 0x40001));
        Assert.Equal(42, program.Call<int>("hint", -1));
    }

    [Fact]
    public void NoInstructionsAreKeptThatWouldHaveToBeReadAgain()
    {
        // (what __builtin___clear_cache is, by which a program says that it has written machine code there)
        using var program = Build("""
            declare void @llvm.clear_cache(ptr, ptr)
            define ptr @next(ptr %p) noinline {
              store i32 42, ptr %p
              ret ptr %p
            }
            define i32 @clear(ptr %address) {
              %p = call ptr @next(ptr %address)
              %end = getelementptr i8, ptr %p, i32 64
              call void @llvm.clear_cache(ptr %p, ptr %end)
              %v = load i32, ptr %address
              ret i32 %v
            }
            """);
        Assert.Equal([], MethodCode.CallsOf(program, "clear").Except(["next"]));
        Assert.Equal(42, program.Call<int>("clear", 0x100));
    }

    [Fact]
    public void IgnoringAnInstructionCacheHintStillEvaluatesItsAddress()
    {
        using var program = Build("""
            declare void @llvm.prefetch.p0(ptr, i32 immarg, i32 immarg, i32 immarg)
            define ptr @next(ptr %p) noinline {
              store i32 42, ptr %p
              ret ptr %p
            }
            define i32 @hint(ptr %address) {
              %p = call ptr @next(ptr %address)
              call void @llvm.prefetch.p0(ptr %p, i32 0, i32 3, i32 0)
              %v = load i32, ptr %address
              ret i32 %v
            }
            """);
        Assert.Equal(42, program.Call<int>("hint", 0x40000));
    }

    [Fact]
    public void AFunctionOfALibraryIsTheHostsWhereTheProgramHasNone()
    {
        var ir = new StringBuilder();
        string[] unary = ["sin", "cos", "tan", "asin", "acos", "atan", "sinh", "cosh", "tanh", "exp", "exp2", "exp10", "log", "log2", "log10"];
        foreach (string name in unary)
        {
            ir.AppendLine($"declare double @llvm.{name}.f64(double)");
            ir.AppendLine($"declare float @llvm.{name}.f32(float)");
            ir.AppendLine($"define double @d_{name}(double %x) {{ %r = call double @llvm.{name}.f64(double %x) ret double %r }}");
            ir.AppendLine($"define float @f_{name}(float %x) {{ %r = call float @llvm.{name}.f32(float %x) ret float %r }}");
        }

        foreach (string name in (string[])["pow", "atan2"])
        {
            ir.AppendLine($"declare double @llvm.{name}.f64(double, double)");
            ir.AppendLine($"declare float @llvm.{name}.f32(float, float)");
            ir.AppendLine($"define double @d_{name}(double %x, double %y) {{ %r = call double @llvm.{name}.f64(double %x, double %y) ret double %r }}");
            ir.AppendLine($"define float @f_{name}(float %x, float %y) {{ %r = call float @llvm.{name}.f32(float %x, float %y) ret float %r }}");
        }

        using var program = Build(ir.ToString());
        var expected = new Dictionary<string, Func<double, double>>
        {
            ["sin"] = Math.Sin, ["cos"] = Math.Cos, ["tan"] = Math.Tan, ["asin"] = Math.Asin, ["acos"] = Math.Acos, ["atan"] = Math.Atan,
            ["sinh"] = Math.Sinh, ["cosh"] = Math.Cosh, ["tanh"] = Math.Tanh, ["exp"] = Math.Exp, ["exp2"] = static x => Math.Pow(2, x),
            ["exp10"] = static x => Math.Pow(10, x), ["log"] = Math.Log, ["log2"] = Math.Log2, ["log10"] = Math.Log10,
        };
        foreach (string name in unary)
        {
            foreach (double x in (double[])[0.25, 0.5, 0.9])
            {
                Assert.Equal(expected[name](x), program.Call<double>("d_" + name, x), 12);
                Assert.Equal(expected[name](x), program.Call<float>("f_" + name, (float)x), 5);
            }
        }

        Assert.Equal(Math.Pow(1.5, 2.5), program.Call<double>("d_pow", 1.5, 2.5), 12);
        Assert.Equal(Math.Pow(1.5, 2.5), program.Call<float>("f_pow", 1.5f, 2.5f), 5);
        Assert.Equal(Math.Atan2(1.5, -2.5), program.Call<double>("d_atan2", 1.5, -2.5), 12);
        Assert.Equal(Math.Atan2(1.5, -2.5), program.Call<float>("f_atan2", 1.5f, -2.5f), 5);
    }

    [Fact]
    public void AFunctionOfALibraryIsTheProgramsOwnWhereItHasOne()
    {
        // What a library has: each function in a member of its own, taken where the program calls it. The functions
        // answer what no host's would, so that it shows whose they are.
        string[] members =
        [
            "double sin(double x) { return x + 1000; }",
            "float powf(float x, float y) { return x * 100 + y; }",
            "long double sinl(long double x) { return x + 2; } long double powl(long double x, long double y) { return x * y; }",
            "double cos(double x) { return -1000; } double unused(void) { return 5; }",
            "double ldexp(double x, int n) { return x - n; }",
        ];
        var options = new CompiledProgram.Options { Triple = Clang.Triple32 };
        options.Archives.Add([.. members.Select(static member => Clang.CompileToModule(member, Clang.Triple32, ["-O2", "-fno-builtin"]))]);
        using var program = CompiledProgram.Build(
            """
            double d(double x) { return __builtin_sin(x); }
            float f(float x, float y) { return __builtin_powf(x, y); }
            double q(double x) { return (double)(__builtin_sinl(x) + __builtin_powl(x, 3)); }
            double scaled(double x, int n) { return __builtin_ldexp(x, n); }
            double host(double x) { return __builtin_exp2(x); }
            """,
            options);

        Assert.Equal(1001.5, program.Call<double>("d", 1.5));
        Assert.Equal(253f, program.Call<float>("f", 2.5f, 3f));
        Assert.Equal(1.5 + 2 + 4.5, program.Call<double>("q", 1.5));
        Assert.Equal(7.0, program.Call<double>("scaled", 10.0, 3));
        Assert.Equal(8.0, program.Call<double>("host", 3.0));

        // A member that nothing calls stays out of the program
        Assert.True(program.Linked.Definitions.ContainsKey("sin"));
        Assert.False(program.Linked.Definitions.ContainsKey("cos"));
    }

    /// <summary>What clang makes of <c>sincos</c> since its version 21.</summary>
    [Fact]
    public void TheSineAndTheCosineOfANumberAreThoseOfTheLibraryOrOfTheHost()
    {
        const string Source =
            """
            declare { double, double } @llvm.sincos.f64(double)
            define double @both(double %x) {
              %r = call { double, double } @llvm.sincos.f64(double %x)
              %s = extractvalue { double, double } %r, 0
              %c = extractvalue { double, double } %r, 1
              %d = fsub double %s, %c
              ret double %d
            }
            """;
        using var alone = Build(Source);
        Assert.Equal(Math.Sin(0.75) - Math.Cos(0.75), alone.Call<double>("both", 0.75));

        var options = new CompiledProgram.Options { Triple = Clang.Triple32 };
        options.Archives.Add(
        [
            Clang.CompileToModule("double sin(double x) { return x + 1000; }", Clang.Triple32, ["-O2", "-fno-builtin"]),
            Clang.CompileToModule("double cos(double x) { return x * 2; }", Clang.Triple32, ["-O2", "-fno-builtin"]),
        ]);
        using var linked = Build(Source, options);
        Assert.Equal(1003 - 6, linked.Call<double>("both", 3.0));
    }

    [Fact]
    public void AFunctionOfALibraryOfLongDoublesIsNotCompiledWithoutTheLibrary()
    {
        var e = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            "double q(double x) { return (double)__builtin_sinl(x); }",
            new CompiledProgram.Options { Triple = Clang.Triple32 }));
        var problem = Assert.Single(e.Problems);
        Assert.Contains("llvm.sin.f128", problem.Message, StringComparison.Ordinal);
        Assert.Contains("'sinl'", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConvertsToAnIntegerThatHasNoRoomForTheNumberAsTheNearestItHas()
    {
        using var program = Build(
            """
            declare i32 @llvm.fptosi.sat.i32.f64(double)
            declare i32 @llvm.fptoui.sat.i32.f64(double)
            declare i64 @llvm.fptosi.sat.i64.f64(double)
            declare i64 @llvm.fptoui.sat.i64.f64(double)
            declare i8 @llvm.fptosi.sat.i8.f32(float)
            declare i16 @llvm.fptoui.sat.i16.f32(float)
            declare i128 @llvm.fptosi.sat.i128.f64(double)
            declare i128 @llvm.fptoui.sat.i128.f32(float)
            declare i32 @llvm.fptosi.sat.i32.f128(fp128)
            declare i64 @llvm.fptoui.sat.i64.f128(fp128)
            define i32 @s32(double %x) { %r = call i32 @llvm.fptosi.sat.i32.f64(double %x) ret i32 %r }
            define i32 @u32(double %x) { %r = call i32 @llvm.fptoui.sat.i32.f64(double %x) ret i32 %r }
            define i64 @s64(double %x) { %r = call i64 @llvm.fptosi.sat.i64.f64(double %x) ret i64 %r }
            define i64 @u64(double %x) { %r = call i64 @llvm.fptoui.sat.i64.f64(double %x) ret i64 %r }
            define i32 @s8(float %x) { %r = call i8 @llvm.fptosi.sat.i8.f32(float %x) %e = sext i8 %r to i32 ret i32 %e }
            define i32 @u16(float %x) { %r = call i16 @llvm.fptoui.sat.i16.f32(float %x) %e = zext i16 %r to i32 ret i32 %e }
            define i64 @s128(double %x, i32 %half) {
              %r = call i128 @llvm.fptosi.sat.i128.f64(double %x)
              %amount = zext i32 %half to i128
              %shifted = lshr i128 %r, %amount
              %t = trunc i128 %shifted to i64
              ret i64 %t
            }
            define i64 @u128(float %x, i32 %half) {
              %r = call i128 @llvm.fptoui.sat.i128.f32(float %x)
              %amount = zext i32 %half to i128
              %shifted = lshr i128 %r, %amount
              %t = trunc i128 %shifted to i64
              ret i64 %t
            }
            define i32 @qs32(double %x) { %q = fpext double %x to fp128 %r = call i32 @llvm.fptosi.sat.i32.f128(fp128 %q) ret i32 %r }
            define i64 @qu64(double %x) { %q = fpext double %x to fp128 %r = call i64 @llvm.fptoui.sat.i64.f128(fp128 %q) ret i64 %r }
            """);

        Assert.Equal(-7, program.Call<int>("s32", -7.9));
        Assert.Equal(int.MaxValue, program.Call<int>("s32", 3e9));
        Assert.Equal(int.MinValue, program.Call<int>("s32", double.NegativeInfinity));
        Assert.Equal(0, program.Call<int>("s32", double.NaN));
        Assert.Equal(unchecked((int)3_000_000_000), program.Call<int>("u32", 3e9));
        Assert.Equal(-1, program.Call<int>("u32", 5e9));
        Assert.Equal(0, program.Call<int>("u32", -5.0));
        Assert.Equal(0, program.Call<int>("u32", double.NaN));
        Assert.Equal(long.MaxValue, program.Call<long>("s64", 1e19));
        Assert.Equal(long.MinValue, program.Call<long>("s64", -1e19));
        Assert.Equal(-123456789012, program.Call<long>("s64", -123456789012.5));
        Assert.Equal(unchecked((long)10_000_000_000_000_000_000), program.Call<long>("u64", 1e19));
        Assert.Equal(-1, program.Call<long>("u64", 1e20));
        Assert.Equal(0, program.Call<long>("u64", -1.0));
        Assert.Equal(127, program.Call<int>("s8", 300f));
        Assert.Equal(-128, program.Call<int>("s8", -300f));
        Assert.Equal(-100, program.Call<int>("s8", -100.9f));
        Assert.Equal(0, program.Call<int>("s8", float.NaN));
        Assert.Equal(65535, program.Call<int>("u16", 1e6f));
        Assert.Equal(0, program.Call<int>("u16", -3f));
        Assert.Equal(40000, program.Call<int>("u16", 40000.7f));
        Assert.Equal(long.MaxValue, program.Call<long>("s128", 1e40, 64));
        Assert.Equal(-1, program.Call<long>("s128", 1e40, 0));
        Assert.Equal(long.MinValue, program.Call<long>("s128", -1e40, 64));
        Assert.Equal(0, program.Call<long>("s128", -1e40, 0));
        Assert.Equal(1L << 36, program.Call<long>("s128", Math.ScaleB(1.0, 100), 64));
        Assert.Equal(-1, program.Call<long>("u128", float.PositiveInfinity, 64));
        Assert.Equal(0, program.Call<long>("u128", -1f, 64));
        Assert.Equal(1L << 26, program.Call<long>("u128", MathF.ScaleB(1f, 90), 64));
        Assert.Equal(int.MaxValue, program.Call<int>("qs32", 1e300));
        Assert.Equal(-12, program.Call<int>("qs32", -12.75));
        Assert.Equal(0, program.Call<int>("qs32", double.NaN));
        Assert.Equal(-1, program.Call<long>("qu64", 1e300));
        Assert.Equal(0, program.Call<long>("qu64", -1e300));
    }

    [Fact]
    public void TheLesserAndTheGreaterOfTwoNumbersAsEachIntrinsicSaysOfWhatIsNotANumber()
    {
        using var program = Build(
            """
            declare double @llvm.minimum.f64(double, double)
            declare double @llvm.maximum.f64(double, double)
            declare double @llvm.minimumnum.f64(double, double)
            declare double @llvm.maximumnum.f64(double, double)
            declare float @llvm.minimum.f32(float, float)
            declare double @llvm.canonicalize.f64(double)
            define double @minimum(double %x, double %y) { %r = call double @llvm.minimum.f64(double %x, double %y) ret double %r }
            define double @maximum(double %x, double %y) { %r = call double @llvm.maximum.f64(double %x, double %y) ret double %r }
            define double @minimumnum(double %x, double %y) { %r = call double @llvm.minimumnum.f64(double %x, double %y) ret double %r }
            define double @maximumnum(double %x, double %y) { %r = call double @llvm.maximumnum.f64(double %x, double %y) ret double %r }
            define float @minimumf(float %x, float %y) { %r = call float @llvm.minimum.f32(float %x, float %y) ret float %r }
            define double @canonical(double %x) { %r = call double @llvm.canonicalize.f64(double %x) ret double %r }
            """);

        Assert.Equal(1.0, program.Call<double>("minimum", 1.0, 2.0));
        Assert.Equal(2.0, program.Call<double>("maximum", 1.0, 2.0));
        Assert.True(double.IsNaN(program.Call<double>("minimum", double.NaN, 2.0)));
        Assert.True(double.IsNaN(program.Call<double>("maximum", 1.0, double.NaN)));
        Assert.True(double.IsNegative(program.Call<double>("minimum", 0.0, -0.0)));
        Assert.False(double.IsNegative(program.Call<double>("maximum", -0.0, 0.0)));
        Assert.Equal(2.0, program.Call<double>("minimumnum", double.NaN, 2.0));
        Assert.Equal(1.0, program.Call<double>("maximumnum", 1.0, double.NaN));
        Assert.Equal(-3.0, program.Call<double>("minimumnum", -3.0, 2.0));
        Assert.Equal(-1.5f, program.Call<float>("minimumf", -1.5f, 2f));
        Assert.Equal(-2.5, program.Call<double>("canonical", -2.5));
    }

    [Fact]
    public void ComparesTwoIntegersThreeWays()
    {
        using var program = Build(
            """
            declare i32 @llvm.scmp.i32.i64(i64, i64)
            declare i8 @llvm.ucmp.i8.i32(i32, i32)
            declare i8 @llvm.scmp.i8.i8(i8, i8)
            declare i32 @llvm.ucmp.i32.i128(i128, i128)
            declare i64 @llvm.scmp.i64.i128(i128, i128)
            define i32 @s64(i64 %x, i64 %y) { %r = call i32 @llvm.scmp.i32.i64(i64 %x, i64 %y) ret i32 %r }
            define i32 @u32(i32 %x, i32 %y) { %r = call i8 @llvm.ucmp.i8.i32(i32 %x, i32 %y) %e = sext i8 %r to i32 ret i32 %e }
            define i32 @s8(i32 %x, i32 %y) {
              %a = trunc i32 %x to i8
              %b = trunc i32 %y to i8
              %r = call i8 @llvm.scmp.i8.i8(i8 %a, i8 %b)
              %e = sext i8 %r to i32
              ret i32 %e
            }
            define i32 @u128(i64 %x, i64 %y) {
              %a = sext i64 %x to i128
              %b = sext i64 %y to i128
              %r = call i32 @llvm.ucmp.i32.i128(i128 %a, i128 %b)
              ret i32 %r
            }
            define i64 @s128(i64 %x, i64 %y) {
              %a = sext i64 %x to i128
              %b = sext i64 %y to i128
              %r = call i64 @llvm.scmp.i64.i128(i128 %a, i128 %b)
              ret i64 %r
            }
            """);

        Assert.Equal(-1, program.Call<int>("s64", -5L, 3L));
        Assert.Equal(1, program.Call<int>("s64", long.MaxValue, long.MinValue));
        Assert.Equal(0, program.Call<int>("s64", 7L, 7L));
        Assert.Equal(1, program.Call<int>("u32", -5, 3));
        Assert.Equal(-1, program.Call<int>("u32", 3, -5));
        Assert.Equal(0, program.Call<int>("u32", 3, 3));

        // Of an integer narrower than what holds it, the bits above it say nothing
        Assert.Equal(-1, program.Call<int>("s8", 0x180, 0x17f));
        Assert.Equal(1, program.Call<int>("s8", 0x17f, 0x180));
        Assert.Equal(0, program.Call<int>("s8", 0x105, 0x205));
        Assert.Equal(1, program.Call<int>("u128", -1L, 1L));
        Assert.Equal(-1, program.Call<int>("u128", 1L, -1L));
        Assert.Equal(-1, program.Call<long>("s128", -1L, 1L));
        Assert.Equal(1, program.Call<long>("s128", 1L, -1L));
        Assert.Equal(0, program.Call<long>("s128", -1L, -1L));
    }

    /// <summary>
    /// Of integers of 8 and 16 bits no jump tells which is the lesser: they are data, which a processor cannot foretell.
    /// The bits above such an integer say nothing, and do not come into it.
    /// </summary>
    [Fact]
    public void TheLesserAndTheGreaterOfTwoIntegers()
    {
        var ir = new StringBuilder();
        foreach (int width in (int[])[8, 16, 32, 64])
        {
            foreach (string which in (string[])["umin", "umax", "smin", "smax"])
            {
                ir.AppendLine($$"""
                    declare i{{width}} @llvm.{{which}}.i{{width}}(i{{width}}, i{{width}})
                    define i64 @{{which}}{{width}}(i64 %x, i64 %y) {
                      %a = {{(width == 64 ? "add i64 %x, 0" : $"trunc i64 %x to i{width}")}}
                      %b = {{(width == 64 ? "add i64 %y, 0" : $"trunc i64 %y to i{width}")}}
                      %r = call i{{width}} @llvm.{{which}}.i{{width}}(i{{width}} %a, i{{width}} %b)
                      %e = {{(width == 64 ? "add i64 %r, 0" : $"{(which[0] == 'u' ? "zext" : "sext")} i{width} %r to i64")}}
                      ret i64 %e
                    }
                    """);
            }
        }

        using var program = Build(ir.ToString());
        long[] values =
        [
            0, 1, 2, 0x7E, 0x7F, 0x80, 0x81, 0xFE, 0xFF, 0x100, 0x17F, 0x7FFF, 0x8000, 0x8001, 0xFFFF, 0x12345, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF,
            0x180000000, long.MaxValue, long.MinValue, -1, -2,
        ];
        foreach (int width in (int[])[8, 16, 32, 64])
        {
            int above = 64 - width;
            foreach (long x in values)
            {
                foreach (long y in values)
                {
                    long a = x << above >> above, b = y << above >> above;
                    ulong ua = (ulong)x << above >> above, ub = (ulong)y << above >> above;
                    Assert.Equal((long)Math.Min(ua, ub), program.Call<long>($"umin{width}", x, y));
                    Assert.Equal((long)Math.Max(ua, ub), program.Call<long>($"umax{width}", x, y));
                    Assert.Equal(Math.Min(a, b), program.Call<long>($"smin{width}", x, y));
                    Assert.Equal(Math.Max(a, b), program.Call<long>($"smax{width}", x, y));
                }
            }

            foreach (string which in (string[])["umin", "umax", "smin", "smax"])
            {
                Assert.Equal(width > 16, MethodCode.Of(program, which + width).Any(static code => code.FlowControl == FlowControl.Cond_Branch));
            }
        }
    }

    /// <summary>What clang makes of <c>modf</c> since its version 21: the fraction and the integer of a number, both with its sign.</summary>
    [Fact]
    public void ANumberIsPartedIntoItsFractionAndItsInteger()
    {
        using var program = Build("""
            declare { double, double } @llvm.modf.f64(double)
            declare { float, float } @llvm.modf.f32(float)
            declare { fp128, fp128 } @llvm.modf.f128(fp128)
            define double @fraction(double %x) { %r = call { double, double } @llvm.modf.f64(double %x) %v = extractvalue { double, double } %r, 0 ret double %v }
            define double @integer(double %x) { %r = call { double, double } @llvm.modf.f64(double %x) %v = extractvalue { double, double } %r, 1 ret double %v }
            define float @fraction_f(float %x) { %r = call { float, float } @llvm.modf.f32(float %x) %v = extractvalue { float, float } %r, 0 ret float %v }
            define float @integer_f(float %x) { %r = call { float, float } @llvm.modf.f32(float %x) %v = extractvalue { float, float } %r, 1 ret float %v }
            define double @fraction_l(double %x) {
              %wide = fpext double %x to fp128
              %r = call { fp128, fp128 } @llvm.modf.f128(fp128 %wide)
              %part = extractvalue { fp128, fp128 } %r, 0
              %v = fptrunc fp128 %part to double
              ret double %v
            }
            define double @integer_l(double %x) {
              %wide = fpext double %x to fp128
              %r = call { fp128, fp128 } @llvm.modf.f128(fp128 %wide)
              %part = extractvalue { fp128, fp128 } %r, 1
              %v = fptrunc fp128 %part to double
              ret double %v
            }
            """);

        (double Value, double Fraction, double Integer)[] cases =
        [
            (2.5, 0.5, 2), (-2.5, -0.5, -2), (0.25, 0.25, 0), (-0.25, -0.25, -0.0), (3, 0, 3), (-3, -0.0, -3), (0, 0, 0), (-0.0, -0.0, -0.0),
            (double.PositiveInfinity, 0, double.PositiveInfinity), (double.NegativeInfinity, -0.0, double.NegativeInfinity),
            (double.NaN, double.NaN, double.NaN),
        ];
        foreach (var (value, fraction, integer) in cases)
        {
            foreach (string kind in (string[])["", "_l"])
            {
                AssertSame(fraction, program.Call<double>("fraction" + kind, value));
                AssertSame(integer, program.Call<double>("integer" + kind, value));
            }

            AssertSame(fraction, program.Call<float>("fraction_f", (float)value));
            AssertSame(integer, program.Call<float>("integer_f", (float)value));
        }

        // (a zero has a sign, which an equality does not see)
        static void AssertSame(double expected, double actual) =>
            Assert.Equal((expected, double.IsNaN(expected) || double.IsNegative(expected)), (actual, double.IsNaN(actual) || double.IsNegative(actual)));
    }

    [Fact]
    public void AFunnelShiftOfOneValueIsARotation()
    {
        var ir = new StringBuilder();
        foreach (string width in (string[])["32", "64"])
        {
            foreach (string way in (string[])["fshl", "fshr"])
            {
                ir.AppendLine($"declare i{width} @llvm.{way}.i{width}(i{width}, i{width}, i{width})");
                ir.AppendLine(
                    $"define i{width} @{way}{width}(i{width} %x, i{width} %n) {{ %r = call i{width} @llvm.{way}.i{width}(i{width} %x, i{width} %x, i{width} %n) ret i{width} %r }}");
                ir.AppendLine(
                    $"define i{width} @two_{way}{width}(i{width} %x, i{width} %y, i{width} %n) {{ %r = call i{width} @llvm.{way}.i{width}(i{width} %x, i{width} %y, i{width} %n) ret i{width} %r }}");
            }
        }

        using var program = Build(ir.ToString());

        // One value for both halves: the helper that is the processor's rotation. Two values: the one that shifts
        Assert.Equal([nameof(Ops.RotateLeft32)], MethodCode.CallsOf(program, "fshl32"));
        Assert.Equal([nameof(Ops.RotateRight32)], MethodCode.CallsOf(program, "fshr32"));
        Assert.Equal([nameof(Ops.RotateLeft64)], MethodCode.CallsOf(program, "fshl64"));
        Assert.Equal([nameof(Ops.RotateRight64)], MethodCode.CallsOf(program, "fshr64"));
        Assert.Equal([nameof(Ops.FunnelShiftLeft)], MethodCode.CallsOf(program, "two_fshl32"));
        Assert.Equal([nameof(Ops.FunnelShiftRight64)], MethodCode.CallsOf(program, "two_fshr64"));

        // An amount is taken by the width: by nothing, by all but one, by the width and by more
        uint[] values = [0, 1, 0x80000000, 0x12345678, 0xFFFFFFFF, 0xDEADBEEF];
        foreach (uint x in values)
        {
            foreach (int n in (int[])[0, 1, 5, 31, 32, 33, 63, 64, -1])
            {
                Assert.Equal((int)System.Numerics.BitOperations.RotateLeft(x, n), program.Call<int>("fshl32", (int)x, n));
                Assert.Equal((int)System.Numerics.BitOperations.RotateRight(x, n), program.Call<int>("fshr32", (int)x, n));
                Assert.Equal((int)System.Numerics.BitOperations.RotateLeft(x, n), program.Call<int>("two_fshl32", (int)x, (int)x, n));

                ulong wide = ((ulong)x << 32) | (x ^ 0x5A5A5A5A);
                Assert.Equal((long)System.Numerics.BitOperations.RotateLeft(wide, n), program.Call<long>("fshl64", (long)wide, (long)n));
                Assert.Equal((long)System.Numerics.BitOperations.RotateRight(wide, n), program.Call<long>("fshr64", (long)wide, (long)n));
                Assert.Equal((long)System.Numerics.BitOperations.RotateRight(wide, n), program.Call<long>("two_fshr64", (long)wide, (long)wide, (long)n));
            }
        }
    }

    [Fact]
    public void AFunnelShiftOfTwoValuesByAConstantCallsNothing()
    {
        int[] amounts = [1, 8, 31];
        var ir = new StringBuilder();
        foreach (string width in (string[])["32", "64"])
        {
            foreach (string way in (string[])["fshl", "fshr"])
            {
                ir.AppendLine($"declare i{width} @llvm.{way}.i{width}(i{width}, i{width}, i{width})");
                foreach (int by in amounts)
                {
                    ir.AppendLine(
                        $"define i{width} @{way}{width}_{by}(i{width} %x, i{width} %y) {{ %r = call i{width} @llvm.{way}.i{width}(i{width} %x, i{width} %y, i{width} {by}) ret i{width} %r }}");
                }
            }
        }

        using var program = Build(ir.ToString());
        const uint x = 0x89ABCDEF, y = 0x71234567;
        const ulong wideX = 0x89ABCDEF01234567, wideY = 0x7122334455667788;
        foreach (int by in amounts)
        {
            Assert.Equal((int)((x << by) | (y >> (32 - by))), program.Call<int>($"fshl32_{by}", unchecked((int)x), (int)y));
            Assert.Equal((int)((x << (32 - by)) | (y >> by)), program.Call<int>($"fshr32_{by}", unchecked((int)x), (int)y));
            Assert.Equal((long)((wideX << by) | (wideY >> (64 - by))), program.Call<long>($"fshl64_{by}", unchecked((long)wideX), (long)wideY));
            Assert.Equal((long)((wideX << (64 - by)) | (wideY >> by)), program.Call<long>($"fshr64_{by}", unchecked((long)wideX), (long)wideY));
            Assert.Empty(MethodCode.CallsOf(program, $"fshr64_{by}"));
        }
    }
}
