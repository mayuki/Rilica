using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Conversions between <c>float</c> and <c>double</c>, which are the runtime's: what CIL has for them waits on x64 for what the register of the result had before
/// (<c>Ops.ScalarFloats.cs</c>).
/// </summary>
public unsafe class ScalarFloatTests
{
    [Fact]
    public void ConversionsAreTheRuntimes()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"

                define void @run(ptr %from, ptr %to, i64 %n) {
                entry:
                  br label %loop
                loop:
                  %i = phi i64 [ 0, %entry ], [ %j, %loop ]
                  %p = getelementptr float, ptr %from, i64 %i
                  %q = getelementptr float, ptr %to, i64 %i
                  %f = load float, ptr %p, align 4
                  %d = fpext float %f to double
                  %s = fdiv double %d, 3.0
                  %t = fptrunc double %s to float
                  store float %t, ptr %q, align 4
                  %j = add i64 %i, 1
                  %again = icmp ult i64 %j, %n
                  br i1 %again, label %loop, label %done
                done:
                  ret void
                }
                """), "floats.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        Assert.Equal(["SingleToDouble", "DoubleToSingle"], MethodCode.CallsOf(program, "run"));
        Assert.DoesNotContain(MethodCode.Of(program, "run"), static code => code == OpCodes.Conv_R4 || code == OpCodes.Conv_R8);
        float[] from = [1, -2.5f, 1e-45f, float.MaxValue, float.PositiveInfinity, -0f, 0.1f], to = new float[7];
        fixed (float* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, (long)from.Length);
        }

        Assert.Equal(from.Select(static each => (float)(each / 3.0)), to);
    }

    /// <summary>A float is chosen by how two halves compare, which are floats of the compiler's own type then: there is nothing to convert between the two.</summary>
    [Fact]
    public void AFloatIsChosenByHalves()
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"

                define float @greater(ptr %p, ptr %q) {
                  %a = load half, ptr %p, align 2
                  %b = load half, ptr %q, align 2
                  %x = fpext half %a to float
                  %y = fpext half %b to float
                  %c = fcmp ogt half %a, %b
                  %s = select i1 %c, float %x, float %y
                  ret float %s
                }
                """), "halves.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        Assert.DoesNotContain("DoubleToSingle", MethodCode.CallsOf(program, "greater"));
        Half small = (Half)1.5f, large = (Half)2.25f;
        Assert.Equal(2.25f, program.Call<float>("greater", (nint)(&small), (nint)(&large)));
        Assert.Equal(2.25f, program.Call<float>("greater", (nint)(&large), (nint)(&small)));
    }
}
