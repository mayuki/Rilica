using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// The arguments and the results of a program's functions that may be made of a comparison or of a remainder, which Arm64 computes with the flags of the
/// processor.
/// </summary>
/// <remarks>
/// The JIT inlines one function into another, and has the caller's computation in the place of an argument then, or the callee's in the place of a call.
/// Neither is seen in the method that stores the value, and a store of such a value needs care (<see cref="Emit.ILBuilder.MayReadFlags"/>). To take
/// care of every argument and result costs up to 1.8% of the instructions that a program runs, to take care of these a third of that.
/// </remarks>
internal sealed class ComparedValues
{
    /// <summary>How many instructions a value is followed through. One made of more is taken for one of a comparison.</summary>
    private const int MostInstructions = 64;

    // An argument, or the function itself for what it returns
    private readonly HashSet<Value> _compared = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Value, List<Value>> _madeOf = new(ReferenceEqualityComparer.Instance);
    private readonly LinkedProgram _program;
    private readonly Func<CallInst, DefinedFunction[]?> _calleesOf;

    private ComparedValues(LinkedProgram program, Func<CallInst, DefinedFunction[]?> calleesOf) => (_program, _calleesOf) = (program, calleesOf);

    /// <param name="calleesOf">What a call through a pointer calls, where that is known.</param>
    public static ComparedValues Of(LinkedProgram program, IEnumerable<Function> functions, Func<CallInst, DefinedFunction[]?> calleesOf)
    {
        var values = new ComparedValues(program, calleesOf);
        foreach (var function in functions)
        {
            foreach (var block in function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction is CallInst call)
                    {
                        foreach (var callee in values.CalleesOf(call))
                        {
                            for (int i = 0; i < Math.Min(call.Operands.Length, callee.Arguments.Length); i++)
                            {
                                values.Add(call.Operands[i], callee.Arguments[i]);
                            }
                        }
                    }
                    else if (instruction is { Op: Opcode.Ret, Operands: [var result] })
                    {
                        values.Add(result, function);
                    }
                }
            }
        }

        values.Spread();
        return values;
    }

    /// <summary>Whether an argument, or what a function returns, may be made of a comparison.</summary>
    public bool Contains(Value argumentOrFunction) => _compared.Contains(argumentOrFunction);

    /// <summary>Has what stands for a part of an argument be as the argument is.</summary>
    public void Copy(Argument argument, Argument part)
    {
        if (_compared.Contains(argument))
        {
            _compared.Add(part);
        }
    }

    /// <summary>The functions of the program that a call may call, as far as that is known. (No other is inlined.)</summary>
    private IEnumerable<Function> CalleesOf(CallInst call)
    {
        var target = call.Callee switch
        {
            Function function => _program.ResolveFunction(function),
            GlobalAlias alias => _program.ResolveFunction(alias),
            _ => null,
        };
        return target is DefinedFunction defined ? [defined.Function] : _calleesOf(call)?.Select(static callee => callee.Function) ?? [];
    }

    /// <summary>Notes what an argument or a result is made of: a comparison, or other arguments and results.</summary>
    private void Add(Value value, Value target)
    {
        if (_compared.Contains(target) || value is Constant)
        {
            return;
        }

        var next = new Stack<Value>([value]);
        var seen = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        while (next.TryPop(out var part))
        {
            if (part is Constant || !seen.Add(part))
            {
                continue;
            }

            if (seen.Count > MostInstructions || IsComparison(part))
            {
                _compared.Add(target);
                return;
            }

            switch (part)
            {
                case Argument:
                    Note(part);
                    break;
                case CallInst call when CalleesOf(call).ToArray() is [_, ..] callees:
                    Array.ForEach(callees, Note);
                    break;

                // (a number made into one of floating point was computed on its own: see FunctionCompiler.KeepFromStoreBefore)
                case Instruction { Op: Opcode.SIToFP or Opcode.UIToFP }:
                    break;
                case CallInst { IntrinsicName: not null } or Instruction
                {
                    Op: (>= Opcode.Add and <= Opcode.FNeg) or (>= Opcode.Trunc and <= Opcode.BitCast) or Opcode.GetElementPtr or
                        Opcode.Freeze or Opcode.InsertValue or Opcode.ExtractValue,
                }:
                    Array.ForEach(((Instruction)part).Operands, next.Push);
                    break;
            }
        }

        void Note(Value source) => (_madeOf.TryGetValue(source, out var targets) ? targets : _madeOf[source] = []).Add(target);
    }

    // (what comes from memory or from another block is in a local that is not put in the place of its use)
    private static bool IsComparison(Value value) => value switch
    {
        Instruction { Op: Opcode.ICmp or Opcode.FCmp or Opcode.SRem or Opcode.URem or Opcode.Select or Opcode.AtomicCmpXchg } => true,
        CallInst { IntrinsicName: { } name } => FunctionCompiler.BaseName(name) is not
            ("bswap" or "bitreverse" or "ctlz" or "cttz" or "ctpop" or "umin" or "umax" or "smin" or "smax" or "abs" or "fshl" or "fshr" or "fabs" or "sqrt" or "fmuladd" or "fma"),
        _ => false,
    };

    private void Spread()
    {
        var next = new Stack<Value>(_compared);
        while (next.TryPop(out var value))
        {
            foreach (var target in _madeOf.GetValueOrDefault(value) ?? [])
            {
                if (_compared.Add(target))
                {
                    next.Push(target);
                }
            }
        }

        _madeOf.Clear();
    }
}
