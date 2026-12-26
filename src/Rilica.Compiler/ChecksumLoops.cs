using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Has many turns of a loop done at once, before a function is compiled, where a turn takes the next 8 bytes of memory
/// into a checksum by AArch64's <c>crc32x</c> and does nothing else: <c>while (n--) sum = __crc32d(sum, *p++);</c>.
/// </summary>
/// <remarks>
/// <para>A processor of AArch64 does such a turn in two or three cycles. x64 has no such instruction, and what the runtime
/// has for it there takes about twelve, all of which the next turn waits for: that is more than zlib's own C without the
/// instruction takes. The bytes of many turns by one method are several times as fast as either
/// (<c>Ops.Crc32Words</c>).</para>
/// <para>The loop stays as it is. Before it there is a call that does as many of its turns as are certain to be followed by
/// another, or none (<c>Ops.Crc32Turns</c>, which knows the processor: where it has the instruction, none), and the loop
/// begins with what they leave: every number that a turn adds to is that much further. So the bytes read are those that
/// the loop would have read, and what is used after the loop comes from its last turn as before. Where the end of the
/// loop is not understood, or a turn does anything else, nothing is changed.</para>
/// </remarks>
internal sealed class ChecksumLoops
{
    /// <summary>The intrinsics that are the two methods of the runtime.</summary>
    internal const string Turns = "rilica.crc32.turns", Words = "rilica.crc32.words";

    private const string Instruction = "crc32x";
    private const int WordSize = 8;

