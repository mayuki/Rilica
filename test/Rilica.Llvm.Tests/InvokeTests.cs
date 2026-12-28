using System.Text;
using Rilica.IR;

namespace Rilica.Llvm.Tests;

/// <summary>
/// How LLVM's instructions for the exceptions of a language (C++'s <c>throw</c>, a panic of Rust's) are read: a call that an
/// exception may come out of is an ordinary call between two marks and a branch (<see cref="Unwinding"/>).
/// </summary>
public class InvokeTests
{
    private static Function Read(string function) => Assert.Single(
        ModuleLoader.Load(
            Encoding.UTF8.GetBytes(
                $$"""
                target triple = "aarch64-unknown-linux-musl"

                @one = external constant ptr
                @other = external constant ptr
                declare i32 @__gxx_personality_v0(...)
                declare i32 @callee(i32) nounwind
                declare void @use(i32)
                declare i32 @llvm.eh.typeid.for.p0(ptr)

                {{function}}
                """),
            "input.ll").Functions,
        static f => f.Name == "f");

    [Fact]
    public void ReadsAnInvokeAsItsCallAndABranchOnWhetherAnExceptionCameOutOfIt()
    {
        var f = Read(
            """
            define i32 @f(i32 %x) personality ptr @__gxx_personality_v0 {
            entry:
              %y = add i32 %x, 1
              %r = invoke i32 @callee(i32 signext %y) to label %normal unwind label %pad
            normal:
              ret i32 %r
            pad:
              %p = landingpad { ptr, i32 } cleanup
              resume { ptr, i32 } %p
            }
            """);

        var entry = f.Blocks[0];
        Assert.Equal([Opcode.Add, Opcode.Call, Opcode.Call, Opcode.Call, Opcode.Br], entry.Instructions.Select(static i => i.Op));
        var begin = Assert.IsType<CallInst>(entry.Instructions[1]);
        Assert.Equal(Unwinding.Begin, begin.IntrinsicName);
        Assert.True(begin.Type.IsVoid);

        var call = Assert.IsType<CallInst>(entry.Instructions[2]);
        Assert.Equal("callee", Assert.IsType<Function>(call.Callee).Name);
        Assert.Same(entry.Instructions[0], Assert.Single(call.Operands));
        Assert.True(Assert.Single(call.ArgumentAttributes).SignExtend);
        Assert.Same(call, Assert.Single(f.Blocks[1].Terminator.Operands));

        var landed = Assert.IsType<CallInst>(entry.Instructions[3]);
        Assert.Equal(Unwinding.Landed, landed.IntrinsicName);
        Assert.Equal(1, landed.Type.IntegerBits);

        // An exception is the seldom way
        var branch = Assert.IsType<BranchInst>(entry.Terminator);
        Assert.Same(landed, Assert.Single(branch.Operands));
        Assert.Same(f.Blocks[2], branch.TrueTarget);
        Assert.Same(f.Blocks[1], branch.FalseTarget);
        Assert.True(branch.FalseWeight > 1000 * branch.TrueWeight && branch.TrueWeight > 0);

        // Every instruction has its place in the function
        Assert.Equal(Enumerable.Range(0, 8), f.Blocks.SelectMany(static b => b.Instructions).Select(static i => i.Id));
        Assert.All(f.Blocks, static block => Assert.All(block.Instructions, i => Assert.Same(block, i.Parent)));
    }

    [Fact]
    public void APhiHasAValueForTheBlockOfTheInvoke()
    {
        var f = Read(
            """
            define i32 @f(i32 %x) personality ptr @__gxx_personality_v0 {
            entry:
              %r = invoke i32 @callee(i32 %x) to label %again unwind label %pad
            again:
              %s = invoke i32 @callee(i32 %r) to label %normal unwind label %pad
            normal:
              %n = phi i32 [ %s, %again ]
              ret i32 %n
            pad:
              %v = phi i32 [ %x, %entry ], [ %r, %again ]
              %p = landingpad { ptr, i32 } cleanup
              call void @use(i32 %v)
              resume { ptr, i32 } %p
            }
            """);

        var phi = Assert.IsType<PhiInst>(f.Blocks[3].Instructions[0]);
        Assert.Equal([f.Blocks[0], f.Blocks[1]], phi.IncomingBlocks);
        Assert.Same(f.Arguments[0], phi.Operands[0]);
        Assert.Same(f.Blocks[0].Instructions[1], phi.Operands[1]);
        Assert.Same(f.Blocks[1].Instructions[1], Assert.Single(f.Blocks[2].Instructions[0].Operands));
        Assert.Equal(Opcode.LandingPad, f.Blocks[3].Instructions[1].Op);
    }

