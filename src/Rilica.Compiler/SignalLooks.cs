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
/// to one again and again. Any that is volatile or atomic is taken, whatever its type, as programs have such flags of other
/// types too, and in structures. An exchange reads it as well (<c>while (!atomic_exchange(&amp;come, 0))</c>). A variable of
/// the function's own is none as long as nobody else can have its address: C has such a one volatile for the sake of
/// <c>setjmp</c>.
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
            HashSet<AllocaInst>? reachable = null;
            foreach (var block in function.Blocks)
            {
                for (int i = 0; i < block.Instructions.Count; i++)
                {
                    var read = block.Instructions[i];
                    if (AddressRead(read) is { } address &&
                        (BaseOf(address) is not AllocaInst variable || (reachable ??= FindReachable(function)).Contains(variable)))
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

    /// <summary>The address that a volatile or atomic instruction reads from, or null for any other.</summary>
    private static Value? AddressRead(Instruction instruction) => instruction switch
    {
        LoadInst load when load.IsVolatile || load.Ordering != AtomicOrdering.NotAtomic => load.Operands[0],
        AtomicRMWInst or AtomicCmpXchgInst => instruction.Operands[0],

        // (a structure that is volatile is copied so as a whole)
        CallInst { IntrinsicName: { } name, Operands: [_, var from, _, ConstantInt { IsZero: false }] }
            when name.StartsWith("llvm.memcpy.", StringComparison.Ordinal) => from,
        _ => null,
    };

    private static Value BaseOf(Value address)
    {
        while (address is GetElementPtrInst step)
        {
            address = step.Operands[0];
        }

        return address;
    }

    /// <summary>
    /// The variables of a function's own whose addresses go anywhere but into what reads and writes them there: a handler may
    /// find such a one through what they were given to.
    /// </summary>
    private static HashSet<AllocaInst> FindReachable(Function function)
    {
        var reachable = new HashSet<AllocaInst>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            for (int i = 0; i < instruction.Operands.Length; i++)
            {
                if (BaseOf(instruction.Operands[i]) is AllocaInst variable && !IsKept(instruction, i))
                {
                    reachable.Add(variable);
                }
            }
        }

        return reachable;
    }

    /// <summary>Whether an address that is an operand of an instruction is known to nobody else by that.</summary>
    private static bool IsKept(Instruction instruction, int operand) => instruction switch
    {
        LoadInst or ICmpInst => true,
        GetElementPtrInst or AtomicRMWInst or AtomicCmpXchgInst => operand == 0,
        StoreInst => operand == 1,
        CallInst { IntrinsicName: not null, Type: VoidType } => true, // the copies, and where the variable begins and ends
        _ => false,
    };
}
