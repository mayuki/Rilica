using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Has functions that give two integers or pointers return them in registers, and not in memory of their callers (<see cref="Aggregates.ReturnsInMemory"/>).
/// </summary>
/// <remarks>
/// <para>AArch64 returns a structure of up to 16 bytes in two registers: a value of QuickJS, a slice of Rust, what <c>ldiv</c> gives. CIL returns one value,
/// so a function stored them where its caller said, which then loaded them: what is computed next waits for that, and the address takes a register in the function.
/// .NET returns a structure of 16 bytes in two registers as well (but for Windows on x64). <see cref="UInt128"/> is one, and the compiler has integers of 128
/// bits already, so the two are the halves of such an integer.</para>
/// <para>Only what this program alone calls, and by its name, can return something else than it says: no function that a pointer may be to, that is
/// exported, or that machine code calls.</para>
/// </remarks>
internal static class ResultsInRegisters
{
    /// <summary>Changes the type of all functions that can return their result so, and gives how many there are.</summary>
    public static int Run(LinkedProgram program, Aggregates aggregates, List<DefinedFunction> functions)
    {
        var found = new HashSet<Function>(
            functions.Where(target => IsOfTwoWords(target.Type.Return, aggregates) && !target.Function.TakesRegisters).Select(static target => target.Function),
            ReferenceEqualityComparer.Instance);
        if (found.Count == 0)
        {
            return 0;
        }

        foreach (var target in program.Table.Concat(program.FunctionExports.Select(static export => export.Target)))
        {
            Leave((target as DefinedFunction)?.Function);
        }

        foreach (var (function, call) in functions.SelectMany(static target => target.Function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>().Select(call => (target.Function, call))))
        {
            Leave(call.ForMachineCode);
            var callee = (call.Callee switch
            {
                Function named => program.ResolveFunction(named),
                GlobalAlias alias => program.ResolveFunction(alias),
                _ => null,
            } as DefinedFunction)?.Function;

            // (a tail call leaves its result where this function's is to be, and a call of another type takes something else)
            if (call.IsMustTail)
            {
                Leave(callee);
                Leave(function);
            }
            else if (callee is not null && found.Contains(callee) && !call.Type.IsVoid && !IsSame(call.Type, callee.FunctionType.Return, aggregates))
            {
                Leave(callee);
            }
        }

        foreach (var function in found)
        {
            var type = function.FunctionType;
            function.FunctionType = new FunctionType { Return = FunctionLowering.IntegerOf(128), Params = type.Params, IsVarArg = type.IsVarArg };
        }

        return found.Count;

        void Leave(Function? function)
        {
            if (function is not null)
            {
                found.Remove(function);
            }
        }
    }

    /// <summary>Whether a function returns a value of a type as one integer (<see cref="Run"/>).</summary>
    public static bool IsJoined(FunctionType function, IRType value) => function.Return is IntType { Bits: 128 } && value is StructType or ArrayType;

    private static bool IsOfTwoWords(IRType type, Aggregates aggregates) =>
        type is StructType or ArrayType && aggregates.LeavesOf(type) is [{ Type: PointerType or IntType { Bits: <= 64 } }, { Type: PointerType or IntType { Bits: <= 64 } }];

    private static bool IsSame(IRType type, IRType other, Aggregates aggregates) =>
        IsOfTwoWords(type, aggregates) && aggregates.LeavesOf(type).Select(static part => part.Type.ToString()).SequenceEqual(aggregates.LeavesOf(other).Select(static part => part.Type.ToString()));
}
