using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Products and sums that are rounded once (<c>llvm.fma</c>): which of them have factors that are floats, so that a processor without the instruction needs
/// none for them.
/// </summary>
public unsafe class FusedProductTests
{
    private static CompiledProgram Build(string code) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $$"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                    target triple = "aarch64-unknown-linux-musl"
                    declare double @llvm.fma.f64(double, double, double)
                    declare float @llvm.fma.f32(float, float, float)
                    declare <2 x double> @llvm.fma.v2f64(<2 x double>, <2 x double>, <2 x double>)
                    declare <4 x double> @llvm.fma.v4f64(<4 x double>, <4 x double>, <4 x double>)
                    declare <4 x float> @llvm.fma.v4f32(<4 x float>, <4 x float>, <4 x float>)
                    declare double @llvm.fabs.f64(double)
                    declare <2 x double> @llvm.fabs.v2f64(<2 x double>)
                    {{code}}
                    """),
                "products.ll"),
        ],
        new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host });

    [Theory]
    [InlineData("fpext float %f to double", true)]
    [InlineData("sitofp i16 %s to double", true)]
    [InlineData("uitofp i24 %t to double", true)]
    [InlineData("sitofp i32 %i to double", false)]
    [InlineData("fadd double %d, 0.0", false)]
    [InlineData("fneg double %x", true)]
    [InlineData("freeze double %x", false)]
    [InlineData("call double @llvm.fabs.f64(double %x)", true)]
    [InlineData("select i1 %c, double %x, double -1.5", true)]
    [InlineData("select i1 %c, double %x, double 0.1", false)]
    [InlineData("select i1 %c, double %x, double %d", false)]
    [InlineData("extractelement <2 x double> <double 3.0, double 0.5>, i32 %i", true)]
    [InlineData("extractelement <2 x double> <double 3.0, double 1.0e300>, i32 %i", false)]
    public void AFactorIsAFloatWhereItWasOne(string factor, bool isFloat)
    {
        using var program = Build(
            $$"""
            define double @run(double %d, float %f, i32 %i, double %addend) {
              %x = fpext float %f to double
              %s = trunc i32 %i to i16
              %t = trunc i32 %i to i24
              %c = icmp eq i32 %i, 0
              %factor = {{factor}}
              %r = call double @llvm.fma.f64(double %x, double %factor, double %addend)
              ret double %r
            }
            """);
        Assert.Contains(isFloat ? "MultiplyAddOfFloatsF64" : "MultiplyAddF64", MethodCode.CallsOf(program, "run"));
    }

    /// <summary>The products of FLAC's autocorrelation: what is read is moved on through vectors from round to round.</summary>
    [Theory]
    [InlineData("fpext float %f to double", "MultiplyAddEstimate")]
    [InlineData("load double, ptr %at", "VectorMultiplyAdd")]
    public void AFactorThatALoopMovesOnIsAFloatIfAllAre(string read, string called)
    {
        using var program = Build(
            $$"""
            define void @run(ptr %from, i64 %count, ptr %to) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %first = phi <2 x double> [ zeroinitializer, %entry ], [ %one, %loop ]
              %second = phi <2 x double> [ zeroinitializer, %entry ], [ %two, %loop ]
              %sum = phi <2 x double> [ zeroinitializer, %entry ], [ %sums, %loop ]
              %others = phi <2 x double> [ <double 0.1, double 0.2>, %entry ], [ %othersums, %loop ]
              %at = getelementptr float, ptr %from, i64 %i
              %f = load float, ptr %at
              %x = {{read}}
              %single = insertelement <2 x double> poison, double %x, i64 0
              %each = shufflevector <2 x double> %single, <2 x double> poison, <2 x i32> zeroinitializer
              %one = shufflevector <2 x double> %single, <2 x double> %first, <2 x i32> <i32 0, i32 2>
              %two = shufflevector <2 x double> %first, <2 x double> %second, <2 x i32> <i32 1, i32 2>
              %sums = call <2 x double> @llvm.fma.v2f64(<2 x double> %each, <2 x double> %one, <2 x double> %sum)
              %othersums = call <2 x double> @llvm.fma.v2f64(<2 x double> %each, <2 x double> %two, <2 x double> %others)
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %count
              br i1 %again, label %loop, label %done
            done:
              store <2 x double> %sums, ptr %to
              %behind = getelementptr double, ptr %to, i64 2
              store <2 x double> %othersums, ptr %behind
              ret void
            }
            """);
        Assert.Equal([called, called], MethodCode.CallsOf(program, "run").Where(static name => name is "VectorMultiplyAdd" or "MultiplyAddEstimate"));
        if (called == "VectorMultiplyAdd")
        {
            return;
        }

        float[] from = [.. Enumerable.Range(0, 100).Select(static i => MathF.Sin(i) * 32768)];
        double[] to = new double[4], expected = [0, 0, 0.1, 0.2];
        fixed (float* read_ = from)
        fixed (double* write = to)
        {
            program.Call("run", (nint)read_, (long)from.Length, (nint)write);
        }

        for (int i = 0; i < from.Length; i++)
        {
            for (int lag = 0; lag < 4; lag++)
            {
                expected[lag] = Math.FusedMultiplyAdd(from[i], i >= lag ? from[i - lag] : 0, expected[lag]);
            }
        }

        Assert.Equal(expected, to);
    }

    [Fact]
    public void ProductsOfEveryTypeAreRoundedOnce()
    {
        using var program = Build(
            """
            define void @run(ptr %a, ptr %b, ptr %c, ptr %to) {
              %a4 = load <4 x double>, ptr %a, align 8
              %b4 = load <4 x double>, ptr %b, align 8
              %c4 = load <4 x double>, ptr %c, align 8
              %r4 = call <4 x double> @llvm.fma.v4f64(<4 x double> %a4, <4 x double> %b4, <4 x double> %c4)
              store <4 x double> %r4, ptr %to, align 8
              ret void
            }
            define void @floats(ptr %a, ptr %b, ptr %c, ptr %to) {
              %a4 = load <4 x float>, ptr %a, align 4
              %b4 = load <4 x float>, ptr %b, align 4
              %c4 = load <4 x float>, ptr %c, align 4
              %r4 = call <4 x float> @llvm.fma.v4f32(<4 x float> %a4, <4 x float> %b4, <4 x float> %c4)
              store <4 x float> %r4, ptr %to, align 4
              ret void
            }
            define float @one(float %a, float %b, float %c) {
              %r = call float @llvm.fma.f32(float %a, float %b, float %c)
              ret float %r
            }
            """);

        // (the product is just between two numbers, and what is added says which: 1 and 24 or 53 digits)
        double[] a = [1 + Math.ScaleB(1, -26), 1 + Math.ScaleB(1, -27), 3, 0.1], b = [1 + Math.ScaleB(1, -27), 1 + Math.ScaleB(1, -26), 1 / 3.0, 10], c = [Math.ScaleB(1, -90), -Math.ScaleB(1, -90), -1, -1], to = new double[4];
        fixed (double* pa = a, pb = b, pc = c, r = to)
        {
            program.Call("run", (nint)pa, (nint)pb, (nint)pc, (nint)r);
        }

        Assert.Equal(Enumerable.Range(0, 4).Select(i => Math.FusedMultiplyAdd(a[i], b[i], c[i])), to);
        float[] x = [1 + MathF.ScaleB(1, -12), 1 + MathF.ScaleB(1, -12), 3, 0.1f], y = [1 + MathF.ScaleB(1, -12), 1 + MathF.ScaleB(1, -12), 1 / 3f, 10], z = [MathF.ScaleB(1, -60), -MathF.ScaleB(1, -60), -1, -1], all = new float[4];
        fixed (float* px = x, py = y, pz = z, r = all)
        {
            program.Call("floats", (nint)px, (nint)py, (nint)pz, (nint)r);
        }

        Assert.Equal(Enumerable.Range(0, 4).Select(i => MathF.FusedMultiplyAdd(x[i], y[i], z[i])), all);
        Assert.NotEqual(all[0], all[1]);
        Assert.Equal(all, Enumerable.Range(0, 4).Select(i => program.Call<float>("one", x[i], y[i], z[i])));
    }
}
