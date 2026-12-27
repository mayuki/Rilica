using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Has a program look for signals before each read of a variable that a handler may have written, where its C library has a
/// function for that. A system call calls the handlers of the signals that have come, and a loop that waits for what one of
/// them writes (<c>while (!stop) compute();</c>) makes none.
/// </summary>
/// <remarks>
/// C lets a handler write to a variable that is <c>volatile sig_atomic_t</c>, or to one that is atomic, and nothing else that
/// the program reads elsewhere. So those reads are where a program that is right notices a signal, and it was written to come
/// to one again and again. Any that is volatile or atomic is taken, as programs have such flags of other types too, and in
/// structures. An exchange reads it as well (<c>while (!atomic_exchange(&amp;come, 0))</c>). A variable of the function's own is
/// none, which C has volatile for the sake of <c>setjmp</c>.
/// </remarks>
internal static class SignalLooks
{
    /// <summary>The C library's function (<c>eng/musl/src/signal/sigaction.c</c>): a program without handlers does not have it.</summary>
    private const string Name = "__rilica_look_for_signals";

    public static void Run(IReadOnlyList<DefinedFunction> functions)
    {
        if (functions.FirstOrDefault(static target => target is { Name: Name, Type: { Return: VoidType, Params: [], IsVarArg: false } })?.Function is not { } look)
        {
            return;
        }

        var nothing = new VoidType();
        foreach (var function in functions.Select(static target => target.Function).Where(function => function != look))
        {
            foreach (var block in function.Blocks)
            {
                for (int i = 0; i < block.Instructions.Count; i++)
                {
                    var read = block.Instructions[i];
                    if (MayReadWhatAHandlerWrote(read))
                    {
                        block.Instructions.Insert(i++, new CallInst
                        {
                            Type = nothing,
                            Op = Opcode.Call,
                            FunctionType = look.FunctionType,
                            Callee = look,
                            Operands = [],
                            Parent = block,
                            Location = read.Location,
                        });
                    }
                }
            }
        }
    }

    private static bool MayReadWhatAHandlerWrote(Instruction read)
    {
        bool isShared = read switch
        {
            LoadInst load => (load.IsVolatile || load.Ordering != AtomicOrdering.NotAtomic) && load.Type is IntType { Bits: <= 64 } or PointerType,
            AtomicRMWInst or AtomicCmpXchgInst => true,
            _ => false,
        };
        if (!isShared)
        {
            return false;
        }

        var address = read.Operands[0];
        while (address is GetElementPtrInst step)
        {
            address = step.Operands[0];
        }

        return address is not AllocaInst;
    }
}
