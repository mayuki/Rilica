using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Gives each load and store of an element of a table an address of its own, before a function is compiled, where several
/// share one: <c>count[symbol]++</c> reads and writes one place. A processor computes the sum of a pointer and an index in
/// the instruction that loads or stores, times the size of an element, and takes an instruction or two for it otherwise.
/// </summary>
/// <remarks>
/// <para>LLVM's back ends do so too. The JIT has a shared address in a local and computes it once; for Arm64 that is an
/// instruction that extends the index and multiplies it, and one that adds it to the pointer.</para>
/// <para>What an index of 32 bits is masked and shifted from is extended in place of the index. The JIT has a value that it
/// extends for several uses in a register of its own, also where nothing is left to extend: <c>uxtb w1, w1; mov w1, w1</c>.
/// And a field that is cut from the middle of a number is cut where it is multiplied by the size already.</para>
/// <para>An address that something needs as a value stays, and so does one that is some bytes from an element: AArch64 loads
/// from a pointer and an index or from a pointer and a constant. The same goes for a pointer that is a constant, or some
/// bytes from another. In a memory of the program's own what the accesses share is the masked address
/// (<see cref="FunctionCompiler"/>).</para>
/// </remarks>
internal sealed class ElementsAtUses
{
    private static readonly IntType s_int64 = FunctionLowering.IntegerOf(64);

    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, List<Instruction>> _before = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _removed = new(ReferenceEqualityComparer.Instance);

    private ElementsAtUses(Function function)
    {
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            foreach (var operand in instruction.Operands)
            {
                AddUse(operand, instruction);
            }

            if (instruction is CallInst call)
            {
                AddUse(call.Callee, instruction);
            }
        }
    }

    public static void Run(ModuleCompiler module, Function function)
    {
        if (module.UsesHostAddresses)
        {
            new ElementsAtUses(function).Run(function);
        }
    }

    private void Run(Function function)
    {
        foreach (var address in function.Blocks.SelectMany(static block => block.Instructions).OfType<GetElementPtrInst>())
        {
            var indices = new List<(Value Index, long Size)>(1);
            if (address.Type is PointerType && _users.TryGetValue(address, out var accesses) && accesses.Count > 1 &&
                FunctionCompiler.OffsetOf(address, indices) is (0, true) && indices is [(var index, (1 or 2 or 4 or 8) and var size)] &&
                IsHeld(address.Operands[0]) && accesses.TrueForAll(access => access.Parent == accesses[0].Parent && IsOfElement(access, address, size)))
            {
                Copy(address, index, size, accesses);
            }
        }

        if (_removed.Count == 0)
        {
            return;
        }

        foreach (var block in function.Blocks)
        {
            var code = new List<Instruction>(block.Instructions.Count);
            foreach (var instruction in block.Instructions)
            {
                if (_before.TryGetValue(instruction, out var added))
                {
                    code.AddRange(added);
                }

                if (!_removed.Contains(instruction))
                {
                    code.Add(instruction);
                }
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(code);
        }
    }

    /// <summary>Whether a pointer is in a register, and not one that is computed for the access.</summary>
    private static bool IsHeld(Value pointer) =>
        pointer is not Constant && !(pointer is GetElementPtrInst near && !FunctionCompiler.OffsetOf(near).HasVariable);

    private static bool IsOfElement(Instruction access, GetElementPtrInst address, long size) => access switch
    {
        LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } load => size == 1 || load.Type.StoreSize == size,
        StoreInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } store =>
            store.Operands[0] != address && (size == 1 || store.Operands[0].Type.StoreSize == size),
        _ => false,
    };

    private void Copy(GetElementPtrInst address, Value index, long size, List<Instruction> accesses)
    {
        if (Wide(index, address, ref size) is { } wide)
        {
            index = wide;
        }

        foreach (var access in accesses)
        {
            var copy = new GetElementPtrInst
            {
                Type = address.Type,
                Op = address.Op,
                SourceElementType = FunctionLowering.IntegerOf(8 * (int)size),
                IsInBounds = address.IsInBounds,
                Operands = [address.Operands[0], index],
            };
            PutBefore(access, copy);
            Value[] operands = [.. access.Operands];
            operands[access is StoreInst ? 1 : 0] = copy;
            access.Operands = operands;
        }

        _removed.Add(address);
    }

    /// <summary>
    /// An index that is zero-extended from a field of a number of 32 bits, computed of the extended number, in front of the
    /// address that it is of. Null where it is another, or something else needs a part of it.
    /// </summary>
    private Instruction? Wide(Value index, GetElementPtrInst address, ref long size)
    {
        if (index is not Instruction { Op: Opcode.ZExt, Operands: [Instruction { Type: IntType { Bits: 32 } } narrow] } extension || !IsOnlyFor(extension, address))
        {
            return null;
        }

        var steps = new Stack<(Opcode Op, ulong By)>();
        var removed = new List<Instruction> { extension };
        Value from = narrow;
        while (from is Instruction { Op: Opcode.LShr or Opcode.And or Opcode.Or, Operands: [var next, ConstantInt by] } step && IsOnlyFor(step, removed[^1]))
        {
            steps.Push((step.Op, by.ZExtValue));
            removed.Add(step);
            from = next;
        }

        if (steps.Count == 0)
        {
            return null;
        }

        // The field at once where the size has it: x >> 16 & 255, times 4, is x >> 14 & 1020
        int scale = System.Numerics.BitOperations.Log2((ulong)size);
        if (scale != 0 && steps.TryPop(out var first))
        {
            if (first is (Opcode.LShr, >= 1 and var places) && places >= (ulong)scale && steps.TryPeek(out var second) && second.Op == Opcode.And &&
                steps.All(static step => step.Op != Opcode.LShr))
            {
                var rest = steps.Select(step => (step.Op, step.By << scale)).ToArray();
                steps.Clear();
                foreach (var step in rest.Reverse())
                {
                    steps.Push(step);
                }

                if (places > (ulong)scale)
                {
                    steps.Push((Opcode.LShr, places - (ulong)scale));
                }

                size = 1;
            }
            else
            {
                steps.Push(first);
            }
        }

        var value = new Instruction { Type = s_int64, Op = Opcode.ZExt, Operands = [from] };
        PutBefore(address, value);
        while (steps.TryPop(out var step))
        {
            value = new Instruction { Type = s_int64, Op = step.Op, Operands = [value, new ConstantInt { Type = s_int64, Value = step.By }] };
            PutBefore(address, value);
        }

        _removed.UnionWith(removed);
        return value;
    }

    private bool IsOnlyFor(Instruction value, Instruction user) => _users[value] is [var only] && only == user;

    private void AddUse(Value? value, Instruction user)
    {
        if (value is Instruction)
        {
            if (!_users.TryGetValue(value, out var users))
            {
                _users[value] = users = [];
            }

            users.Add(user);
        }
    }

    private void PutBefore(Instruction at, Instruction added)
    {
        (added.Parent, added.Location) = (at.Parent, at.Location);
        if (!_before.TryGetValue(at, out var list))
        {
            _before[at] = list = [];
        }

        list.Add(added);
    }
}