    private readonly PointerType _pointer;
    private readonly IntType _int1 = new() { Bits = 1, Size = 1, StoreSize = 1, Align = 1 };
    private readonly IntType _int32 = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
    private readonly IntType _int64 = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };
    private readonly BasicBlock _loop;

    /// <summary>What comes before the loop: its one way in.</summary>
    private readonly BasicBlock _entry;
    private readonly List<Instruction> _code = [];

    /// <summary>The numbers and pointers that each turn adds the same to, with that.</summary>
    private readonly Dictionary<PhiInst, long> _steps = new(ReferenceEqualityComparer.Instance);

    private ChecksumLoops(PointerType pointer, BasicBlock loop, BasicBlock entry)
    {
        _pointer = pointer;
        _loop = loop;
        _entry = entry;
    }

    public static void Run(ModuleCompiler module, Function function)
    {
        // (a pointer into a memory of the program's own is masked, so that what is beside it may be at the other end)
        if (!module.UsesHostAddresses)
        {
            return;
        }

        foreach (var block in function.Blocks)
        {
            if (block.Instructions.Any(static i => ChecksumOf(i) is not null) &&
                block.Instructions[0] is PhiInst { IncomingBlocks: [var first, var second] } && (first == block) != (second == block))
            {
                var loop = new ChecksumLoops(function.Parent.PointerType, block, first == block ? second : first);
                if (loop.Find() is { } found)
                {
                    loop.Rewrite(found);
                }
            }
        }
    }

    // ---- What such a loop is ----

    /// <summary>A loop of one block: the sum, where its words are in the first turn, and when it goes on.</summary>
    private sealed record Found(PhiInst Sum, Value Address, Value Tested, IntPredicate GoesOn, Value Bound);

    /// <summary>The sum and the data of a <c>crc32x</c>, whichever way the C code has it.</summary>
    private static (Value Sum, Value Data)? ChecksumOf(Instruction instruction)
    {
        switch (instruction)
        {
            case CallInst { Callee: InlineAsm asm } call when InlineAssembly.TryParse(asm) is { Instruction: Instruction, IsBarrier: false } parsed:
                return (call.Operands[parsed.Sources.Sum], call.Operands[parsed.Sources.Data]);
            case CallInst { IntrinsicName: "llvm.aarch64." + Instruction } call:
                return (call.Operands[0], call.Operands[1]);
            default:
                return null;
        }
    }

    private Found? Find()
    {
        if (_entry.Terminator is not BranchInst || _loop.Terminator is not BranchInst { IsConditional: true } branch)
        {
            return null;
        }

        // Nothing but one word read and taken into the sum, and what the address and the end are computed by
        Instruction? checksum = null;
        LoadInst? load = null;
        var phis = new List<PhiInst>();
        foreach (var instruction in _loop.Instructions)
        {
            switch (instruction)
            {
                case PhiInst phi when phi.IncomingBlocks.Length == 2 && phi.IncomingBlocks.Contains(_entry) && phi.IncomingBlocks.Contains(_loop):
                    phis.Add(phi);
                    break;
                case LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic, Type: IntType { Bits: 64 } } word when load is null:
                    load = word;
                    break;
                case CallInst call when checksum is null && ChecksumOf(call) is not null:
                    checksum = call;
                    break;
                case CallInst { IntrinsicName: { } name } when FunctionCompiler.IsIgnoredIntrinsic(name):
                case GetElementPtrInst or ICmpInst or BranchInst:
                case { Op: Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Shl or Opcode.ZExt or Opcode.SExt or Opcode.Trunc }:
                    break;
                default:
                    return null;
            }
        }

        if (load is null || checksum is null || ChecksumOf(checksum) is not (var sum, var data) || data != load)
        {
            return null;
        }

        // The sum of the last turn is what this one's comes from, and nothing else is told of it
        var narrowed = sum is Instruction { Op: Opcode.Trunc } trunc && trunc.Parent == _loop ? trunc : null;
        if ((narrowed?.Operands[0] ?? sum) is not PhiInst last || last.Parent != _loop ||
            (Next(last) is Instruction { Op: Opcode.ZExt, Operands: [var narrow] } ? narrow : Next(last)) != checksum ||
            UsesOf(last) != 1 || (narrowed is not null && UsesOf(narrowed) != 1))
        {
            return null;
        }

        foreach (var phi in phis)
        {
            if (phi != last)
            {
                if (StepOf(phi) is not { } step)
                {
                    return null;
                }

                _steps[phi] = step;
            }
        }

        if (DistanceOf(load.Operands[0]) != WordSize || branch.Operands[0] is not ICmpInst { Predicate: var goesOn } test || test.Parent != _loop)
        {
            return null;
        }

        if (branch.TrueTarget != _loop)
        {
            goesOn = Inverse(goesOn);
        }

        var (tested, bound) = (test.Operands[0], test.Operands[1]);
        if (!IsOfTheLoop(tested))
        {
            (tested, bound, goesOn) = (bound, tested, Swapped(goesOn));
        }

        return IsOfTheLoop(bound) || branch.TrueTarget == branch.FalseTarget ? null : new Found(last, load.Operands[0], tested, goesOn, bound);
    }

    private bool IsOfTheLoop(Value value) => value is Instruction instruction && instruction.Parent == _loop;

    private Value Next(PhiInst phi) => phi.Operands[Array.IndexOf(phi.IncomingBlocks, _loop)];

    private Value First(PhiInst phi) => phi.Operands[Array.IndexOf(phi.IncomingBlocks, _entry)];

    private int UsesOf(Value value) =>
        _loop.Parent.Blocks.Sum(block => block.Instructions.Sum(instruction => instruction.Operands.Count(operand => operand == value)));

    /// <summary>What a turn adds to a phi (bytes, to a pointer), or null where it does something else to it.</summary>
    private long? StepOf(PhiInst phi) => Next(phi) switch
    {
        Instruction { Op: Opcode.Add, Operands: [var from, ConstantInt { Bits: 32 or 64 } by] } when from == phi => by.SExtValue,
        GetElementPtrInst { Type: PointerType } gep when gep.Operands[0] == phi && FunctionCompiler.OffsetOf(gep) is (var by, HasVariable: false) => by,
        _ => null,
    };

    /// <summary>How much further a value is a turn later, or null where that is not known.</summary>
    private long? DistanceOf(Value value, int depth = 8)
    {
        if (!IsOfTheLoop(value))
        {
            return 0;
        }

        switch (value)
        {
            case PhiInst phi:
                return _steps.TryGetValue(phi, out long step) ? step : null;

            case GetElementPtrInst { Type: PointerType } gep when depth > 0:
            {
                var indices = new List<(Value Index, long Size)>();
                FunctionCompiler.OffsetOf(gep, indices);
                long? distance = DistanceOf(gep.Operands[0], depth - 1);
                foreach (var (index, size) in indices)
                {
                    // (a narrower index has a width of its own to wrap around at)
                    distance += index.Type is IntType { Bits: 64 } || !IsOfTheLoop(index) ? size * DistanceOf(index, depth - 1) : null;
                }

                return distance;
            }

            case Instruction { Op: Opcode.Add, Operands: [var left, var right] } when depth > 0:
                return DistanceOf(left, depth - 1) + DistanceOf(right, depth - 1);
            case Instruction { Op: Opcode.Sub, Operands: [var left, var right] } when depth > 0:
                return DistanceOf(left, depth - 1) - DistanceOf(right, depth - 1);
            case Instruction { Op: Opcode.Mul, Operands: [var left, ConstantInt { Bits: <= 64 } times] } when depth > 0:
                return DistanceOf(left, depth - 1) * times.SExtValue;
            case Instruction { Op: Opcode.Shl, Operands: [var left, ConstantInt { ZExtValue: < 64 } places] } when depth > 0:
                return DistanceOf(left, depth - 1) << (int)places.ZExtValue;
            default:
                return null;
        }
    }

    // ---- What is put before it ----

    private void Rewrite(Found loop)
    {
        if (CertainTurns(loop) is not { } certain)
        {
            return;
        }

        // The loop may be one of two ways from what is before it
        if (_entry.Terminator is BranchInst { IsConditional: true } branch)
        {
            var zero = Number(_int64, 0);
            certain = branch.TrueTarget == _loop ? Select(branch.Operands[0], certain, zero) : Select(branch.Operands[0], zero, certain);
        }

        var turns = Call(Turns, _int64, certain);
        var sum = Call(Words, _int32, Convert(First(loop.Sum), _int32), InFirstTurn(loop.Address), turns);
        SetFirst(loop.Sum, Convert(sum, loop.Sum.Type));
        foreach (var (phi, step) in _steps)
        {
            var further = Do(Opcode.Mul, turns, Number(_int64, step));
            SetFirst(phi, phi.Type is PointerType
                ? Add(new GetElementPtrInst { Type = _pointer, Op = Opcode.GetElementPtr, SourceElementType = new IntType { Bits = 8, Size = 1, StoreSize = 1, Align = 1 }, Operands = [First(phi), further] })
                : Do(Opcode.Add, First(phi), Convert(further, phi.Type)));
        }

        foreach (var instruction in _code)
        {
            instruction.Parent = _entry;
            instruction.Location = _entry.Terminator.Location;
        }

        _entry.Instructions.InsertRange(_entry.Instructions.Count - 1, _code);
    }

    /// <summary>
    /// How many turns are certain to be followed by another. What is tested is compared with the same bound after each
    /// turn, and is <c>distance</c> further each time: so it is on the bound's one side for as many turns as that goes into
    /// what is between them, where it is on that side after the first turn at all, and does not wrap around before.
    /// </summary>
    private Value? CertainTurns(Found loop)
    {
        if (loop.Tested.Type is not (PointerType or IntType { Bits: 32 or 64 }) || DistanceOf(loop.Tested) is not { } distance)
        {
            return null;
        }

        // (a number of 32 bits is only so much further as those bits say: nothing by 1 << 32, and back by 0xFFFFFFF8)
        if (loop.Tested.Type is IntType { Bits: 32 })
        {
            distance = (int)distance;
        }

        bool isUp = distance > 0;
        IntPredicate? isBefore = (loop.GoesOn, isUp) switch
        {
            // (it is the bound at some time, or passes it: until then it is on the one side)
            (IntPredicate.Ne, true) => IntPredicate.Ult,
            (IntPredicate.Ne, false) => IntPredicate.Ugt,
            (IntPredicate.Ult or IntPredicate.Ule or IntPredicate.Slt or IntPredicate.Sle, true) => loop.GoesOn,
            (IntPredicate.Ugt or IntPredicate.Uge or IntPredicate.Sgt or IntPredicate.Sge, false) => loop.GoesOn,
            _ => null,
        };
        if (isBefore is null || distance is 0 or long.MinValue)
        {
            return null;
        }

        var type = loop.Tested.Type is IntType { Bits: 32 } ? _int32 : _int64;
        var (first, bound) = (Convert(InFirstTurn(loop.Tested), type), Convert(loop.Bound, type));
        var between = isUp ? Do(Opcode.Sub, bound, first) : Do(Opcode.Sub, first, bound);
        if (isBefore is IntPredicate.Ult or IntPredicate.Slt or IntPredicate.Ugt or IntPredicate.Sgt)
        {
            between = Do(Opcode.Sub, between, Number(type, 1));
        }

        var turns = Do(Opcode.Add, Do(Opcode.UDiv, between, Number(type, Math.Abs(distance))), Number(type, 1));
        var holds = Add(new ICmpInst { Type = _int1, Op = Opcode.ICmp, Predicate = isBefore.Value, Operands = [first, bound] });
        return Select(holds, Convert(turns, _int64), Number(_int64, 0));
    }

    /// <summary>What a value of the loop is in its first turn, computed before it.</summary>
    private Value InFirstTurn(Value value)
    {
        if (!IsOfTheLoop(value))
        {
            return value;
        }

        if (value is PhiInst phi)
        {
            return First(phi);
        }

        var instruction = (Instruction)value;
        Value[] operands = [.. instruction.Operands.Select(InFirstTurn)];
        return Add(instruction is GetElementPtrInst gep
            ? new GetElementPtrInst { Type = gep.Type, Op = gep.Op, SourceElementType = gep.SourceElementType, IsInBounds = gep.IsInBounds, Operands = operands }
            : new Instruction { Type = instruction.Type, Op = instruction.Op, Operands = operands });
    }

    private void SetFirst(PhiInst phi, Value value)
    {
        // (a new array: what the operands were may be another's as well)
        Value[] operands = [.. phi.Operands];
        operands[Array.IndexOf(phi.IncomingBlocks, _entry)] = value;
        phi.Operands = operands;
    }

    private T Add<T>(T instruction) where T : Instruction
    {
        _code.Add(instruction);
        return instruction;
    }

    private Instruction Do(Opcode op, Value left, Value right) => Add(new Instruction { Type = left.Type, Op = op, Operands = [left, right] });

    private Instruction Select(Value holds, Value then, Value otherwise) =>
        Add(new Instruction { Type = then.Type, Op = Opcode.Select, Operands = [holds, then, otherwise] });

    private static ConstantInt Number(IntType type, long value) => new() { Type = type, Value = type.Bits == 64 ? (ulong)value : (uint)value };

    /// <summary>A number of another width, without a sign, or the number that a pointer is.</summary>
    private Value Convert(Value value, IRType type) => (value.Type, type) switch
    {
        (PointerType, IntType) => Add(new Instruction { Type = type, Op = Opcode.PtrToInt, Operands = [value] }),
        (IntType from, IntType to) when from.Bits != to.Bits =>
            Add(new Instruction { Type = type, Op = from.Bits > to.Bits ? Opcode.Trunc : Opcode.ZExt, Operands = [value] }),
        _ => value,
    };

    private CallInst Call(string name, IRType returns, params Value[] operands)
    {
        var type = new FunctionType { Return = returns, Params = [.. operands.Select(static operand => operand.Type)] };
        return Add(new CallInst
        {
            Type = returns,
            Op = Opcode.Call,
            FunctionType = type,
            Callee = new Function { Type = _pointer, Name = $"llvm.{name}", FunctionType = type, Linkage = Linkage.External },
            Operands = operands,
        });
    }

    private static IntPredicate Inverse(IntPredicate predicate) => predicate switch
    {
        IntPredicate.Eq => IntPredicate.Ne,
        IntPredicate.Ne => IntPredicate.Eq,
        IntPredicate.Ugt => IntPredicate.Ule,
        IntPredicate.Uge => IntPredicate.Ult,
        IntPredicate.Ult => IntPredicate.Uge,
        IntPredicate.Ule => IntPredicate.Ugt,
        IntPredicate.Sgt => IntPredicate.Sle,
        IntPredicate.Sge => IntPredicate.Slt,
        IntPredicate.Slt => IntPredicate.Sge,
        _ => IntPredicate.Sgt,
    };

    private static IntPredicate Swapped(IntPredicate predicate) => predicate switch
    {
        IntPredicate.Ugt => IntPredicate.Ult,
        IntPredicate.Uge => IntPredicate.Ule,
        IntPredicate.Ult => IntPredicate.Ugt,
        IntPredicate.Ule => IntPredicate.Uge,
        IntPredicate.Sgt => IntPredicate.Slt,
        IntPredicate.Sge => IntPredicate.Sle,
        IntPredicate.Slt => IntPredicate.Sgt,
        IntPredicate.Sle => IntPredicate.Sge,
        _ => predicate,
    };
}
