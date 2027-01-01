using System.Text;

namespace Rilica.IR;

/// <summary>Anything an instruction can have as an operand.</summary>
public abstract class Value
{
    public required IRType Type { get; init; }
    public string? Name { get; set; }
}

/// <summary>A formal parameter of a function.</summary>
public sealed class Argument : Value
{
    public required int Index { get; init; }
    public ParameterAttributes Attributes { get; init; }

    public override string ToString() => $"%{Name ?? Index.ToString()}";
}

/// <summary>What the IR says of a parameter of a function, or of an argument at a call.</summary>
public readonly record struct ParameterAttributes
{
    /// <summary>The pointee type of a structure passed by value (<c>byval</c>): the caller passes a copy.</summary>
    public IRType? ByValType { get; init; }

    /// <summary>The alignment of the <c>byval</c> copy in bytes, or 0.</summary>
    public int ByValAlign { get; init; }

    /// <summary>The type of the structure result that the callee writes to where the pointer says (<c>sret</c>), or null.</summary>
    public IRType? StructReturnType { get; init; }

    /// <summary>The pointer is where the callee writes its structure result (<c>sret</c>).</summary>
    public bool IsStructReturn => StructReturnType is not null;

    /// <summary>The callee expects a narrow integer zero-extended to its register (<c>zeroext</c>).</summary>
    public bool ZeroExtend { get; init; }

    /// <summary>The callee expects a narrow integer sign-extended to its register (<c>signext</c>).</summary>
    public bool SignExtend { get; init; }
}

public sealed class BasicBlock : Value
{
    public Function Parent { get; internal set; } = null!;

    /// <summary>The position of the block in its function.</summary>
    public int Index { get; internal set; }

    /// <summary>
    /// The address of the block (<see cref="BlockAddress"/>), by which an <c>indirectbr</c> finds it: a number that no
    /// other block of the function has, from 1 so that no block's address is null, and 0 for one whose address nothing takes.
    /// The blocks are numbered in the order in which their addresses are met, so that there are no gaps between the numbers.
    /// It is not the block's position, which changes: the program's data, with the addresses in it, is laid out before the
    /// function is compiled, and a rewriting of the function can put blocks before others then.
    /// </summary>
    public int Number { get; internal set; }

    public List<Instruction> Instructions { get; } = [];

    public Instruction Terminator => Instructions[^1];

    public override string ToString() => $"%{Name ?? ("bb" + Index)}";
}

/// <summary>A call's callee that is inline assembly.</summary>
public sealed class InlineAsm : Value
{
    private string[]? _statements;

    /// <summary>The template as the C code has it.</summary>
    public required string AsmString { get; init; }

    /// <summary>
    /// The statements of the template as an assembler takes them, without comments and without empty ones. What a template
    /// does is read from these.
    /// </summary>
    public IReadOnlyList<string> Statements => _statements ??= ReadStatements(AsmString);

    public required string Constraints { get; init; }
    public bool HasSideEffects { get; init; }
    public required FunctionType FunctionType { get; init; }

    /// <summary>Why no machine code could be made of it, in the words of LLVM's assembler; null where none was asked for.</summary>
    public string? Problem { get; init; }

    /// <summary>
    /// Takes comments out as LLVM's assembler does for all of its targets: <c>//</c> to the end of the line and what is
    /// between <c>/*</c> and <c>*/</c>, and a line's rest from <c>#</c> on where a statement would begin (after a
    /// mnemonic it is AArch64's sign of a number). <c>;</c> ends a statement as the end of a line does.
    /// </summary>
    private static string[] ReadStatements(string template)
    {
        var text = new StringBuilder(template.Length);
        bool isAtStart = true;
        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            var rest = template.AsSpan(i);
            if (rest.StartsWith("/*", StringComparison.Ordinal) && rest[2..].IndexOf("*/", StringComparison.Ordinal) is >= 0 and var length)
            {
                // (one without an end is an error to an assembler: it stays, and is no statement that anything knows)
                text.Append(' ');
                i += length + 3;
            }
            else if (rest.StartsWith("//", StringComparison.Ordinal) || (c == '#' && isAtStart))
            {
                int end = rest.IndexOfAny('\r', '\n');
                i = end < 0 ? template.Length : i + end - 1;
            }
            else
            {
                text.Append(c is ';' or '\r' ? '\n' : c);
                isAtStart = c is ';' or '\r' or '\n' || (isAtStart && char.IsWhiteSpace(c));
            }
        }

