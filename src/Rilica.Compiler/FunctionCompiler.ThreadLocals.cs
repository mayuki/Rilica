using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <content>
/// The thread-local variables of a program that any thread may call. The thread's own are asked for once in a run of the
/// function, which one thread runs from its start to its end: where the first of its uses may be, but not in a loop. To
/// ask is a call on some systems, and what a loop asks for the JIT does not move out of it; and many a function has such
/// a variable only on a way that is seldom taken, as one with a last error.
/// </content>
internal sealed partial class FunctionCompiler
{
    /// <summary>The block that asks for the thread's variables when it begins; -1 where the function has none.</summary>
    private int _threadLocalsBlock = -1;

    private int _threadLocalsLocal = -1;
    private Dominators? _dominators;

    /// <summary>Whether <see cref="_threadLocalsLocal"/> has its value in the block that is emitted.</summary>
    private bool _hasThreadLocals;

    /// <summary>Finds the block, once it is known which instructions there are code of.</summary>
    private void PlanThreadLocals()
    {
        if (_module.ThreadLocals is null)
        {
            return;
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (IsDead(instruction))
                {
                    continue;
                }

                for (int i = 0; i < instruction.Operands.Length; i++)
                {
                    if (instruction.Operands[i] is Constant constant && HasThreadLocal(constant))
                    {
                        // (what a phi takes is made at the end of the block it comes from)
                        AddThreadLocalUse(instruction is PhiInst phi ? phi.IncomingBlocks[i] : block);
                    }
                }
            }
        }

        if (_threadLocalsBlock < 0)
        {
            return;
        }

        _threadLocalsLocal = NewLocal(CilType.Ptr);
        while (_threadLocalsBlock != 0 && (IsSplit || _dominators!.IsInLoop(_threadLocalsBlock)))
        {
            _threadLocalsBlock = _dominators![_threadLocalsBlock];
        }
    }

    private void AddThreadLocalUse(BasicBlock block)
    {
        _dominators ??= new Dominators(_function);
        if (_dominators[block.Index] >= 0)
        {
            _threadLocalsBlock = _threadLocalsBlock < 0 ? block.Index : _dominators.Common(_threadLocalsBlock, block.Index);
        }
    }

    private static bool HasThreadLocal(Constant constant) => constant switch
    {
        GlobalValue global => (global.Resolved ?? global) switch
        {
            GlobalVariable variable => variable.IsThreadLocal,
            GlobalAlias alias => HasThreadLocal(alias.Aliasee),
            _ => false,
        },
        ConstantExpr expression => Array.Exists(expression.Operands, HasThreadLocal),
        ConstantAggregate aggregate => Array.Exists(aggregate.Elements, HasThreadLocal),
        _ => false,
    };

    /// <summary>Begins a block: asks for the thread's variables, if it is the one that does.</summary>
    private void BeginThreadLocals(BasicBlock block)
    {
        if (_threadLocalsBlock < 0)
        {
            return;
        }

        if (block.Index == _threadLocalsBlock)
        {
            AskForThreadLocals();
            _il.StoreLocal(_threadLocalsLocal);
        }

        _hasThreadLocals = _dominators!.IsDominatedBy(block.Index, _threadLocalsBlock);
    }

    /// <summary>Pushes the place of the thread's variables.</summary>
    private void EmitThreadLocals()
    {
        if (_hasThreadLocals)
        {
            _il.LoadLocal(_threadLocalsLocal);
        }
        else
        {
            // (code of an instruction that is not where the instruction was)
            AskForThreadLocals();
        }
    }

    private void AskForThreadLocals()
    {
        if (_module.HasStateArgument)
        {
            EmitLoadState(_module.ThreadLocalsField);
        }
        else
        {
            _il.EmitToken(ILOpCode.Call, _module.ThreadLocalsGetter, 0, 1);
        }
    }

    /// <summary>
    /// Pushes what an address in the program's data is counted from, and gives the offset from there: the place of the
    /// data, or for a thread-local variable that of the thread's own.
    /// </summary>
    private long EmitBase(LinkedValue address)
    {
        long offset = (long)(ulong)address.Number;
        if (address.IsThreadLocal && _module.ThreadLocals is { } threadLocals)
        {
            EmitThreadLocals();
            return offset - threadLocals.Address;
        }

        _il.LoadLocal(MemoryLocal);
        return offset;
    }
}
