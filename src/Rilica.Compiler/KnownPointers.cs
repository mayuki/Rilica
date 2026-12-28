using System.Buffers.Binary;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// Finds the calls through variables that have only one function to hold, or two, before anything is compiled. Those of one
/// call it by its name; those of two ask which of them it is and call that one by its name.
/// </summary>
/// <remarks>
/// <para>A library that has a function in C and in the vectors of several processors calls it through a pointer, which it sets
/// at its start by what the processor has. Compiled for one, it has one function to set it to: 67 of libwebp's 75 pointers
/// are such. No compiler of a single file sees that, since the variable is in one file, what sets it in another, and the
/// calls in a third; the whole program is here. A call through a pointer looks the function up in the program's table and
/// compares its type, and the JIT cannot put the callee in its place.</para>
/// <para>A word of a variable is known where every instruction of the program that names the variable loads from it or
/// stores to it at a place that is a constant, and all that is stored to the word, with what it is initialized with, are
/// one or two functions, or none (null). As in LLVM (<c>GlobalOpt</c>, within one file) a call through the word before it
/// is set, which C leaves undefined, calls the function as well.</para>
/// </remarks>
internal sealed class KnownPointers
{
    /// <summary>How many functions a call may be of: one that asks which of more it is would be no better than the table.</summary>
    private const int Most = 2;

    /// <summary>What a word of a variable may hold: some functions, or more of them or something else.</summary>
    private sealed class Word
    {
        public List<DefinedFunction> Functions { get; } = [];
        public bool IsUnknown { get; set; }

        public void Take(DefinedFunction function)
        {
            if (!Functions.Contains(function))
            {
                IsUnknown |= Functions.Count == Most;
                Functions.Add(function);
            }
        }
    }

    private readonly LinkedProgram _program;
    private readonly int _pointerSize;

    /// <summary>The words that something is called through, by their offsets in the variables.</summary>
    private readonly Dictionary<GlobalVariable, SortedDictionary<long, Word>> _words = new(ReferenceEqualityComparer.Instance);

    private KnownPointers(LinkedProgram program) => (_program, _pointerSize) = (program, program.PointerBits / 8);

    /// <summary>
    /// Changes the calls of a program's functions that are of one function, and returns how many it has changed, with the two
    /// functions that each of some others is of.
    /// </summary>
    /// <param name="isOfType">Whether a function is compiled to a method that a call of a type can call.</param>
    public static (int Changed, Dictionary<CallInst, DefinedFunction[]> OfTwo) Run(
        LinkedProgram program, IReadOnlyList<DefinedFunction> functions, Func<DefinedFunction, FunctionType, bool> isOfType)
    {
        var pointers = new KnownPointers(program);
        var calls = InstructionsOf(functions).OfType<CallInst>().Where(static call => call.Callee is Instruction { Op: Opcode.Load or Opcode.Phi or Opcode.Select }).ToList();
        foreach (var call in calls)
        {
            pointers.Want(call.Callee, []);
        }

        int changed = 0;
        var two = new Dictionary<CallInst, DefinedFunction[]>(ReferenceEqualityComparer.Instance);
        if (pointers._words.Count == 0)
        {
            return (changed, two);
        }

        pointers.LookAtVariables();
        foreach (var instruction in InstructionsOf(functions))
        {
            pointers.LookAt(instruction);
        }

        foreach (var call in calls)
        {
            var callees = new HashSet<DefinedFunction>();
            if (!pointers.AreKnown(call.Callee, callees, []) || !callees.All(function => isOfType(function, call.FunctionType)))
            {
                continue;
            }

            if (callees.Count == 1)
            {
                call.Callee = callees.First().Function;
                changed++;
            }
            else if (callees.Count == Most)
            {
                two[call] = [.. callees];
            }
        }

        return (changed, two);
    }

    private static IEnumerable<Instruction> InstructionsOf(IReadOnlyList<DefinedFunction> functions) =>
        functions.SelectMany(static target => target.Function.Blocks).SelectMany(static block => block.Instructions);

    // ---- Which words are asked for ----

    private void Want(Value value, HashSet<Value> seen)
    {
        switch (value)
        {
            case LoadInst load when PlaceOf(load.Operands[0]) is (var variable, var offset):
                (_words.TryGetValue(variable, out var words) ? words : _words[variable] = []).TryAdd(offset, new Word());
                break;

            case Instruction { Op: Opcode.Phi or Opcode.Select } choice when seen.Add(choice):
                foreach (var operand in ChoicesOf(choice))
                {
                    Want(operand, seen);
                }

                break;
        }
    }

    /// <summary>Whether a value is one of some functions, which it adds to those of others.</summary>
    private bool AreKnown(Value value, HashSet<DefinedFunction> functions, HashSet<Value> seen)
    {
        switch (value)
        {
            case LoadInst load when PlaceOf(load.Operands[0]) is (var variable, var offset):
                var word = _words[variable][offset];
                functions.UnionWith(word.Functions);
                return !word.IsUnknown && word.Functions.Count > 0;

            case Instruction { Op: Opcode.Phi or Opcode.Select } choice:
                return !seen.Add(choice) || ChoicesOf(choice).All(operand => AreKnown(operand, functions, seen));

            default:
                return Defined(value) is { } function && (functions.Add(function) || true);
        }
    }

    private static IEnumerable<Value> ChoicesOf(Instruction choice) => choice.Op == Opcode.Select ? choice.Operands.Skip(1) : choice.Operands;

    private DefinedFunction? Defined(Value value) => value switch
    {
        Function function => _program.ResolveFunction(function) as DefinedFunction,
        GlobalAlias alias => _program.ResolveFunction(alias) as DefinedFunction,
        _ => null,
    };

