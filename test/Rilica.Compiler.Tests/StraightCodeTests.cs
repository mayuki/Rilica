using System.Reflection.Metadata;
using Rilica.Compiler.Emit;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Which of a block's code is run every time the block is, whichever way it is left
/// (<see cref="ILBuilder.IsStraight"/>): what the compiler keeps for the code after it (the offset of a pointer) is
/// kept only where that is so.
/// </summary>
public class StraightCodeTests
{
    private readonly ILBuilder _il = new();

    private ILLabel Block()
    {
        var label = _il.DefineLabel();
        _il.MarkLabel(label);
        _il.BeginStretch();
        return label;
    }

    private void Jump(ILLabel target)
    {
        _il.LoadConstant(1);
        _il.Branch(ILOpCode.Brtrue, target);
    }

    [Fact]
    public void CodeIsStraightUntilItBranches()
    {
        Block();
        _il.LoadConstant(1);
        _il.Emit(ILOpCode.Pop);
        Assert.True(_il.IsStraight);
    }

    [Fact]
    public void WhatABranchJumpsOverIsNotStraightAndWhatFollowsItsTargetIs()
    {
        Block();
        var skip = _il.DefineLabel();
        Jump(skip);
        Assert.False(_il.IsStraight);
        _il.MarkLabel(skip);
        Assert.True(_il.IsStraight);
    }

    [Fact]
    public void BranchesOverOneAnotherAreStraightAfterTheLastTarget()
    {
        // if ... else ...: the code of each half is jumped over by a branch
        Block();
        var otherwise = _il.DefineLabel();
        var end = _il.DefineLabel();
        Jump(otherwise);
        _il.Branch(ILOpCode.Br, end);
        _il.MarkLabel(otherwise);
        Assert.False(_il.IsStraight);
        _il.MarkLabel(end);
        Assert.True(_il.IsStraight);
    }

    [Fact]
    public void ALoopInsideTheBlockLeavesItStraight()
    {
        Block();
        var again = _il.DefineLabel();
        _il.MarkLabel(again);
        Jump(again);
        Assert.True(_il.IsStraight);
    }

    [Fact]
    public void NothingIsStraightAfterABranchOutOfTheBlock()
    {
        // To a block that comes later, and to one that came before: what follows is not run on that way out
        var before = Block();
        var after = _il.DefineLabel();
        Block();
        Jump(after);
        Assert.False(_il.IsStraight);

        Block();
        Jump(before);
        Assert.False(_il.IsStraight);

        // A block that goes around to its own start leaves itself as well
        var self = Block();
        Jump(self);
        Assert.False(_il.IsStraight);
    }

    [Fact]
    public void ABlockBeginsStraightWhateverTheOneBeforeLeftOpen()
    {
        Block();
        var later = _il.DefineLabel();
        Jump(later);
        Block();
        Assert.True(_il.IsStraight);
    }

    [Fact]
    public void ASwitchBranchesToAllItsTargets()
    {
        Block();
        var first = _il.DefineLabel();
        var second = _il.DefineLabel();
        _il.LoadConstant(0);
        _il.Switch([first, second]);
        _il.MarkLabel(first);
        Assert.False(_il.IsStraight);
        _il.MarkLabel(second);
        Assert.True(_il.IsStraight);
    }
}
