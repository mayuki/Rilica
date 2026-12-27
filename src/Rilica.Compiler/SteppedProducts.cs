using System.Numerics;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Steps what a loop computes as a product of its counter with a constant (the third byte of each point, the column of an
/// image as an offset, an element of a structure in an array) by that much at each turn, before a function is compiled.
/// </summary>
/// <remarks>
/// <para>A back end of LLVM does so for every address that a loop computes (loop strength reduction), with a model of the
/// processor's registers and addresses. The JIT does it where all uses of the counter come to one step, and leaves the
/// products where there are two of them. A product takes three cycles and one of the processor's two or three places for it at
/// each turn, and an addition one of many.</para>
/// <para>Done for all addresses it was no gain: the libraries of the benchmark took longer on an Apple M4 for what is held in
/// registers over their loops, while an index times 2, 4 or 8 is part of the instruction that loads. So it is done for
/// products alone, in the innermost loops, for what each turn computes, and not where the loop calls a function, or where there
/// are more than a few of them: a loop that the optimizer has unrolled computes one for each turn that it had.</para>
/// </remarks>
internal sealed class SteppedProducts
{
    /// <summary>The most values that are stepped in one loop: each takes a register for all of it.</summary>
    private const int Most = 4;

    /// <summary>
    /// The most instructions that are computed before a loop for them, on each way into it. A step saves a product at each turn,
    /// and many loops have few turns.
    /// </summary>
    private const int MostBefore = 16;

    private readonly Function _function;
    private readonly Dominators _dominators;
    private readonly Dictionary<Value, List<Instruction>> _users = new(ReferenceEqualityComparer.Instance);

    private SteppedProducts(Function function)
    {
        _function = function;
        _dominators = new Dominators(function);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            foreach (var operand in instruction.Operands)
            {
                UsersOf(operand).Add(instruction);
            }

            if (instruction is CallInst { Callee: Instruction callee })
            {
                UsersOf(callee).Add(instruction);
            }
        }
    }

    public static void Run(ModuleCompiler module, Function function)
    {
        if (module.UsesHostAddresses && function.Blocks.Any(static block => block.Instructions.Any(IsProduct)))
        {
            new SteppedProducts(function).Run();
        }
    }

    /// <summary>What becomes of a value of the loop from one turn to the next.</summary>
    /// <param name="Step">How much more it is.</param>
    /// <param name="HasProduct">Whether a product is computed for it.</param>
    private readonly record struct Course(long Step, bool HasProduct);

    private void Run()
    {
        var latches = new Dictionary<int, List<int>>();
        foreach (int b in _dominators.Order)
        {
            foreach (int header in _dominators.Successors[b])
            {
                if (_dominators.IsDominatedBy(b, header))
                {
                    (latches.TryGetValue(header, out var known) ? known : latches[header] = []).Add(b);
                }
            }
        }

        foreach (var (header, from) in latches)
        {
            if (from is [var latch] && BlocksOf(header, latch) is var blocks && !blocks.Any(b => b != header && latches.ContainsKey(b)))
            {
                Step(_function.Blocks[header], _function.Blocks[latch], blocks);
            }
        }
    }

    /// <summary>The blocks of a loop: those from which its end is reached without its start.</summary>
    private HashSet<int> BlocksOf(int header, int latch)
    {
        var blocks = new HashSet<int> { header };
        var next = new Stack<int>([latch]);
        while (next.TryPop(out int b))
        {
            if (blocks.Add(b))
            {
                foreach (int before in _dominators.Order)
                {
                    if (Array.IndexOf(_dominators.Successors[before], b) >= 0)
                    {
                        next.Push(before);
                    }
                }
            }
        }

        return blocks;
    }

    private void Step(BasicBlock header, BasicBlock latch, HashSet<int> blocks)
    {
        var inLoop = new List<Instruction>();
        foreach (int b in _dominators.Order)
        {
            if (blocks.Contains(b))
            {
                inLoop.AddRange(_function.Blocks[b].Instructions);
            }
        }

        if (!inLoop.Exists(IsProduct) || inLoop.Exists(static i => i is CallInst { IntrinsicName: null }))
        {
            return;
        }

        var courses = new Dictionary<Value, Course>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in inLoop)
        {
            if (CourseOf(instruction, header, latch, courses, value => value is Instruction { Parent: var parent } && blocks.Contains(parent.Index)) is { } course)
            {
                courses[instruction] = course;
            }
        }

        // From the last: whether something takes a value itself, and not only what is stepped in its place
        var isTaken = new HashSet<Value>(ReferenceEqualityComparer.Instance);
        var stepped = new List<Instruction>();
        foreach (var instruction in inLoop.AsEnumerable().Reverse())
        {
            if (!courses.TryGetValue(instruction, out var course) ||
                !UsersOf(instruction).Exists(user => !courses.ContainsKey(user) || (IsApart(user) && isTaken.Contains(user)) || (user is PhiInst)))
            {
                continue;
            }

            isTaken.Add(instruction);
            if (course.HasProduct && !IsApart(instruction) && instruction is not PhiInst && _dominators.IsDominatedBy(latch.Index, instruction.Parent.Index))
            {
                stepped.Add(instruction);
            }
        }

        if (stepped.Count is 0 or > Most || !AreFewBefore(stepped, courses))
        {
            return;
        }

        var starts = new Dictionary<(Value, BasicBlock), Value>();
        foreach (var instruction in stepped)
        {
            Replace(instruction, courses, starts, header, latch);
        }

        // What only the products were computed from
        foreach (var instruction in inLoop.AsEnumerable().Reverse())
        {
            if (courses.ContainsKey(instruction) && UsersOf(instruction).Count == 0)
            {
                Remove(instruction);
            }
        }
    }

    /// <summary>Whether few instructions are to be computed before a loop, each once however many of the others take it.</summary>
    private static bool AreFewBefore(List<Instruction> stepped, Dictionary<Value, Course> courses)
    {
        var before = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        var next = new Stack<Instruction>(stepped);
        while (before.Count <= MostBefore && next.TryPop(out var instruction))
        {
            if (instruction is not PhiInst && before.Add(instruction))
            {
                foreach (var operand in instruction.Operands.Where(courses.ContainsKey))
                {
                    next.Push((Instruction)operand);
                }
            }
        }

        return before.Count <= MostBefore;
    }

    private Course? CourseOf(Instruction instruction, BasicBlock header, BasicBlock latch, Dictionary<Value, Course> courses, Func<Value, bool> isOfLoop)
    {
        if (instruction.Type is not (PointerType or IntType { Bits: 32 or 64 }))
        {
            return null;
        }

        switch (instruction)
        {
            // A counter: what it is at the start, and a constant more at each turn
            case PhiInst phi when phi.Parent == header && Array.IndexOf(phi.IncomingBlocks, latch) is >= 0 and var back:
                return phi.Operands[back] switch
                {
                    Instruction { Op: Opcode.Add, Operands: [var counter, ConstantInt by] } when counter == phi => new Course(by.SExtValue, false),
                    GetElementPtrInst { Operands: [var counter, ..] } gep when counter == phi && FunctionCompiler.OffsetOf(gep) is (var bytes, false) => new Course(bytes, false),
                    _ => null,
                };

            case GetElementPtrInst gep:
            {
                var indices = new List<(Value Index, long Size)>();
                FunctionCompiler.OffsetOf(gep, indices);
                if (Of(gep.Operands[0]) is not { } course)
                {
                    return null;
                }

                foreach (var (index, size) in indices)
                {
                    if (index.Type is not IntType { Bits: 64 } || Of(index) is not { } each)
                    {
                        return null;
                    }

                    course = new Course(unchecked(course.Step + (each.Step * size)), course.HasProduct || each.HasProduct || (each.Step != 0 && !IsShift(size)));
                }

                return IsStepped(course);
            }

            case { Op: Opcode.Add or Opcode.Sub, Operands: [var left, var right] } when Of(left) is { } first && Of(right) is { } second:
                return IsStepped(new Course(
                    unchecked(instruction.Op == Opcode.Add ? first.Step + second.Step : first.Step - second.Step), first.HasProduct || second.HasProduct));

            case { Op: Opcode.Mul, Operands: [var factor, ConstantInt by] } when Of(factor) is { } course:
                return IsStepped(new Course(unchecked(course.Step * by.SExtValue), course.HasProduct || (course.Step != 0 && !IsShift(by.SExtValue))));

            case { Op: Opcode.Shl, Operands: [var shifted, ConstantInt by] } when Of(shifted) is { } course && by.ZExtValue < 64:
                return IsStepped(course with { Step = unchecked(course.Step << (int)by.ZExtValue) });

            default:
                return null;
        }

        Course? Of(Value value) => courses.TryGetValue(value, out var course) ? course : isOfLoop(value) ? null : new Course(0, false);

        static Course? IsStepped(Course course) => course.Step == 0 ? null : course;
    }

    private static bool IsShift(long factor) => BitOperations.IsPow2(factor) || BitOperations.IsPow2(unchecked(-factor));

    private static bool IsProduct(Instruction instruction) => instruction switch
    {
        GetElementPtrInst gep => HasProduct(gep),
        { Op: Opcode.Mul, Type: IntType { Bits: 32 or 64 }, Operands: [_, ConstantInt by] } => !IsShift(by.SExtValue),
        _ => false,
    };

    private static bool HasProduct(GetElementPtrInst gep)
    {
        if (gep.Type is not PointerType || Array.TrueForAll(gep.Operands[1..], static index => index is ConstantInt))
        {
            return false;
        }

        var indices = new List<(Value Index, long Size)>();
        FunctionCompiler.OffsetOf(gep, indices);
        return indices.Exists(static index => !IsShift(index.Size));
    }

    /// <summary>Whether a value is a constant more than another, which most instructions that load can add themselves.</summary>
    private static bool IsApart(Instruction instruction) => instruction switch
    {
        GetElementPtrInst gep => !FunctionCompiler.OffsetOf(gep).HasVariable,
        { Op: Opcode.Add, Operands: [_, ConstantInt] } => true,
        _ => false,
    };

    /// <summary>Puts a variable of the loop in the place of a value: computed before the loop, and stepped at the end of each turn.</summary>
    private void Replace(
        Instruction instruction,
        Dictionary<Value, Course> courses,
        Dictionary<(Value, BasicBlock), Value> starts,
        BasicBlock header,
        BasicBlock latch)
    {
        var counters = header.Instructions.OfType<PhiInst>().ToArray();
        var from = counters[0].IncomingBlocks.Distinct().ToArray();
        var phi = new PhiInst { Type = instruction.Type, Op = Opcode.Phi, IncomingBlocks = from };
        Put(phi, header, 0, instruction);

        var step = new ConstantInt { Type = instruction.Type is PointerType ? FunctionLowering.IntegerOf(64) : instruction.Type, Value = Cut(courses[instruction].Step, instruction.Type) };
        Instruction next = instruction.Type is PointerType
            ? new GetElementPtrInst { Type = instruction.Type, Op = Opcode.GetElementPtr, SourceElementType = FunctionLowering.IntegerOf(8), Operands = [phi, step] }
            : new Instruction { Type = instruction.Type, Op = Opcode.Add, Operands = [phi, step] };
        Put(next, latch, latch.Instructions.Count - 1, instruction);
        SetOperands(phi, Array.ConvertAll(from, block => block == latch ? next : AtStart(instruction, block)));

        foreach (var user in UsersOf(instruction).ToArray())
        {
            SetOperands(user, Array.ConvertAll(user.Operands, operand => operand == instruction ? phi : operand));
            if (user is CallInst call && call.Callee == instruction)
            {
                UsersOf(instruction).Remove(call);
                UsersOf(phi).Add(call);
                call.Callee = phi;
            }
        }

        // What a value is where the counters are what they are when the loop is entered from a block: computed there once, also
        // where several take it
        Value AtStart(Value value, BasicBlock block)
        {
            if (value is not Instruction made || !courses.ContainsKey(value))
            {
                return value;
            }

            if (made is PhiInst counter)
            {
                return counter.Operands[Array.IndexOf(counter.IncomingBlocks, block)];
            }

            if (starts.TryGetValue((value, block), out var start))
            {
                return start;
            }

            var operands = Array.ConvertAll(made.Operands, operand => AtStart(operand, block));
            if (Known(made, operands) is not { } known)
            {
                Instruction copy = made is GetElementPtrInst gep
                    ? new GetElementPtrInst { Type = made.Type, Op = made.Op, SourceElementType = gep.SourceElementType }
                    : new Instruction { Type = made.Type, Op = made.Op };
                Put(copy, block, block.Instructions.Count - 1, instruction);
                SetOperands(copy, operands);
                known = copy;
            }

            return starts[(value, block)] = known;
        }
    }

    /// <summary>What an instruction gives of operands that say it already: most loops start at 0.</summary>
    private static Value? Known(Instruction instruction, Value[] operands) => (instruction.Op, operands) switch
    {
        (Opcode.Add, [var value, ConstantInt { IsZero: true }]) => value,
        (Opcode.Add, [ConstantInt { IsZero: true }, var value]) => value,
        (Opcode.Sub, [var value, ConstantInt { IsZero: true }]) => value,
        (Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Shl, [ConstantInt left, ConstantInt right]) => new ConstantInt
        {
            Type = instruction.Type,
            Value = Cut(
                unchecked(instruction.Op switch
                {
                    Opcode.Add => left.SExtValue + right.SExtValue,
                    Opcode.Sub => left.SExtValue - right.SExtValue,
                    Opcode.Mul => left.SExtValue * right.SExtValue,
                    _ => left.SExtValue << (int)right.ZExtValue,
                }),
                instruction.Type),
        },
        (Opcode.GetElementPtr, [var pointer, .. var indices]) when Array.TrueForAll(indices, static index => index is ConstantInt { IsZero: true }) => pointer,
        _ => null,
    };

    private static UInt128 Cut(long value, IRType type) => type is IntType { Bits: 32 } ? unchecked((uint)value) : unchecked((ulong)value);

    private List<Instruction> UsersOf(Value value)
    {
        if (!_users.TryGetValue(value, out var users))
        {
            _users[value] = users = [];
        }

        return users;
    }

    private static void Put(Instruction instruction, BasicBlock block, int place, Instruction asOf)
    {
        (instruction.Parent, instruction.Location) = (block, asOf.Location);
        block.Instructions.Insert(place, instruction);
    }

    private void SetOperands(Instruction instruction, Value[] operands)
    {
        foreach (var operand in instruction.Operands)
        {
            UsersOf(operand).Remove(instruction);
        }

        instruction.Operands = operands;
        foreach (var operand in operands)
        {
            UsersOf(operand).Add(instruction);
        }
    }

    private void Remove(Instruction instruction)
    {
        SetOperands(instruction, []);
        instruction.Parent.Instructions.Remove(instruction);
    }
}