        return text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}

/// <summary>Metadata as an operand (debug intrinsics, scope declarations). Of its content only a string is read.</summary>
public sealed class MetadataValue : Value
{
    /// <summary>The string that the metadata is (the predicate of a constrained comparison), or null for any other.</summary>
    public string? Text { get; init; }
}

public abstract class Constant : Value;

/// <summary>
/// An integer constant of at most 128 bits, to which the value is kept zero-extended. A wider one is
/// <see cref="ConstantBytes"/>.
/// </summary>
public sealed class ConstantInt : Constant
{
    public required UInt128 Value { get; init; }

    public int Bits => ((IntType)Type).Bits;

    public ulong ZExtValue => (ulong)Value;

    /// <summary>The value sign-extended from its width to 64 bits (for widths up to 64).</summary>
    public long SExtValue
    {
        get
        {
            int bits = Bits;
            ulong raw = (ulong)Value;
            if (bits >= 64)
            {
                return (long)raw;
            }

            int shift = 64 - bits;
            return (long)(raw << shift) >> shift;
        }
    }

    public bool IsZero => Value == UInt128.Zero;

    public override string ToString() => $"{Type} {Value}";
}

public sealed class ConstantFloat : Constant
{
    /// <summary>The number, or the double nearest to it where the type has more digits than a double (fp128).</summary>
    public required double Value { get; init; }

    /// <summary>The bits of a number of 128 bits, which <see cref="Value"/> does not hold.</summary>
    public UInt128 QuadBits { get; init; }

    /// <summary>Whether every bit of the number is zero: the zero that is not negative.</summary>
    public bool IsZeroBits => Type is FloatType { Bits: 128 } ? QuadBits == UInt128.Zero : BitConverter.DoubleToUInt64Bits(Value) == 0;

    public override string ToString() => Type is FloatType { Bits: 128 } ? $"{Type} 0x{QuadBits:X32}" : $"{Type} {Value:R}";
}

/// <summary>The null pointer.</summary>
public sealed class ConstantNull : Constant
{
    public override string ToString() => "null";
}

/// <summary>A value of all zero bits of any type (<c>zeroinitializer</c>).</summary>
public sealed class ConstantZero : Constant
{
    public override string ToString() => "zeroinitializer";
}

/// <summary><c>undef</c> or <c>poison</c>. Compiled as zero.</summary>
public sealed class ConstantUndef : Constant
{
    public bool IsPoison { get; init; }
    public override string ToString() => IsPoison ? "poison" : "undef";
}

/// <summary>A constant array, structure or vector given by its elements.</summary>
public sealed class ConstantAggregate : Constant
{
    public required Constant[] Elements { get; init; }
}

/// <summary>
/// A constant array or vector of integers or floating point numbers, or an integer of more than 128 bits, as its bytes
/// (little-endian).
/// </summary>
public sealed class ConstantBytes : Constant
{
    public required byte[] Data { get; init; }
}

/// <summary>A constant expression: an operation over constants that a linker evaluates.</summary>
public sealed class ConstantExpr : Constant
{
    public required Opcode Op { get; init; }
    public required Constant[] Operands { get; init; }

    /// <summary>For <see cref="Opcode.GetElementPtr"/>: the type the indices step through.</summary>
    public IRType? SourceElementType { get; init; }

    /// <summary>For <see cref="Opcode.ICmp"/>.</summary>
    public IntPredicate Predicate { get; init; }
}

/// <summary>The address of a basic block (for <c>indirectbr</c>). It gives the block its <see cref="BasicBlock.Number"/>.</summary>
public sealed class BlockAddress : Constant
{
    public BlockAddress(Function function, BasicBlock block)
    {
        (Function, Block) = (function, block);
        function.NumberBlock(block);
    }

    public Function Function { get; }
    public BasicBlock Block { get; }
}

