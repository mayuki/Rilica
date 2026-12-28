using System.Text;
using Rilica.IR;
using Rilica.Llvm;

namespace Rilica.Compiler.Tests;

/// <summary>
/// That what a landing pad needs is computed where it is entered from (<c>WaysToPads</c>), whatever the rewritings have put behind the
/// call: here a test puts it there.
/// </summary>
public class WaysToPadsTests
{
    /// <summary>
    /// A function whose block <c>entry</c> has a call with a landing pad. The way on goes round once more, or to <c>end</c>, where the
    /// one from the pad goes too.
    /// </summary>
    private static Function Read()
    {
        var function = ModuleLoader.Load(Encoding.UTF8.GetBytes(
            """
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            declare i32 @personality(...)
            declare i64 @callee(i64)
            define i64 @f(i64 %a, ptr %p) personality ptr @personality {
              br label %entry
            entry:
              %i = phi i64 [ 0, %0 ], [ %next, %normal ]
              %r = invoke i64 @callee(i64 %i) to label %normal unwind label %pad
            normal:
              %next = add i64 %i, %r
              %again = icmp ult i64 %next, 10
              br i1 %again, label %entry, label %end
            pad:
              %l = landingpad { ptr, i32 } cleanup
              %x = add i64 %a, 1
              br label %end
            end:
              %s = phi i64 [ %next, %normal ], [ %x, %pad ]
              ret i64 %s
            }
            """), "ways.ll").Functions.Single(static function => function.Name == "f");

        // (the names of values are not read)
        string[] names = ["i", "r", "next", "again", "l", "x", "s"];
        var values = function.Blocks.SelectMany(static block => block.Instructions)
            .Where(static instruction => instruction.Type is not VoidType && instruction is not CallInst { Callee: Function { IsIntrinsic: true } });
        foreach (var (value, name) in values.Zip(names))
        {
            value.Name = name;
        }

        return function;
    }