    [Fact]
    public void ReadsWhatALandingPadTakes()
    {
        var f = Read(
            """
            define void @f(i32 %x) personality ptr @__gxx_personality_v0 {
            entry:
              %r = invoke i32 @callee(i32 %x) to label %normal unwind label %pad
            normal:
              %s = invoke i32 @callee(i32 %x) to label %end unwind label %last
            end:
              ret void
            pad:
              %p = landingpad { ptr, i32 }
                  cleanup
                  catch ptr @one
                  filter [2 x ptr] [ptr @one, ptr @other]
                  catch ptr null
              %which = extractvalue { ptr, i32 } %p, 1
              %id = call i32 @llvm.eh.typeid.for.p0(ptr @one)
              %same = icmp eq i32 %which, %id
              br i1 %same, label %end, label %on
            on:
              resume { ptr, i32 } %p
            last:
              %q = landingpad { ptr, i32 } filter [0 x ptr] zeroinitializer
              unreachable
            }
            """);

        var pad = Assert.IsType<LandingPadInst>(f.Blocks[3].Instructions[0]);
        Assert.Equal("__gxx_personality_v0", Assert.IsType<Function>(f.Personality).Name);
        Assert.True(pad.IsCleanup);
        Assert.Equal(2, Assert.IsType<StructType>(pad.Type).Elements.Length);
        Assert.Equal(3, pad.Operands.Length);
        Assert.Equal("one", Assert.IsType<GlobalVariable>(pad.Operands[0]).Name);
        Assert.Equal(["one", "other"], Assert.IsType<ConstantAggregate>(pad.Operands[1]).Elements.Select(static type => type.Name));
        Assert.IsType<ConstantNull>(pad.Operands[2]);

        // The exception goes on with what the pad was given
        var resume = f.Blocks[4].Terminator;
        Assert.Equal(Opcode.Resume, resume.Op);
        Assert.Same(pad, Assert.Single(resume.Operands));

        var last = Assert.IsType<LandingPadInst>(f.Blocks[5].Instructions[0]);
        Assert.False(last.IsCleanup);
        Assert.Equal(0, Assert.IsType<ArrayType>(Assert.Single(last.Operands).Type).Count);
    }

    [Fact]
    public void ReadsWhatAFunctionSaysOfExceptions()
    {
        var f = Read(
            """
            define i32 @f(i32 %x) personality ptr @__gxx_personality_v0 {
              %r = call i32 @callee(i32 %x)
              ret i32 %r
            }
            """);

        // (it has no landing pad to ask it about)
        Assert.Null(f.Personality);
        Assert.False(f.IsNoUnwind);
        var callee = Assert.Single(f.Parent.Functions, static g => g.Name == "callee");
        Assert.True(callee.IsNoUnwind);
    }

    [Fact]
    public void AnInvokeIsNoTailCall()
    {
        // (what follows it is run after it, whatever a `tail` before it would say of a call)
        var f = Read(
            """
            define i32 @f(ptr %pointer) personality ptr @__gxx_personality_v0 {
              %r = invoke i32 %pointer(i32 1) to label %normal unwind label %pad
            normal:
              ret i32 %r
            pad:
              %p = landingpad { ptr, i32 } catch ptr null
              ret i32 0
            }
            """);

        var call = Assert.IsType<CallInst>(f.Blocks[0].Instructions[1]);
        Assert.Same(f.Arguments[0], call.Callee);
        Assert.False(call.IsTailCall);
        Assert.False(call.IsMustTail);
    }

    [Fact]
    public void ThePadsOfOtherSystemsAreNotRead()
    {
        // WebAssembly's own exceptions, and those of Windows
        var f = Read(
            """
            define void @f(i32 %x) personality ptr @__gxx_personality_v0 {
            entry:
              %r = invoke i32 @callee(i32 %x) to label %normal unwind label %dispatch
            normal:
              ret void
            dispatch:
              %switch = catchswitch within none [label %start] unwind to caller
            start:
              %p = catchpad within %switch [ptr null]
              catchret from %p to label %normal
            }
            """);

        Assert.Equal(
            ["LLVMCatchSwitch", "LLVMCatchPad", "LLVMCatchRet"],
            f.Blocks.SelectMany(static b => b.Instructions).OfType<UnsupportedInst>().Select(static i => i.Description));
    }
}