public enum Linkage
{
    External,
    AvailableExternally,
    LinkOnceAny,
    LinkOnceODR,
    WeakAny,
    WeakODR,
    Appending,
    Internal,
    Private,
    ExternalWeak,
    Common,
}

public enum Visibility
{
    Default,
    Hidden,
    Protected,
}

/// <summary>A symbol of a module: a variable, a function or an alias.</summary>
public abstract class GlobalValue : Constant
{
    public Module Parent { get; internal set; } = null!;
    public Linkage Linkage { get; init; }
    public Visibility Visibility { get; init; }

    /// <summary>True when the module only declares the symbol.</summary>
    public abstract bool IsDeclaration { get; }

    /// <summary>True when the symbol is visible to this module alone.</summary>
    public bool IsLocal => Linkage is Linkage.Internal or Linkage.Private;

    /// <summary>True for a definition that another definition of the same name replaces.</summary>
    public bool IsWeakDefinition =>
        Linkage is Linkage.WeakAny or Linkage.WeakODR or Linkage.LinkOnceAny or Linkage.LinkOnceODR or Linkage.Common;

    /// <summary>
    /// Set by the linker: the definition that this symbol stands for in the linked program (the symbol itself when it
    /// is that definition), or null when nothing defines it.
    /// </summary>
    public GlobalValue? Resolved { get; set; }

    public override string ToString() => $"@{Name}";
}

public sealed class GlobalVariable : GlobalValue
{
    /// <summary>The type of the variable's value (the pointee).</summary>
    public required IRType ValueType { get; init; }

    public Constant? Initializer { get; set; }

    public override bool IsDeclaration => Initializer is null;

    /// <summary>The variable is never written (<c>constant</c>).</summary>
    public bool IsConstant { get; init; }

    /// <summary>
    /// The alignment in bytes the object file gives the variable (explicit, or from its type). The linker raises that of a
    /// common variable to the largest of its definitions.
    /// </summary>
    public int Align { get; set; } = 1;

    /// <summary>The section named in the IR, or null.</summary>
    public string? Section { get; init; }

    public bool IsThreadLocal { get; init; }
}

public sealed class GlobalAlias : GlobalValue
{
    public Constant Aliasee { get; set; } = null!;
    public override bool IsDeclaration => false;

    /// <summary>True for an alias that module-level assembly declared and the linker made a symbol of.</summary>
    public bool IsFromAssembly { get; init; }
}

public sealed class Function : GlobalValue
{
    private int _numberedBlocks;

    public required FunctionType FunctionType { get; set; }
    public Argument[] Arguments { get; set; } = [];
    public List<BasicBlock> Blocks { get; } = [];

    public override bool IsDeclaration => Blocks.Count == 0;

    /// <summary>String attributes of the function (<c>"wasm-import-module"</c>, <c>"wasm-export-name"</c>, ...).</summary>
    public Dictionary<string, string> Attributes { get; } = [];

    public string? Section { get; init; }
    public bool IsNoReturn { get; init; }

    /// <summary>The IR says not to inline the function (<c>noinline</c>).</summary>
    public bool IsNoInline { get; init; }

    /// <summary>The function is a piece of inline assembly, which the program calls in its place.</summary>
    public bool IsInlineAssembly { get; init; }

    /// <summary>The IR says the function seldom runs (<c>cold</c>).</summary>
    public bool IsCold { get; init; }

    /// <summary>The IR says that no exception comes out of the function (<c>nounwind</c>).</summary>
    public bool IsNoUnwind { get; init; }

    /// <summary>
    /// The function of the language's runtime that says which of this function's landing pads takes an exception
    /// (<c>personality</c>), or null where the function has no landing pad.
    /// </summary>
    public Value? Personality { get; set; }

    /// <summary>The source file the function was compiled from, or null when there is no debug information.</summary>
    public string? SourceFile { get; init; }

    /// <summary>What the IR says of the value returned (<c>zeroext</c>, <c>signext</c>).</summary>
    public ParameterAttributes ReturnAttributes { get; init; }

