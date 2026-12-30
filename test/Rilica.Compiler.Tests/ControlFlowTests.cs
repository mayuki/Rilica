using Rilica.IR;
using Rilica.Llvm;

namespace Rilica.Compiler.Tests;

public class ControlFlowTests
{
    private static Function Diamond() => ModuleLoader.Load("""
        define void @f(i1 %c) {
        entry:
          br i1 %c, label %left, label %right
        left:
          br label %right
        right:
          br i1 %c, label %left, label %done
        done:
          ret void
        }
        """u8, "diamond.ll").Functions.Single();

    [Fact]
    public void ReusesTheGraphAfterInstructionChangesAndInvalidatesItWhenEdgesChange()
    {
        var function = Diamond();
        var flow = new FunctionControlFlow(function);
        var before = flow.Dominators;
        var entry = function.Blocks[0];
        entry.Instructions.Insert(0, new Instruction { Type = new IntType { Bits = 32 }, Op = Opcode.Add, Parent = entry });
        Assert.Same(before, flow.Dominators);
        Assert.Same(before.Loops(), flow.Dominators.Loops());
        Assert.Empty(before.Loops());

        var branch = (BranchInst)entry.Terminator;
        entry.Instructions[^1] = new BranchInst
        {
            Type = branch.Type, Op = Opcode.Br, TrueTarget = function.Blocks[1], Parent = entry,
        };
        var after = flow.Dominators;
        Assert.NotSame(before, after);
        Assert.Equal(1, after[2]);
        Assert.Equal(1, Assert.Single(after.Loops()).Header);
    }

    [Fact]
    public void EdgeOrderAndBlockNumberingArePartOfTheGraph()
    {
        var function = Diamond();
        var flow = new FunctionControlFlow(function);
        var before = flow.Dominators;
        var entry = function.Blocks[0];
        var branch = (BranchInst)entry.Terminator;
        entry.Instructions[^1] = new BranchInst
        {
            Type = branch.Type, Op = Opcode.Br, Parent = entry,
            TrueTarget = branch.FalseTarget!, FalseTarget = branch.TrueTarget, Operands = branch.Operands,
        };
        var reversed = flow.Dominators;
        Assert.NotSame(before, reversed);
        Assert.Equal([2, 1], reversed.Successors[0]);

        function.SetBlocks([entry, function.Blocks[2], function.Blocks[1], function.Blocks[3]]);
        Assert.Equal([1, 2], flow.Dominators.Successors[0]);
        Assert.Equal(new Dominators(function).Order, flow.Dominators.Order);
        function.AddBlock(new BasicBlock { Type = new LabelType(), Instructions = { new Instruction { Type = new VoidType(), Op = Opcode.Ret } } });
        Assert.Equal(5, flow.Dominators.Successors.Length);
    }

    [Fact]
    public void DetectsInPlaceChangesToSwitchCases()
    {
        var function = ModuleLoader.Load("""
            define void @f(i32 %i) {
            entry:
              br label %head
            head:
              switch i32 %i, label %out [ i32 0, label %out ]
            loop:
              br label %head
            out:
              ret void
            }
            """u8, "switch.ll").Functions.Single();
        var flow = new FunctionControlFlow(function);
        var before = flow.Dominators;
        Assert.Equal([3], before.Successors[1]);
        ((SwitchInst)function.Blocks[1].Terminator).Cases[0].Target = function.Blocks[2];
        Assert.Equal([2, 3], flow.Dominators.Successors[1]);
        Assert.Equal(1, Assert.Single(flow.Dominators.Loops()).Header);
    }
}
