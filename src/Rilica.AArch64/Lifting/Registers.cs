using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>
/// The registers and flags of machine code as values of the IR, each of which is written once (the way of Braun and
/// others, "Simple and Efficient Construction of Static Single Assignment Form"): a block is asked for what a register
/// has at its end, and asks those before it where it does not write the register itself. Where several lead to it, a phi
/// joins what each has.
/// </summary>
/// <remarks>
/// <para>
/// A block that a loop leads back to is written before all that comes before it is, and its phis are completed when the
/// others are. Most of them join a value with itself, since a loop leaves most registers alone, and until that is known
/// nothing can be said of the value: not that it is a constant, nor what a comparison left in the flags. So a function is
/// translated twice, and the second time the phis are not made that the first showed to join nothing.
/// </para>
/// <para>
/// What was one value the first time need not be one the second time: where more is known of a register, a copy of it may
/// be written in another way. So the second translation looks at what it took for the same (<see cref="Mistaken"/>), and
/// where it is not, the function is translated once more with a phi there.
/// </para>
/// <para>
/// The blocks are written in an order in which one of those before each comes before it (a reverse postorder). Nothing is
/// asked by recursion: a function may have thousands of blocks in a row.
/// </para>
/// </remarks>
/// <param name="predecessors">The blocks that lead to each, in the order in which they are written.</param>
/// <param name="joinsNothing">
/// The places, by block and register, where an earlier translation of the same blocks found that all that lead there have
/// the same value; empty for the first.
/// </param>
internal sealed class Registers(Dictionary<BasicBlock, BasicBlock[]> predecessors, IReadOnlySet<(int Block, int Register)> joinsNothing)
{
    /// <summary>The numbers of the general registers with a name: the one with the way back, and the stack pointer.</summary>
    public const int LinkRegister = 30, StackPointer = 31;

    /// <summary>The numbers of the flags, which are of one bit.</summary>
    public const int Negative = 32, Zero = 33, Carry = 34, Overflow = 35;

    /// <summary>
    /// What no processor has a register for: the position of the machine's stack as others find it, which is that of the
    /// stack pointer only where this function has said so.
    /// </summary>
    public const int StackPosition = 36;

    /// <summary>
    /// What an exclusive load notes for the store that follows it (<c>FunctionLifter.Atomics.cs</c>): the address, and the
    /// value that was there. No function has these from its caller, nor gives them to anyone.
    /// </summary>
    public const int ReservedAddress = 37, ReservedValue = 38;

    /// <summary>
    /// The first of the 32 vector registers, which are of 128 bits. Each has one type here (<see cref="IRTypes.Whole"/>),
    /// whatever its elements are taken for: the vector that was computed is a step before it, which whoever reads the
    /// register goes back to (<see cref="InstructionBuilder.Reinterpret"/>).
    /// </summary>
    public const int FirstVector = 39;

    public const int VectorRegisters = 32;

    public const int Count = FirstVector + VectorRegisters;

    private readonly Dictionary<(BasicBlock Block, int Register), Value> _atEnd = [];
    private readonly List<(int Register, PhiInst Phi)> _phis = [];

    /// <summary>What was taken for the value of a register where the earlier translation says that there is one only.</summary>
    private readonly List<(BasicBlock Block, int Register, Value Value)> _taken = [];

    /// <summary>
    /// The places of <c>joinsNothing</c> where different values lead after all, once <see cref="Finish"/> has looked: what was
    /// translated with one of them is wrong.
    /// </summary>
    public HashSet<(int Block, int Register)> Mistaken { get; } = [];

    /// <summary>The registers that are written anywhere, a bit for each.</summary>
    public UInt128 Written { get; private set; }

    public static IRType TypeOf(int register) => register switch
    {
        >= FirstVector => IRTypes.Whole,
        >= Negative and <= Overflow => IRTypes.I1,
        _ => IRTypes.I64,
    };

    public void Write(BasicBlock block, int register, Value value)
    {
        _atEnd[(block, register)] = value;
        Written |= UInt128.One << register;
    }

    /// <summary>What a register has where the function begins, which is no writing of it.</summary>
    public void Begin(BasicBlock entry, int register, Value value) => _atEnd[(entry, register)] = value;

    /// <summary>Tells of a block that is not one of the machine code's, and of the one that leads to it.</summary>
    public void Add(BasicBlock block, BasicBlock before) => predecessors.Add(block, [before]);

    /// <summary>The blocks that lead to another.</summary>
    public BasicBlock[] Before(BasicBlock block) => predecessors[block];

    /// <summary>What a register has at the end of what is written of a block.</summary>
    public Value Read(BasicBlock block, int register)
    {
        // Along the blocks before it, as long as there is nothing to join
        var passed = new List<BasicBlock>();
        Value? value;
        for (var at = block; !_atEnd.TryGetValue((at, register), out value); at = predecessors[at][0])
        {
            var before = predecessors[at];
            if (before.Length == 0)
            {
                throw new InvalidOperationException($"register {register} has no value where the function begins");
            }

            passed.Add(at);
            if (before.Length > 1 && !joinsNothing.Contains((at.Index, register)))
            {
                var phi = new PhiInst { Op = Opcode.Phi, Type = TypeOf(register), IncomingBlocks = before, Parent = at };
                _phis.Add((register, phi));
                value = phi;
                break;
            }
        }

        foreach (var one in passed)
        {
            _atEnd[(one, register)] = value;
            if (predecessors[one].Length > 1 && !(value is PhiInst made && made.Parent == one))
            {
                _taken.Add((one, register, value));
            }
        }

        return value;
    }

