using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// What a function is rewritten into before it is compiled (<c>FunctionLowering</c>), of the forms that the clang of
/// the tests makes seldom or never of C, written as IR: aggregates that are values wherever a value can be, calls
/// of another type than the function's, and operations with a rounding mode and exceptions.
/// </summary>
public class LoweringTests
{
    private const string Header =
        """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128-Fn32"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static Module Read(string ir) => ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "lowering.ll");

    private static CompiledProgram Build(string ir, CompiledProgram.Options? options = null) => CompiledProgram.Build([Read(ir)], options);

    private const string Aggregates =
        """
        %pair = type { i64, double }
        %nest = type { i8, { [2 x i32], %pair }, i16 }
        @table = constant [2 x %nest] [%nest { i8 1, { [2 x i32], %pair } { [2 x i32] [i32 2, i32 3], %pair { i64 4, double 5.0 } }, i16 6 },
                                       %nest { i8 -1, { [2 x i32], %pair } { [2 x i32] [i32 -2, i32 -3], %pair { i64 -4, double -5.0 } }, i16 -6 }]
        @kept = global %nest zeroinitializer

        define i64 @sum(%nest %n) noinline {
          %a = extractvalue %nest %n, 0
          %inner = extractvalue %nest %n, 1
          %b = extractvalue { [2 x i32], %pair } %inner, 0, 0
          %array = extractvalue %nest %n, 1, 0
          %c = extractvalue [2 x i32] %array, 1
          %p = extractvalue { [2 x i32], %pair } %inner, 1
          %d = extractvalue %pair %p, 0
          %e = extractvalue %pair %p, 1
          %f = extractvalue %nest %n, 2
          %a1 = sext i8 %a to i64
          %b1 = sext i32 %b to i64
          %c1 = sext i32 %c to i64
          %e1 = fptosi double %e to i64
          %f1 = sext i16 %f to i64
          %s1 = mul i64 %a1, 100000
          %s2 = mul i64 %b1, 10000
          %s3 = mul i64 %c1, 1000
          %s4 = mul i64 %d, 100
          %s5 = mul i64 %e1, 10
          %t1 = add i64 %s1, %s2
          %t2 = add i64 %t1, %s3
          %t3 = add i64 %t2, %s4
          %t4 = add i64 %t3, %s5
          %t5 = add i64 %t4, %f1
          ret i64 %t5
        }

        define %nest @choose(i1 %which) noinline {
          %first = load %nest, ptr @table
          %place = getelementptr [2 x %nest], ptr @table, i64 0, i64 1
          %second = load %nest, ptr %place, align 8
          %chosen = select i1 %which, %nest %first, %nest %second
          store %nest %chosen, ptr @kept
          ret %nest %chosen
        }

        define i64 @selected(i1 %which) {
          %n = call %nest @choose(i1 %which)
          %s = call i64 @sum(%nest %n)
          ret i64 %s
        }

        define i64 @stored() {
          %n = load %nest, ptr @kept
          %f = freeze %nest %n
          %s = call i64 @sum(%nest %f)
          ret i64 %s
        }

        define i64 @constants() {
          %s = call i64 @sum(%nest { i8 7, { [2 x i32], %pair } { [2 x i32] [i32 1, i32 2], %pair { i64 undef, double 3.0 } }, i16 4 })
          ret i64 %s
        }

        define i64 @around(i32 %count) {
        entry:
          br label %loop
        loop:
          %i = phi i32 [ 0, %entry ], [ %next, %loop ]
          %value = phi [2 x i64] [ [i64 1, i64 2], %entry ], [ %swapped, %loop ]
          %x = extractvalue [2 x i64] %value, 0
          %y = extractvalue [2 x i64] %value, 1
          %z = add i64 %x, %y
          %half = insertvalue [2 x i64] poison, i64 %y, 0
          %swapped = insertvalue [2 x i64] %half, i64 %z, 1
          %next = add i32 %i, 1
          %more = icmp ult i32 %next, %count
          br i1 %more, label %loop, label %done
        done:
          %last = extractvalue [2 x i64] %value, 1
          ret i64 %last
        }

