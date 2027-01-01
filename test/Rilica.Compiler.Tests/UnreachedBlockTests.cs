using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Blocks that nothing leads to (<c>UnreachedBlocks</c>). In one a value may be computed from itself, which kept passes busy without end that follow a
/// value to what it is computed from or to what takes it.
/// </summary>
public class UnreachedBlockTests
{
    private static CompiledProgram Build(string code) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        declare <16 x i16> @llvm.abs.v16i16(<16 x i16>, i1)
        declare i32 @llvm.vector.reduce.add.v16i32(<16 x i32>)

        {{code}}
        """), "unreached.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    [Fact]
    public void ANumberThatIsAddedToItself()
    {
        using var program = Build("""
            define i32 @run(ptr %p, ptr %q, i32 %s) {
              ret i32 %s
            lost:
              %a = load <16 x i8>, ptr %p, align 1
              %b = load <16 x i8>, ptr %q, align 1
              %x = zext <16 x i8> %a to <16 x i16>
              %y = zext <16 x i8> %b to <16 x i16>
              %d = sub <16 x i16> %x, %y
              %f = call <16 x i16> @llvm.abs.v16i16(<16 x i16> %d, i1 false)
              %v = zext <16 x i16> %f to <16 x i32>
              %r = call i32 @llvm.vector.reduce.add.v16i32(<16 x i32> %v)
              %r1 = call i32 @llvm.vector.reduce.add.v16i32(<16 x i32> %v)
              %w = add i32 %r, %r1
              %t = add i32 %u, %w
              %u = add i32 %t, %s
              ret i32 %u
            }
            """);
        Assert.Equal(5, program.Call("run", (nint)0, (nint)0, 5));
    }

    [Fact]
    public void AnAddressThatIsComputedFromItself()
    {
        using var program = Build("""
            define i64 @run(ptr %p, i64 %i) {
              ret i64 %i
            lost:
              %q = getelementptr i64, ptr %q, i64 %i
              %v = load volatile i64, ptr %q, align 8
              store i64 %v, ptr %q, align 8
              br label %lost
            }
            """);
        Assert.Equal(7L, program.Call("run", (nint)0, 7L));
    }

    /// <summary>What a call is given that has the caller's place is looked at before any function is compiled.</summary>
    [Fact]
    public void ACallInTheCallersPlace()
    {
        using var program = Build("""
            define internal i64 @other(ptr %p) noinline {
              %v = load i64, ptr %p, align 8
              ret i64 %v
            }

            define i64 @run(ptr %p) {
              ret i64 9
            lost:
              %q = getelementptr i8, ptr %q, i64 8
              %s = musttail call i64 @other(ptr %q)
              ret i64 %s
            }
            """);
        Assert.Equal(9L, program.Call("run", (nint)0));
    }

    /// <summary>A phi of a block that is reached has no value any more for a way from one that is not.</summary>
    [Fact]
    public void AWayFromNowhere()
    {
        using var program = Build("""
            define i32 @run(i32 %a) {
            entry:
              %c = icmp eq i32 %a, 0
              br i1 %c, label %one, label %end
            lost:
              %n = add i32 %n, 1
              %d = icmp eq i32 %n, 9
              br i1 %d, label %end, label %last
            one:
              br label %end
            last:
              switch i32 %n, label %end [
                i32 1, label %end
                i32 2, label %lost
              ]
            end:
              %r = phi i32 [ %n, %lost ], [ 3, %entry ], [ 0, %last ], [ 4, %one ], [ 0, %last ]
              %s = add i32 %r, %a
              ret i32 %s
            }
            """);
        Assert.Equal(4, program.Call("run", 0));
        Assert.Equal(8, program.Call("run", 5));
    }

    /// <summary>What only such a block hands on to a phi is not computed.</summary>
    [Fact]
    public void AValueThatOnlyNowhereTakes()
    {
        using var program = Build("""
            define i64 @run(i64 %a, i64 %b) {
              %c = icmp slt i64 %a, %b
              %v = mul i64 %a, %b
              br i1 %c, label %one, label %end
            one:
              br label %end
            lost:
              br label %end
            end:
              %r = phi i64 [ %a, %0 ], [ %b, %one ], [ %v, %lost ]
              ret i64 %r
            }
            """);
        Assert.DoesNotContain(OpCodes.Mul, MethodCode.Of(program, "run"));
        Assert.Equal(7L, program.Call("run", 3L, 7L));
        Assert.Equal(7L, program.Call("run", 7L, 5L));
    }

    /// <summary>Differences of bytes at such an address, whose neighbours are looked for.</summary>
    [Fact]
    public void RowsAtAnAddressThatIsComputedFromItself()
    {
        using var program = Build("""
            define i32 @run(ptr %p, i32 %i) {
              ret i32 %i
            lost:
              %q = getelementptr i8, ptr %r, i64 4
              %r = getelementptr i8, ptr %q, i64 4
              %a = load <4 x i8>, ptr %q, align 1
              %b = load <4 x i8>, ptr %r, align 1
              %x = zext <4 x i8> %a to <4 x i32>
              %y = zext <4 x i8> %b to <4 x i32>
              %d = sub <4 x i32> %x, %y
              store volatile <4 x i32> %d, ptr %p, align 4
              br label %lost
            }
            """);
        Assert.Equal(7, program.Call("run", (nint)0, 7));
    }
}
