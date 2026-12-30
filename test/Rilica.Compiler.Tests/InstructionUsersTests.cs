using Rilica.IR;
using Rilica.Llvm;

namespace Rilica.Compiler.Tests;

public class InstructionUsersTests
{
    [Fact]
    public void CountsRepeatedOperandsAndKeepsNewCopiesSeparate()
    {
        var function = ModuleLoader.Load("""
            define i32 @f(i32 %n) {
              %x = add i32 %n, 1
              %y = mul i32 %x, %x
              ret i32 %y
            }
            """u8, "uses.ll").Functions.Single();
        var block = function.Blocks[0];
        var x = block.Instructions[0];
        var y = block.Instructions[1];
        var users = new InstructionUsers(function);
        users.Add(x, y);
        Assert.True(users.HasSingleLocalUse(x));
        users.Add(x, y);
        Assert.False(users.HasSingleLocalUse(x));
        var uses = users.Get(x)!;
        Assert.Equal([y, y], uses);
        uses.Remove(y);
        Assert.True(users.HasSingleLocalUse(x));

        var copy = new Instruction { Op = x.Op, Type = x.Type, Parent = block, Operands = x.Operands };
        users.Add(copy, block.Terminator);
        users.Add(function.Arguments[0], copy);
        Assert.Same(y, Assert.Single(users.Get(x)!));
        Assert.Same(block.Terminator, Assert.Single(users.Get(copy)!));
        Assert.Same(copy, Assert.Single(users.Get(function.Arguments[0])!));

        block.Instructions.Insert(0, copy);
        var next = new InstructionUsers(function);
        next.Add(copy, x);
        Assert.Null(next.Get(x));
        Assert.Same(x, Assert.Single(next.Get(copy)!));
    }
}
