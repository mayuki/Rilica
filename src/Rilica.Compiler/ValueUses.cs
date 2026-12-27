using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>The instructions of a function that use a value: as an operand, or as the function that a call calls.</summary>
internal static class ValueUses
{
    public static int CountOf(Function function, Value value) => function.Blocks.Sum(block => block.Instructions.Sum(user => CountOf(user, value)));

    public static int CountOf(Instruction user, Value value) =>
        user.Operands.Count(operand => operand == value) + (user is CallInst call && call.Callee == value ? 1 : 0);

    /// <summary>Has every instruction use another value in the place of one.</summary>
    public static void Replace(Function function, Value value, Value now)
    {
        foreach (var user in function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (Array.IndexOf(user.Operands, value) >= 0)
            {
                user.Operands = Array.ConvertAll(user.Operands, operand => operand == value ? now : operand);
            }

            if (user is CallInst call && call.Callee == value)
            {
                call.Callee = now;
            }
        }
    }
}
