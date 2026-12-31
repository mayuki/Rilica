using System.Runtime.InteropServices;
using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Volatile accesses to addresses that may not be aligned, though the program says that they are.</summary>
/// <remarks>
/// <para>C leaves such an access undefined, and machine code has a plain load or store for it, which takes any address: LZO copies 4
/// and 8 bytes from anywhere to anywhere so. The JIT has an instruction for Arm64 that also orders accesses between threads, and that
/// one faults where the address is no multiple of the size. So the runtime looks at the address
/// (<c>Ops.LoadVolatile32</c>) wherever it is not known to be one.</para>
/// <para>That and a barrier for each access took LZO's compression 1.64 times the instructions of native code. All that a program needs of a
/// volatile access is that it takes place each time. The JIT leaves out a load where it has the value from another access to the address, and
/// takes it out of a loop that does not change the address. Where neither can be, a plain access is as good (<see cref="FindPlain"/>).</para>
/// <para>The fields of structures are taken to be aligned (<see cref="MayMissAlignment"/>): Lua's interpreter reads some in each call, and
/// looking at their addresses took a tenth more instructions.</para>
/// </remarks>
internal static class VolatileAccesses
{
    /// <summary>A place in memory: a pointer, what is added to it, and how many bytes are read or written there.</summary>
    private readonly record struct Place(Value Base, long Constant, (Value? Index, long Scale) First, (Value? Index, long Scale) Second, long Size);

    /// <summary>
    /// Finds those for which a plain access is as good: to whose address the function has no other, and that are in a loop that changes it. Nothing
    /// before the code is emitted knows of it, so that they are neither moved nor left out as other loads are.
    /// </summary>
    public static IReadOnlySet<Instruction> FindPlain(ModuleCompiler module, FunctionControlFlow flow)
    {
        var plain = new HashSet<Instruction>();
        var instructions = flow.Function.Blocks.SelectMany(static block => block.Instructions);
        var accesses = instructions.Where(instruction => MayMissAlignment(module, instruction)).ToList();
        if (accesses.Count == 0)
        {
            return plain;
        }

        // How often each place is read or written, and which values are used: the JIT does not load what is not
        var places = new Dictionary<Place, int>();
        var used = new HashSet<Value>();
        foreach (var instruction in instructions)
        {
            used.UnionWith(instruction.Operands);
            if (instruction is LoadInst or StoreInst && PlaceOf(instruction) is { } place)
            {
                CollectionsMarshal.GetValueRefOrAddDefault(places, place, out _)++;
            }
        }

        plain.UnionWith(accesses.Where(access =>
            (access is StoreInst || used.Contains(access)) && PlaceOf(access) is { } place && places[place] == 1 &&
            IsChangedIn(flow.Dominators.InnermostLoopOf(access.Parent.Index), PointerOf(access), [])));
        return plain;
    }

    /// <summary>Whether a volatile access may be to an address that is not aligned, though it says so.</summary>
    public static bool MayMissAlignment(ModuleCompiler module, Instruction instruction)
    {
        int align = instruction switch
        {
            LoadInst { IsVolatile: true, Ordering: AtomicOrdering.NotAtomic } load => load.Align,
            StoreInst { IsVolatile: true, Ordering: AtomicOrdering.NotAtomic } store => store.Align,
            _ => 0,
        };
        long size = align == 0 ? 0 : SizeOf(instruction);

        // (a kernel has thousands of them, and all are aligned)
        if (size is not (2 or 4 or 8) || align < size || module.Options.Host == HostKind.Rulidot)
        {
            return false;
        }

        var pointer = PointerOf(instruction);
        var indices = new List<(Value Index, long Size)>();
        long offset = 0;
        while (pointer is GetElementPtrInst { Type: PointerType } address)
        {
            offset |= FunctionCompiler.OffsetOf(address, indices).Constant;
            pointer = address.Operands[0];
        }

        return indices.Aggregate(offset, static (bits, index) => bits | index.Size) % size != 0 || pointer switch
        {
            Constant variable => !module.Program.TryEvaluate(variable, out var place) || place.Number % (ulong)size != 0,
            AllocaInst local => local.Align < size,

            // Not at the pointer itself: a field, unless the pointer moves through an array
            _ => offset == 0 || IsComputedFromAddress(pointer, []),
        };
    }

    private static long SizeOf(Instruction access) => (access is StoreInst ? access.Operands[0].Type : access.Type).StoreSize;

    private static Value PointerOf(Instruction access) => access.Operands[access is StoreInst ? 1 : 0];

    /// <summary>
    /// Whether a pointer is one of several of which some are computed from others, as one is that a loop moves through an array, or is a
    /// local variable that code without optimizations keeps in memory, where that is not seen.
    /// </summary>
    private static bool IsComputedFromAddress(Value pointer, HashSet<Value> seen) => seen.Add(pointer) && pointer switch
    {
        GetElementPtrInst => true,
        PhiInst phi => Array.Exists(phi.Operands, operand => IsComputedFromAddress(operand, seen)),
        Instruction { Op: Opcode.Select, Operands: [_, var first, var second] } => IsComputedFromAddress(first, seen) || IsComputedFromAddress(second, seen),
        LoadInst { Operands: [AllocaInst] } => true,
        _ => false,
    };

    /// <summary>The place that a load or a store is of, or null if it is computed from more than two indices.</summary>
    private static Place? PlaceOf(Instruction access)
    {
        var indices = new List<(Value Index, long Size)>();
        long constant = 0;
        var pointer = PointerOf(access);
        while (pointer is GetElementPtrInst { Type: PointerType } address)
        {
            constant += FunctionCompiler.OffsetOf(address, indices).Constant;
            pointer = address.Operands[0];
        }

        return indices.Count > 2 ? null : new Place(pointer, constant, indices.ElementAtOrDefault(0), indices.ElementAtOrDefault(1), SizeOf(access));
    }

    /// <summary>Whether a value is computed from one that is set in a loop, by one way or another through it.</summary>
    private static bool IsChangedIn(IReadOnlySet<int> loop, Value value, HashSet<Value> seen) =>
        value is Instruction instruction && loop.Contains(instruction.Parent.Index) && seen.Add(instruction) &&
        (instruction is PhiInst || Array.Exists(instruction.Operands, operand => IsChangedIn(loop, operand, seen)));
}