    private static readonly IntType s_long = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };

    private static BasicBlock BlockOfCall(Function function) => function.Blocks.Single(static block => block.Terminator is BranchInst { IsOfLanding: true });

    private static Instruction Named(Function function, string name) =>
        function.Blocks.SelectMany(static block => block.Instructions).Single(instruction => instruction.Name == name);

    /// <summary>Puts an instruction in front of the last one of a block, as a rewriting does.</summary>
    private static T AtEndOf<T>(BasicBlock block, T instruction) where T : Instruction
    {
        instruction.Parent = block;
        block.Instructions.Insert(block.Instructions.Count - (block.Terminator is BranchInst { IsOfLanding: true } ? 2 : 1), instruction);
        return instruction;
    }

    private static Instruction Sum(Value left, Value right) => new() { Type = s_long, Op = Opcode.Add, Operands = [left, right] };

    private static int PlaceOf(Instruction instruction) => instruction.Parent.Instructions.IndexOf(instruction);

    private static int PlaceOfBegin(Function function) =>
        BlockOfCall(function).Instructions.FindIndex(static instruction => instruction is CallInst { IntrinsicName: Unwinding.Begin });

    [Fact]
    public void WhatNothingWasPutInHasNoBlock()
    {
        var function = Read();
        string[] before = [.. function.Blocks.SelectMany(static block => block.Instructions).Select(static instruction => $"{instruction.Op} {instruction.Name}")];
        WaysToPads.Divide(function)!.Join();
        Assert.Equal(before, function.Blocks.SelectMany(static block => block.Instructions).Select(static instruction => $"{instruction.Op} {instruction.Name}"));
        Assert.Equal(Enumerable.Range(0, function.Blocks.Count), function.Blocks.Select(static block => block.Index));
    }

    [Fact]
    public void WhatThePadNeedsIsMovedInFrontOfTheCallWithWhatThatNeeds()
    {
        var function = Read();
        var ways = WaysToPads.Divide(function)!;
        var block = BlockOfCall(function);
        var (counted, result) = (Named(function, "i"), Named(function, "r"));
        var first = AtEndOf(block, Sum(counted, counted));
        var second = AtEndOf(block, Sum(first, function.Arguments[0]));
        var ofResult = AtEndOf(block, Sum(second, result));
        Named(function, "x").Operands[0] = second;
        Named(function, "next").Operands[1] = ofResult;
        ways.Join();

        int begin = PlaceOfBegin(function);
        Assert.Equal((begin - 2, begin - 1), (PlaceOf(first), PlaceOf(second)));
        Assert.InRange(PlaceOf(ofResult), PlaceOf(result) + 1, block.Instructions.Count - 3);
    }

    [Fact]
    public void WhatOnlyTheOtherWayNeedsStays()
    {
        // (also where that way comes round to the call again, whose pad leads to the same place)
        var function = Read();
        var ways = WaysToPads.Divide(function)!;
        var added = AtEndOf(BlockOfCall(function), Sum(Named(function, "i"), function.Arguments[0]));
        Named(function, "next").Operands[0] = added;
        ways.Join();
        Assert.True(PlaceOf(added) > PlaceOf(Named(function, "r")));
    }

    [Fact]
    public void WhatAPhiOfThePadTakesIsForThePad()
    {
        var function = Read();
        var ways = WaysToPads.Divide(function)!;
        var block = BlockOfCall(function);
        var added = AtEndOf(block, Sum(Named(function, "i"), function.Arguments[0]));
        var pad = Named(function, "x").Parent;
        var phi = new PhiInst { Type = s_long, Op = Opcode.Phi, Operands = [added], IncomingBlocks = [block], Parent = pad };
        pad.Instructions.Insert(0, phi);
        Named(function, "x").Operands[0] = phi;
        ways.Join();
        Assert.Equal(PlaceOfBegin(function) - 1, PlaceOf(added));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatCannotBeMovedIsAnError(bool isOfTheResult)
    {
        // What a load gives may be another thing before the call, and what the call gives is not there
        var function = Read();
        var ways = WaysToPads.Divide(function)!;
        var block = BlockOfCall(function);
        Named(function, "x").Operands[0] = AtEndOf(
            block, isOfTheResult ? Sum(Named(function, "r"), Named(function, "i")) : new LoadInst { Type = s_long, Op = Opcode.Load, Align = 8, Operands = [function.Arguments[1]] });
        Assert.Contains("landing pad", Assert.Throws<CompileException>(ways.Join).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AWayKeepsItsBlockWhereItsPadEndsWithASwitch()
    {
        var function = ModuleLoader.Load(Encoding.UTF8.GetBytes(
            """
            target triple = "aarch64-unknown-linux-musl"
            declare i32 @personality(...)
            declare void @callee(i32)
            define i32 @f(i32 %a) personality ptr @personality {
              invoke void @callee(i32 1) to label %second unwind label %pad
            second:
              invoke void @callee(i32 2) to label %end unwind label %pad
            pad:
              %from = phi i32 [ 1, %0 ], [ %a, %second ]
              %l = landingpad { ptr, i32 } catch ptr null
              switch i32 %from, label %end [ i32 1, label %one
                                             i32 2, label %two ]
            one:
              ret i32 11
            two:
              ret i32 12
            end:
              ret i32 0
            }
            """), "switch.ll").Functions.Single(static function => function.Name == "f");
        var ways = WaysToPads.Divide(function)!;
        WaysToSwitches.Run(function);
        var calls = function.Blocks.Where(static block => block.Terminator is BranchInst { IsOfLanding: true }).ToArray();
        Assert.All(calls, static block => Assert.IsType<BranchInst>(Assert.Single(((BranchInst)block.Terminator).TrueTarget.Instructions)));

        ways.Join();
        Assert.Single(calls.Select(static block => ((BranchInst)block.Terminator).TrueTarget).Distinct());
    }

    [Fact]
    public void AFunctionWithoutPadsIsLeftAlone()
    {
        var function = Read();
        function.SetBlocks([Named(function, "s").Parent]);
        Assert.Null(WaysToPads.Divide(function));
    }
}
