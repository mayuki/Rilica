using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>Puts what a variable that is never written holds in the place of a load from a place in it that is known.</summary>
/// <remarks>
/// LLVM does so where the variable is of the same file. The polynomials of a C library's <c>pow</c>, <c>exp</c> and <c>log</c> are in files of
/// their own, and so are many tables that several files share: the whole program is here. A number of 64 bits or fewer is in the code then, or
/// beside it, where one instruction finds it; the variable is at an address of the program's memory, which takes one or two more.
/// </remarks>
internal sealed class ConstantsInPlace
{
    private readonly LinkedProgram _program;

    /// <summary>The bytes of the variables that were asked for, and which of them the program's addresses are at.</summary>
    private readonly ConditionalWeakTable<GlobalVariable, Tuple<byte[], int[]>> _bytes = [];

    public ConstantsInPlace(LinkedProgram program) => _program = program;

    public void Run(Function function)
    {
        Dictionary<Value, Constant>? known = null;
        foreach (var block in function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is LoadInst { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic } load && NumberAt(load.Operands[0], load.Type) is { } number)
                {
                    (known ??= new(ReferenceEqualityComparer.Instance))[load] = number;
                }
            }
        }

        if (known is null)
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

    private Constant? NumberAt(Value address, IRType type)
    {
        int size = type switch
        {
            IntType { Bits: 8 or 16 or 32 or 64 } number => number.Bits / 8,
            FloatType { Bits: 32 or 64 } number => number.Bits / 8,
            _ => 0,
        };
        if (size == 0 || PlaceOf(address) is not var (variable, offset))
        {
            return null;
        }

        var (bytes, addresses) = _bytes.GetValue(variable, BytesOf);
        if (offset < 0 || offset + size > bytes.Length || Array.Exists(addresses, at => at < offset + size && at + 8 > offset))
        {
            return null;
        }

        var data = bytes.AsSpan((int)offset, size);
        ulong bits = size switch
        {
            1 => data[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(data),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(data),
        };
        double value = size == 4 ? BitConverter.UInt32BitsToSingle((uint)bits) : BitConverter.UInt64BitsToDouble(bits);
        return type is IntType ? new ConstantInt { Type = type, Value = bits }
            : double.IsNaN(value) ? null
            : new ConstantFloat { Type = type, Value = value };
    }

    private Tuple<byte[], int[]> BytesOf(GlobalVariable variable)
    {
        var bytes = new byte[variable.ValueType.Size];
        var addresses = new List<int>();
        _program.WriteBytes(variable.Initializer!, bytes, addresses);
        return new(bytes, [.. addresses]);
    }

    /// <summary>The variable that is never written, and the place in it, that an address of numbers alone is of.</summary>
    private (GlobalVariable Variable, long Offset)? PlaceOf(Value address)
    {
        long offset = 0;
        while (address is GetElementPtrInst { Type: PointerType } gep && FunctionCompiler.OffsetOf(gep) is (var constant, false))
        {
            (offset, address) = (offset + constant, gep.Operands[0]);
        }

        var from = address;
        while (from is ConstantExpr { Op: Opcode.GetElementPtr } step)
        {
            from = step.Operands[0];
        }

        return from is GlobalVariable { Resolved: GlobalVariable { IsThreadLocal: false, Section: null, IsDeclaration: false, IsConstant: true } variable }
            ? (variable, offset + (address == from ? 0 : (long)(ulong)(_program.Evaluate((Constant)address).Number - _program.Evaluate(variable).Number)))
            : null;
    }
}
