using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>Takes one bit of a vector or a number from the element that has it, where the IR takes it from all bits as truth values.</summary>
/// <remarks>
/// <para>LLVM asks for the lowest bit of an element in this way: <c>trunc i8 (extractelement &lt;8 x i8&gt; %v, 3) to i1</c> becomes the element 24 of
/// <c>bitcast &lt;8 x i8&gt; %v to &lt;64 x i1&gt;</c>. A structure of eight <c>bool</c>s that Rust compares as a whole before it looks at the fields is such a vector.</para>
/// <para>A vector of truth values has a whole lane for each here, and would be eight times as large as the vector that it is the bits of.</para>
/// </remarks>
internal sealed class BitsOfVectors : FunctionRewriting
{
    private BitsOfVectors(Function function) : base(function)
    {
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Exists(static block => block.Instructions.Exists(static instruction => IsOfBits(instruction, out _, out _))))
        {
            new BitsOfVectors(function).ReplaceEach(static (instruction, code) => IsOfBits(instruction, out var source, out int bit) ? BitOf(source, bit, code) : null);
        }
    }

    /// <summary>Whether an instruction takes a bit of something that is no truth value or vector of them, and which.</summary>
    private static bool IsOfBits(Instruction instruction, out Value source, out int bit)
    {
        if (instruction is
            {
                Op: Opcode.ExtractElement,
                Operands: [Instruction { Op: Opcode.BitCast, Type: VectorType { Element: IntType { Bits: 1 } } bits, Operands: [var of] }, ConstantInt { Value: var at }],
            } && !FunctionCompiler.IsMask(of.Type) && at < (UInt128)bits.Count &&
            FunctionCompiler.ElementBits(of.Type is VectorType vector ? vector.Element : of.Type) > 0)
        {
            (source, bit) = (of, (int)at);
            return true;
        }

        (source, bit) = (instruction, 0);
        return false;
    }

    private static Instruction BitOf(Value source, int bit, List<Instruction> code)
    {
        var element = source.Type is VectorType of ? of.Element : source.Type;
        int width = FunctionCompiler.ElementBits(element);
        var integer = FunctionLowering.IntegerOf(width);
        if (element is not IntType)
        {
            source = Append(code, new Instruction
            {
                Type = source.Type is VectorType { Count: var count } ? Aggregates.VectorOf(integer, count) : integer,
                Op = Opcode.BitCast,
                Operands = [source],
            });
        }

        // (the first element has the lowest bits)
        if (source.Type is VectorType)
        {
            source = Append(code, new Instruction
            {
                Type = integer,
                Op = Opcode.ExtractElement,
                Operands = [source, new ConstantInt { Type = FunctionLowering.IntegerOf(64), Value = (uint)(bit / width) }],
            });
        }

        if (bit % width is > 0 and var by)
        {
            source = Append(code, new Instruction { Type = integer, Op = Opcode.LShr, Operands = [source, new ConstantInt { Type = integer, Value = (uint)by }] });
        }

        return Append(code, new Instruction { Type = FunctionLowering.IntegerOf(1), Op = Opcode.Trunc, Operands = [source] });
    }
}
