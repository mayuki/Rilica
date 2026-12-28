using System.Buffers.Binary;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>Puts what a variable that is never written holds in the place of a load from a place in it that is known.</summary>
/// <remarks>
/// LLVM does so where the variable is of the same file. The coefficients of a C library's <c>pow</c>, <c>exp</c> and <c>log</c> are in files
/// of their own, though, and no compiler of a single file knows them; here is the whole program. The JIT has a number of its code in one
/// instruction or as an operand of one, on every processor, while the variable is somewhere in the program's memory: Arm64 makes its address
/// first, with nothing to add an offset beyond 32 KB in a load.
/// </remarks>
internal sealed class ConstantsInPlace(LinkedProgram program)
{
    /// <summary>The bytes of the variables that were asked for, and in order the places of the addresses in them.</summary>
    private readonly Dictionary<GlobalVariable, (byte[] Bytes, int[] Addresses)> _contents = new(ReferenceEqualityComparer.Instance);

    public void Run(Function function)
    {
        var known = new Dictionary<Value, Constant>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
        {
            if (instruction is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } load && NumberAt(load.Operands[0], load.Type) is { } number)
            {
                known[load] = number;
            }
        }

        if (known.Count == 0)
        {
            return;
        }

        foreach (var block in function.Blocks)
        {
            block.Instructions.RemoveAll(known.ContainsKey);
            foreach (var instruction in block.Instructions)
            {
                if (Array.Exists(instruction.Operands, known.ContainsKey))
                {
                    instruction.Operands = Array.ConvertAll(instruction.Operands, operand => known.TryGetValue(operand, out var number) ? number : operand);
                }
            }
        }
    }

    /// <summary>The number of a type that is at an address in every run of the program, if it is as good in the code as in memory.</summary>
    private Constant? NumberAt(Value address, IRType type)
    {
        int size = type switch
        {
            IntType { Bits: 8 or 16 or 32 or 64 } integer => integer.Bits / 8,
            FloatType { Bits: 32 or 64 } real => real.Bits / 8,
            _ => 0,
        };
        if (size == 0 || PlaceOf(address) is not var (variable, offset))
        {
            return null;
        }

        if (!_contents.TryGetValue(variable, out var contents))
        {
            var bytes = new byte[variable.ValueType.Size];
            var addresses = new List<int>();
            program.WriteBytes(variable.Initializer!, bytes, addresses);
            addresses.Sort();
            _contents[variable] = contents = (bytes, [.. addresses]);
        }

        // (an address is known only when the program is loaded)
        if (offset < 0 || offset > contents.Bytes.Length - size || HasAddress(contents.Addresses, (int)offset, size))
        {
            return null;
        }

        var data = contents.Bytes.AsSpan((int)offset, size);
        if (type is FloatType)
        {
            // (not every bit of what is no number is kept by a constant)
            double value = size == 4 ? BinaryPrimitives.ReadSingleLittleEndian(data) : BinaryPrimitives.ReadDoubleLittleEndian(data);
            return double.IsNaN(value) ? null : new ConstantFloat { Type = type, Value = value };
        }

        ulong bits = size switch
        {
            1 => data[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(data),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(data),
        };
        return IsShort(bits) ? new ConstantInt { Type = type, Value = bits } : null;
    }

    private static bool HasAddress(int[] addresses, int offset, int size)
    {
        int next = Array.BinarySearch(addresses, offset - sizeof(long) + 1);
        next = next < 0 ? ~next : next;
        return next < addresses.Length && addresses[next] < offset + size;
    }

    /// <summary>
    /// Whether Arm64 makes a number in two instructions, 16 bits with each, from nothing but zeros or nothing but ones: a number of 64 bits may take
    /// four, and a load is better then.
    /// </summary>
    private static bool IsShort(ulong number)
    {
        int zeros = 0, ones = 0;
        for (int i = 0; i < 64; i += 16)
        {
            zeros += (ushort)(number >> i) == 0 ? 1 : 0;
            ones += (ushort)(number >> i) == ushort.MaxValue ? 1 : 0;
        }

        return int.Max(zeros, ones) >= 2;
    }

    /// <summary>The variable that is never written and the offset in it, if an address is that in every run.</summary>
    private (GlobalVariable Variable, long Offset)? PlaceOf(Value address)
    {
        long offset = 0;
        while (address is GetElementPtrInst { Type: PointerType } element && FunctionCompiler.OffsetOf(element) is (var more, false))
        {
            (offset, address) = (offset + more, element.Operands[0]);
        }

        var from = address;
        while (from is ConstantExpr { Op: Opcode.GetElementPtr } step)
        {
            from = step.Operands[0];
        }

        // (what has a section of its own may be found by the section's bounds, and written by what knows them)
        if (from is not GlobalVariable { Resolved: GlobalVariable { IsConstant: true, IsThreadLocal: false, Section: null, IsDeclaration: false } variable })
        {
            return null;
        }

        return (variable, offset + (address == from ? 0 : (long)(ulong)(program.Evaluate((Constant)address).Number - program.Evaluate(variable).Number)));
    }
}