    /// <summary>
    /// The variable of the program, and the offset in it, that a constant is the address of. One that has a section of its own
    /// may be found by the section's bounds, and one of each thread's own is another for each.
    /// </summary>
    private (GlobalVariable Variable, long Offset)? PlaceOf(Value address)
    {
        var from = address;
        while (from is ConstantExpr { Op: Opcode.GetElementPtr } step)
        {
            from = step.Operands[0];
        }

        if (from is not GlobalVariable { Resolved: GlobalVariable { IsThreadLocal: false, Section: null, IsDeclaration: false } variable })
        {
            return null;
        }

        return (variable, address == from ? 0 : (long)(ulong)(_program.Evaluate((Constant)address).Number - _program.Evaluate(variable).Number));
    }

    // ---- What they hold ----

    /// <summary>What the variables are initialized with, and which of them something else has the address of.</summary>
    private void LookAtVariables()
    {
        foreach (var module in _program.Modules)
        {
            foreach (var variable in module.Globals)
            {
                if (variable.Initializer is { } initial)
                {
                    GiveAway(initial);
                }
            }

            foreach (var alias in module.Aliases)
            {
                GiveAway(alias.Aliasee);
            }
        }

        foreach (var (variable, words) in _words)
        {
            var bytes = new byte[variable.ValueType.Size];
            var addresses = new List<int>();
            _program.WriteBytes(variable.Initializer!, bytes, addresses);
            foreach (var (offset, word) in words)
            {
                if (offset < 0 || offset + _pointerSize > bytes.Length)
                {
                    word.IsUnknown = true;
                    continue;
                }

                var number = bytes.AsSpan((int)offset, _pointerSize);
                TakeInitial(
                    word,
                    _pointerSize == 8 ? BinaryPrimitives.ReadInt64LittleEndian(number) : BinaryPrimitives.ReadUInt32LittleEndian(number),
                    addresses.Contains((int)offset));
            }

            // What has a name outside of the program, by which its host finds it
            long start = _program.AddressOf(variable), end = start + bytes.Length;
            if (_program.AddressExports.Any(export => export.Address >= start && export.Address < end))
            {
                GiveAway(variable);
            }
        }
    }

    /// <summary>What a word is initialized with: nothing, or a pointer to a function, which may be an address (<see cref="LinkedProgram.PointerToEntry"/>).</summary>
    private void TakeInitial(Word word, long value, bool isAddress)
    {
        if (value == 0 && !isAddress)
        {
            return;
        }

        if (isAddress == (_program.AddressModel == AddressModel.Host) && _program.FunctionOfPointer(value) is DefinedFunction function)
        {
            word.Take(function);
        }
        else
        {
            word.IsUnknown = true;
        }
    }

    private void LookAt(Instruction instruction)
    {
        for (int i = 0; i < instruction.Operands.Length; i++)
        {
            var operand = instruction.Operands[i];
            if (operand is not Constant)
            {
                continue;
            }

            switch (instruction)
            {
                case LoadInst { IsVolatile: false } when PlaceOf(operand) is not null:
                    break;

                case StoreInst { IsVolatile: false } store when i == 1 && PlaceOf(operand) is (var variable, var offset):
                    Store(store.Operands[0], variable, offset);
                    break;

                default:
                    GiveAway(operand);
                    break;
            }
        }

        if (instruction is CallInst { Callee: ConstantExpr or GlobalVariable } call)
        {
            GiveAway(call.Callee);
        }
    }

    private void Store(Value value, GlobalVariable variable, long offset)
    {
        if (!_words.TryGetValue(variable, out var words))
        {
            return;
        }

        // (words beside each other are stored as a vector)
        if (value is ConstantAggregate { Type: VectorType { Element: PointerType }, Elements: var elements })
        {
            for (int i = 0; i < elements.Length; i++)
            {
                Store(elements[i], variable, offset + (i * _pointerSize));
            }

            return;
        }

        foreach (var (at, word) in words)
        {
            if (offset >= at + _pointerSize || at >= offset + value.Type.Size || (value is ConstantZero && offset <= at && at + _pointerSize <= offset + value.Type.Size))
            {
                continue;
            }

            if (offset != at || value.Type is not PointerType)
            {
                word.IsUnknown = true;
            }
            else if (Defined(value) is { } function)
            {
                word.Take(function);
            }
            else
            {
                word.IsUnknown |= value is not (ConstantNull or ConstantUndef);
            }
        }
    }

    /// <summary>Whoever has the address of a variable may store anything to it, if it is no constant: none of its words is known.</summary>
    private void GiveAway(Value value)
    {
        switch (value)
        {
            case GlobalVariable { Resolved: GlobalVariable variable }:
                GiveAwayWords(variable);
                break;

            // A name that the linker script gives a place, which may be one in a variable
            case GlobalVariable { Name: { } name } when _program.ScriptSymbols.TryGetValue(name, out long address):
                foreach (var variable in _words.Keys.Where(variable => _program.AddressOf(variable) is var start && address >= start && address < start + variable.ValueType.Size))
                {
                    GiveAwayWords(variable);
                }

                break;

            case ConstantExpr { Operands: var operands }:
                Array.ForEach(operands, GiveAway);
                break;

            case ConstantAggregate { Elements: var elements }:
                Array.ForEach(elements, GiveAway);
                break;
        }
    }

    private void GiveAwayWords(GlobalVariable variable)
    {
        if (!variable.IsConstant && _words.TryGetValue(variable, out var words))
        {
            foreach (var word in words.Values)
            {
                word.IsUnknown = true;
            }
        }
    }
}