    /// <summary>
    /// Completes the phis, once every block is written, and puts those that join different values at the starts of their
    /// blocks.
    /// </summary>
    /// <param name="replaced">Gets, for each phi that joins one value with itself, that value.</param>
    /// <returns>The places where all have the same.</returns>
    public HashSet<(int Block, int Register)> Finish(Dictionary<Value, Value> replaced)
    {
        // (the lists grow while they are gone through: what a phi joins may be another)
        for (int i = 0, taken = 0; i < _phis.Count || taken < _taken.Count;)
        {
            if (i < _phis.Count)
            {
                var (register, phi) = _phis[i++];
                phi.Operands = [.. phi.IncomingBlocks.Select(block => Read(block, register))];
            }
            else
            {
                var (block, register, _) = _taken[taken++];
                Array.ForEach(predecessors[block], before => Read(before, register));
            }
        }

        FindCycles(replaced);

        // One that falls away may be all that made another different
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var (_, phi) in _phis)
            {
                if (!replaced.ContainsKey(phi) && OnlyValueOf(phi, replaced) is { } same)
                {
                    replaced.Add(phi, same);
                    changed = true;
                }
            }
        }

        // (what of them was read above is there: nothing is added to the lists here)
        foreach (var (block, register, value) in _taken)
        {
            if (!Array.TrueForAll(predecessors[block], before => AreSame(Replaced(Read(before, register), replaced), Replaced(value, replaced))))
            {
                Mistaken.Add((block.Index, register));
            }
        }

        var joinNothing = new HashSet<(int, int)>(joinsNothing);
        foreach (var (register, phi) in _phis)
        {
            if (replaced.ContainsKey(phi))
            {
                joinNothing.Add((phi.Parent.Index, register));
            }
            else
            {
                phi.Parent.Instructions.Insert(0, phi);
            }
        }

        return joinNothing;
    }

    /// <summary>
    /// Finds the phis that join one value with each other: where jumps by a table lead from each of several places to all
    /// of them, each has the others among what it joins, and none falls away by itself. So here all are taken to have
    /// nothing but what comes to them from outside, until two values do.
    /// </summary>
    private void FindCycles(Dictionary<Value, Value> replaced)
    {
        var found = new Dictionary<Value, Value>(ReferenceEqualityComparer.Instance);
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var (_, phi) in _phis)
            {
                var known = found.GetValueOrDefault(phi);
                if (ReferenceEquals(known, phi))
                {
                    continue;
                }

                var only = known;
                foreach (var operand in phi.Operands)
                {
                    // (one of which nothing is known yet says nothing)
                    var value = operand is PhiInst ? found.GetValueOrDefault(operand) : operand;
                    if (value is not null && !ReferenceEquals(value, phi) && (only ??= value) != value && !AreSame(only, value))
                    {
                        only = phi;
                        break;
                    }
                }

                if (only is not null && !ReferenceEquals(only, known))
                {
                    found[phi] = only;
                    changed = true;
                }
            }
        }

        foreach (var (phi, value) in found)
        {
            if (!ReferenceEquals(phi, value))
            {
                replaced.Add(phi, value);
            }
        }
    }

    private static Value? OnlyValueOf(PhiInst phi, Dictionary<Value, Value> replaced)
    {
        Value? only = null;
        foreach (var operand in phi.Operands)
        {
            var value = Replaced(operand, replaced);
            if (ReferenceEquals(value, phi) || (only is not null && AreSame(only, value)))
            {
                continue;
            }

            if (only is not null)
            {
                return null;
            }

            only = value;
        }

        return only;
    }

    /// <summary>What stands for a value in the end.</summary>
    public static Value Replaced(Value value, Dictionary<Value, Value> replaced)
    {
        while (replaced.TryGetValue(value, out var other))
        {
            value = other;
        }

        return value;
    }

    /// <summary>Whether two values are one, or constants that say the same.</summary>
    public static bool AreSame(Value one, Value other) =>
        ReferenceEquals(one, other) ||
        (one is ConstantInt left && other is ConstantInt right && left.Value == right.Value && left.Bits == right.Bits) ||
        (one is ConstantUndef && other is ConstantUndef) ||
        (one is ConstantZero && other is ConstantZero) ||
        (one is ConstantBytes some && other is ConstantBytes others && some.Data.AsSpan().SequenceEqual(others.Data)) ||
        (one is ConstantExpr first && other is ConstantExpr second && first.Op == second.Op && first.Operands.Length == second.Operands.Length &&
            first.Operands.Zip(second.Operands).All(static pair => AreSame(pair.First, pair.Second)));
}