    /// <summary>
    /// Where the function is in the source: the file and the line of its definition (LLVM's <c>DISubprogram</c>),
    /// or null when the IR has no debug information for it.
    /// </summary>
    public DebugLocation? Location { get; set; }

    /// <summary>
    /// Set by the compiler when it has rewritten the function's body for the target: its aggregates are scalars then,
    /// and <see cref="Arguments"/> has one for each, while <see cref="FunctionType"/> stays as the module declares it.
    /// </summary>
    public bool IsLowered { get; set; }

    /// <summary>
    /// The function was machine code, and is called as such: its one parameter points to the registers, where it finds what
    /// it takes and leaves what it gives. The compiler gives it no memory of its own below the machine's stack, whose
    /// position it finds as its caller left it, and a call through a pointer as C makes it does not take it for a function
    /// with a pointer for a parameter.
    /// </summary>
    public bool TakesRegisters { get; init; }

    /// <summary>
    /// The function was compiled for WebAssembly before it was read: its own instructions take its frame off the stack pointer, and give it
    /// back before it returns.
    /// </summary>
    public bool TakesItsFrame { get; init; }

    /// <summary>
    /// A number that is noted of the function where its address is taken, by which machine code that calls it through the
    /// address knows how (<see cref="MachineCodeFunctions.Shape"/>); 0 for none.
    /// </summary>
    public int CallShape { get; set; }

    public bool IsIntrinsic => Name is not null && Name.StartsWith("llvm.", StringComparison.Ordinal);

    /// <summary>
    /// True for a function that stands for reading or writing a register global (<c>rilica.global.get.NAME</c>,
    /// <c>rilica.global.set.NAME</c>): a call of it is compiled as the access, and nothing defines or imports it.
    /// </summary>
    public bool IsRegisterAccessor => Name is not null && Name.StartsWith("rilica.global.", StringComparison.Ordinal);

    /// <summary>
    /// True for the function <c>rilica.method.address</c>, which gives a program the address of the method that one of its
    /// functions is compiled to: what its host calls on a thread of its own. (A pointer to a function is a number to the
    /// program.) It gives 0 where one thread at a time runs the program.
    /// </summary>
    public bool IsMethodAddress => Name == "rilica.method.address";

    /// <summary>
    /// True for the function <c>rilica.call.by.registers</c>, which calls the function that its first argument points to
    /// with the others, whatever the type of that function is: it takes the arguments that it has parameters for, as if
    /// they were in the registers of a machine. An ordinary call of a function of another type is a trap.
    /// </summary>
    public bool IsCallByRegisters => Name == "rilica.call.by.registers";

    /// <summary>
    /// True for the function <c>rilica.memory.compare</c>, which compares two runs of bytes as C's <c>memcmp</c> does. A C
    /// library defines that by it (<c>eng/musl/src/string/memcmp.c</c>).
    /// </summary>
    public bool IsMemoryComparison => Name == "rilica.memory.compare";

    /// <summary>
    /// True for that and the runtime's other functions of memory and strings, by which a C library defines its own (<c>eng/musl/src/string</c>). They take addresses and numbers
    /// and give a number: how far the first or the last of a byte is from an address in so many bytes, or -1; how long a string is, or how far the first of a byte is where there
    /// is one in it; how two strings compare in so many bytes at most; and how long a string is that is copied to the first address.
    /// </summary>
    public bool IsMemoryFunction => IsMemoryComparison || Name is "rilica.memory.find" or "rilica.memory.find.last" or "rilica.string.length" or "rilica.string.find" or "rilica.string.compare" or "rilica.string.copy";

    /// <summary>True for a function that code which was machine code asks something of the compiler by (<see cref="MachineCodeFunctions"/>).</summary>
    public bool IsForMachineCode => Name is not null && Name.StartsWith(MachineCodeFunctions.Prefix, StringComparison.Ordinal);

    /// <summary>True for a name the compiler gives a meaning to, which no linker resolves.</summary>
    public bool IsBuiltin => IsIntrinsic || IsRegisterAccessor || IsMethodAddress || IsCallByRegisters || IsMemoryFunction || IsForMachineCode;

    public string? GetAttribute(string name) => Attributes.GetValueOrDefault(name);