        define i64 @inserted(i64 %x) {
          %inner = insertvalue %pair { i64 undef, double 8.0 }, i64 %x, 0
          %n1 = insertvalue %nest zeroinitializer, %pair %inner, 1, 1
          %n2 = insertvalue %nest %n1, [2 x i32] [i32 5, i32 6], 1, 0
          %s = call i64 @sum(%nest %n2)
          ret i64 %s
        }
        """;

    [Fact]
    public void AnAggregateIsAValueWhereverAValueCanBe()
    {
        using var program = Build(Aggregates);
        Assert.Equal(123456, program.Call<long>("selected", 1));
        Assert.Equal(123456, program.Call<long>("stored"));
        Assert.Equal(-123456, program.Call<long>("selected", 0));
        Assert.Equal(-123456, program.Call<long>("stored"));
        Assert.Equal(712034, program.Call<long>("constants"));
        Assert.Equal(2, program.Call<long>("around", 1));
        Assert.Equal(89, program.Call<long>("around", 9));
        Assert.Equal(56080 + 700, program.Call<long>("inserted", 7L));
    }

    [Fact]
    public void ThePairOfAnExchangeIsAValueOfAPhi()
    {
        using var program = Build(
            """
            @word = global i32 5
            define i32 @exchange(i32 %expected, i32 %again) {
            entry:
              %first = cmpxchg ptr @word, i32 %expected, i32 7 seq_cst seq_cst
              %done = extractvalue { i32, i1 } %first, 1
              br i1 %done, label %end, label %retry
            retry:
              %second = cmpxchg ptr @word, i32 %again, i32 9 seq_cst seq_cst
              br label %end
            end:
              %last = phi { i32, i1 } [ %first, %entry ], [ %second, %retry ]
              %old = extractvalue { i32, i1 } %last, 0
              %ok = extractvalue { i32, i1 } %last, 1
              %n = zext i1 %ok to i32
              %t = mul i32 %old, 10
              %r = add i32 %t, %n
              ret i32 %r
            }
            """);
        Assert.Equal(50, program.Call<int>("exchange", 1, 2));
        Assert.Equal(51, program.Call<int>("exchange", 5, 2));
        Assert.Equal(71, program.Call<int>("exchange", 5, 7));
        Assert.Equal(9, program.Memory.ReadInt32(program.AddressOf("word")));
    }

    [Fact]
    public void AProgramIsCompiledTheSameASecondTime()
    {
        var linker = new Linker.Linker(new LinkOptions { ExportAllFunctions = true });
        linker.Add(Read(Aggregates));
        var linked = linker.Link();
        using MemoryStream first = new(), second = new();
        Compiler.Compile(linked, new CompilerOptions { AssemblyName = "Twice" }, first);
        Compiler.Compile(linked, new CompilerOptions { AssemblyName = "Twice" }, second);
        Assert.Equal(first.ToArray(), second.ToArray());
    }

    /// <summary>
    /// C allows a function to be called by a declaration that is not its own, in another file. What fits is passed
    /// on, what is missing is zero, and a result has its bits where the types have the same ones.
    /// </summary>
    [Fact]
    public void ACallOfAnotherTypeThanTheFunctionsIsMadeAsTheFunctionTakesIt()
    {
        using var program = CompiledProgram.Build(
        [
            Read(
                """
                define [2 x i64] @both([2 x i64] %v, i64 %more) {
                  %a = extractvalue [2 x i64] %v, 0
                  %b = extractvalue [2 x i64] %v, 1
                  %s = add i64 %b, %more
                  %r1 = insertvalue [2 x i64] poison, i64 %s, 0
                  %r2 = insertvalue [2 x i64] %r1, i64 %a, 1
                  ret [2 x i64] %r2
                }
                define { double } @one(double %x) { %r = insertvalue { double } poison, double %x, 0 ret { double } %r }
                define void @none([0 x i64] %nothing, ptr %p) { store i64 9, ptr %p ret void }
                """),
            Read(
                """
                declare { i64, i64 } @both({ i64, i64 })
                declare double @one(double)
                declare i32 @none([2 x i64])
                define i64 @fewer(i64 %x) {
                  %v = insertvalue { i64, i64 } { i64 5, i64 poison }, i64 %x, 1
                  %r = call { i64, i64 } @both({ i64, i64 } %v)
                  %a = extractvalue { i64, i64 } %r, 0
                  %b = extractvalue { i64, i64 } %r, 1
                  %m = mul i64 %a, 1000
                  %s = add i64 %m, %b
                  ret i64 %s
                }
                define i64 @dropped(i64 %x) {
                  call void @both([2 x i64] zeroinitializer, i64 %x, i64 1)
                  %r = call i64 @both([2 x i64] zeroinitializer, i64 %x)
                  ret i64 %r
                }
                define double @single(double %x) { %r = call double @one(double %x) ret double %r }
                define double @wrapped(double %x) { %r = call { double } @one(double %x) %d = extractvalue { double } %r, 0 ret double %d }
                """),
        ]);

        Assert.Equal(7005, program.Call<long>("fewer", 7L));
        Assert.Equal(7, program.Call<long>("dropped", 7L));
        Assert.Equal(2.5, program.Call<double>("wrapped", 2.5));
    }

    private static (long Result, long A, double B) s_swapped;

    private static void Swap(long result, long a, double b) => s_swapped = (result, a, b);

    /// <summary>An import takes the scalars of a structure, and first the address where its result is read from.</summary>
    [Fact]
    public void AnImportTakesTheScalarsOfAStructure()
    {
        using var program = Build(
            """
            declare { double, i64 } @swap({ i64, double })
            define i64 @ask(i64 %a) {
              %v = insertvalue { i64, double } { i64 undef, double 1.5 }, i64 %a, 0
              %r = call { double, i64 } @swap({ i64, double } %v)
              %i = extractvalue { double, i64 } %r, 1
              ret i64 %i
            }
            """);
        program.BindImport("env", "swap", typeof(LoweringTests).GetMethod(nameof(Swap), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!);
        program.Call<long>("ask", 42L);
        Assert.Equal((42, 1.5), (s_swapped.A, s_swapped.B));

        // (the room is in the frame, which stays where it was: what is there is the next result)
        program.Memory.WriteInt64(s_swapped.Result + 8, 77);
        Assert.Equal(77, program.Call<long>("ask", 43L));
    }

    [Theory]
    [InlineData("fadd", 3.5, 1.25, 4.75)]
    [InlineData("fsub", 3.5, 1.25, 2.25)]
    [InlineData("fmul", 3.5, 1.25, 4.375)]
    [InlineData("fdiv", 3.5, 1.25, 2.8)]
    [InlineData("frem", 3.5, 1.25, 1.0)]
    [InlineData("maxnum", 3.5, 1.25, 3.5)]
    [InlineData("minnum", 3.5, 1.25, 1.25)]
    public void AConstrainedOperationIsThePlainOne(string operation, double x, double y, double expected)
    {
        // (the exact functions have no rounding to say)
        string rounding = operation is "maxnum" or "minnum" ? "" : "metadata !\"round.dynamic\", ";
        string declared = rounding.Length > 0 ? "metadata, " : "";
        using var program = Build(
            $$"""
            declare double @llvm.experimental.constrained.{{operation}}.f64(double, double, {{declared}}metadata)
            declare fp128 @llvm.experimental.constrained.{{operation}}.f128(fp128, fp128, {{declared}}metadata)
            declare fp128 @llvm.experimental.constrained.fpext.f128.f64(double, metadata)
            declare double @llvm.experimental.constrained.fptrunc.f64.f128(fp128, metadata, metadata)
            define double @plain(double %x, double %y) strictfp {
              %r = call double @llvm.experimental.constrained.{{operation}}.f64(double %x, double %y, {{rounding}}metadata !"fpexcept.strict") strictfp
              ret double %r
            }
            define double @quad(double %x, double %y) strictfp {
              %a = call fp128 @llvm.experimental.constrained.fpext.f128.f64(double %x, metadata !"fpexcept.strict") strictfp
              %b = call fp128 @llvm.experimental.constrained.fpext.f128.f64(double %y, metadata !"fpexcept.strict") strictfp
              %r = call fp128 @llvm.experimental.constrained.{{operation}}.f128(fp128 %a, fp128 %b, {{rounding}}metadata !"fpexcept.strict") strictfp
              %d = call double @llvm.experimental.constrained.fptrunc.f64.f128(fp128 %r, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              ret double %d
            }
            """);
        Assert.Equal(expected, program.Call<double>("plain", x, y));
        Assert.Equal(expected, program.Call<double>("quad", x, y));
    }

    [Theory]
    [InlineData("fcmp")]
    [InlineData("fcmps")]
    public void AConstrainedComparisonHasItsPredicateFromItsMetadata(string operation)
    {
        var expected = new Dictionary<string, Func<double, double, bool>>
        {
            ["oeq"] = static (x, y) => x == y,
            ["ogt"] = static (x, y) => x > y,
            ["oge"] = static (x, y) => x >= y,
            ["olt"] = static (x, y) => x < y,
            ["ole"] = static (x, y) => x <= y,
            ["one"] = static (x, y) => x < y || x > y,
            ["ord"] = static (x, y) => !double.IsNaN(x) && !double.IsNaN(y),
            ["uno"] = static (x, y) => double.IsNaN(x) || double.IsNaN(y),
            ["ueq"] = static (x, y) => !(x < y || x > y),
            ["ugt"] = static (x, y) => !(x <= y),
            ["uge"] = static (x, y) => !(x < y),
            ["ult"] = static (x, y) => !(x >= y),
            ["ule"] = static (x, y) => !(x > y),
            ["une"] = static (x, y) => x != y,
        };
        var ir = new StringBuilder(
            $"""
            declare i1 @llvm.experimental.constrained.{operation}.f64(double, double, metadata, metadata)

            """);
        foreach (string predicate in expected.Keys)
        {
            ir.AppendLine(
                $$"""
                define i32 @{{predicate}}(double %x, double %y) strictfp {
                  %b = call i1 @llvm.experimental.constrained.{{operation}}.f64(double %x, double %y, metadata !"{{predicate}}", metadata !"fpexcept.strict") strictfp
                  %r = zext i1 %b to i32
                  ret i32 %r
                }
                """);
        }

        using var program = Build(ir.ToString());
        foreach (var (predicate, compare) in expected)
        {
            foreach (var (x, y) in ((double, double)[])[(1, 2), (2, 1), (1, 1), (double.NaN, 1), (0.0, -0.0)])
            {
                Assert.Equal(compare(x, y) ? 1 : 0, program.Call<int>(predicate, x, y));
            }
        }
    }

    [Fact]
    public void ConstrainedConversionsAndFunctionsAreThePlainOnes()
    {
        using var program = Build(
            """
            declare float @llvm.experimental.constrained.sitofp.f32.i32(i32, metadata, metadata)
            declare double @llvm.experimental.constrained.uitofp.f64.i64(i64, metadata, metadata)
            declare i64 @llvm.experimental.constrained.fptosi.i64.f128(fp128, metadata)
            declare i32 @llvm.experimental.constrained.fptoui.i32.f64(double, metadata)
            declare fp128 @llvm.experimental.constrained.sitofp.f128.i32(i32, metadata, metadata)
            declare double @llvm.experimental.constrained.sqrt.f64(double, metadata, metadata)
            declare double @llvm.experimental.constrained.fma.f64(double, double, double, metadata, metadata)
            declare fp128 @llvm.experimental.constrained.fmuladd.f128(fp128, fp128, fp128, metadata, metadata)
            declare double @llvm.experimental.constrained.rint.f64(double, metadata, metadata)
            declare i64 @llvm.experimental.constrained.lrint.i64.f64(double, metadata, metadata)

            define float @narrow(i32 %x) strictfp {
              %r = call float @llvm.experimental.constrained.sitofp.f32.i32(i32 %x, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              ret float %r
            }
            define double @unsigned(i64 %x) strictfp {
              %r = call double @llvm.experimental.constrained.uitofp.f64.i64(i64 %x, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              ret double %r
            }
            define i64 @wide(i32 %x) strictfp {
              %q = call fp128 @llvm.experimental.constrained.sitofp.f128.i32(i32 %x, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              %s = call fp128 @llvm.experimental.constrained.fmuladd.f128(fp128 %q, fp128 %q, fp128 %q, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              %r = call i64 @llvm.experimental.constrained.fptosi.i64.f128(fp128 %s, metadata !"fpexcept.strict") strictfp
              ret i64 %r
            }
            define i32 @back(double %x) strictfp {
              %r = call i32 @llvm.experimental.constrained.fptoui.i32.f64(double %x, metadata !"fpexcept.strict") strictfp
              ret i32 %r
            }
            define double @root(double %x) strictfp {
              %s = call double @llvm.experimental.constrained.sqrt.f64(double %x, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              %m = call double @llvm.experimental.constrained.fma.f64(double %s, double 2.0, double 0.5, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              ret double %m
            }
            define i64 @even(double %x) strictfp {
              %d = call double @llvm.experimental.constrained.rint.f64(double %x, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              %r = call i64 @llvm.experimental.constrained.lrint.i64.f64(double %d, metadata !"round.dynamic", metadata !"fpexcept.strict") strictfp
              ret i64 %r
            }
            """);
        Assert.Equal(-7f, program.Call<float>("narrow", -7));
        Assert.Equal(18446744073709551615d, program.Call<double>("unsigned", -1L));
        Assert.Equal(56, program.Call<long>("wide", 7));
        Assert.Equal(unchecked((int)4000000000u), program.Call<int>("back", 4000000000.5));
        Assert.Equal(6.5, program.Call<double>("root", 9.0));
        Assert.Equal(2, program.Call<long>("even", 2.5));
    }

    [Fact]
    public void ATableOfStringsHoldsHowFarTheyAreFromIt()
    {
        // (clang makes such a table for AArch64 of code that may be placed anywhere, which is what it compiles unless told)
        using var program = CompiledProgram.Build(
            """
            static const char *const names[] = { "zero", "one", "two", "three" };
            __attribute__((noinline)) const char *name_of(int i) { return names[i]; }
            int letter(int i, int j) { return name_of(i)[j]; }
            """,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64, ClangOptions = ["-fPIE"] });

        Assert.Contains(program.Linked.Modules.SelectMany(static m => m.Functions), static f => f.Name?.StartsWith("llvm.load.relative", StringComparison.Ordinal) == true);
        Assert.Equal('z', program.Call<int>("letter", 0, 0));
        Assert.Equal('h', program.Call<int>("letter", 3, 1));
    }
}