    /// <summary>Gives a block of the function its number (<see cref="BasicBlock.Number"/>), if it has none.</summary>
    internal void NumberBlock(BasicBlock block)
    {
        if (block.Number == 0)
        {
            block.Number = ++_numberedBlocks;
        }
    }

    /// <summary>Appends a block to the function.</summary>
    public BasicBlock AddBlock(BasicBlock block)
    {
        block.Parent = this;
        block.Index = Blocks.Count;
        Blocks.Add(block);
        return block;
    }

    /// <summary>Puts a block at a place among the function's, before the one that is there: that one and those after it are one further.</summary>
    public BasicBlock InsertBlock(int index, BasicBlock block)
    {
        block.Parent = this;
        Blocks.Insert(index, block);
        for (int i = index; i < Blocks.Count; i++)
        {
            Blocks[i].Index = i;
        }

        return block;
    }

    /// <summary>Gives the function other blocks, or the same ones in another order. The first is the one that it begins with.</summary>
    public void SetBlocks(IReadOnlyList<BasicBlock> blocks)
    {
        Blocks.Clear();
        foreach (var block in blocks)
        {
            AddBlock(block);
        }
    }

    /// <summary>Takes a block out of the function that nothing leads to any more: those after it are one place less far.</summary>
    public void RemoveBlock(BasicBlock block)
    {
        Blocks.RemoveAt(block.Index);
        for (int i = block.Index; i < Blocks.Count; i++)
        {
            Blocks[i].Index = i;
        }
    }
}

/// <summary>
/// The machine code of the assembly in a module of IR: a function for each piece of inline assembly, which the module
/// declares and calls in its place, and what the assembly between its functions defines.
/// </summary>
/// <param name="Object">An ELF object.</param>
/// <param name="Suffix">What makes a name that only this module and its assembly know one that no other module has.</param>
/// <param name="Texts">The inline assembly that each function made of one has in it, by the function's name.</param>
/// <param name="Problems">What there is no machine code of though it is part of the module, and why.</param>
public sealed record AssembledCode(
    ReadOnlyMemory<byte> Object, string Suffix, IReadOnlyDictionary<string, string> Texts, IReadOnlyList<string> Problems);

/// <summary>A translation unit as read from one LLVM module.</summary>
public sealed class Module
{
    public required string Name { get; init; }
    public string TargetTriple { get; init; } = "";
    public string DataLayout { get; init; } = "";

    /// <summary>Module-level inline assembly, as its text.</summary>
    public string ModuleAsm { get; init; } = "";

    /// <summary>
    /// The structures and unions of the file that the debug information has; null if the module has none, or nobody asked for them when it
    /// was read.
    /// </summary>
    public IReadOnlyList<RecordLayout>? Records { get; init; }

    public List<GlobalVariable> Globals { get; } = [];
    public List<Function> Functions { get; } = [];
    public List<GlobalAlias> Aliases { get; } = [];

    /// <summary>The module's pointer type of address space 0.</summary>
    public required PointerType PointerType { get; init; }

    /// <summary>
    /// The machine code of a module that was read from an object of it, which is translated when the program is linked; null
    /// for every other. What it is only its reader and its translator know. The module's functions stand for the names of
    /// the code until then, and have nothing in them.
    /// </summary>
    public object? MachineCode { get; init; }

    /// <summary>
    /// The machine code of the assembly that stands in a module of IR, where its reader had some made; null for a module
    /// without any. What reads such code makes <see cref="AssemblyPart"/> of it.
    /// </summary>
    public AssembledCode? Assembled { get; init; }

    /// <summary>
    /// The module that the machine code of this one's assembly became. The two are one file: whoever asks for a name of
    /// either has both in the program.
    /// </summary>
    public Module? AssemblyPart { get; set; }

    public void Add(GlobalValue value)
    {
        value.Parent = this;
        switch (value)
        {
            case GlobalVariable variable:
                Globals.Add(variable);
                break;
            case Function function:
                Functions.Add(function);
                break;
            case GlobalAlias alias:
                Aliases.Add(alias);
                break;
        }
    }

    public override string ToString() => Name;
}
