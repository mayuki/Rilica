using Rilica.IR;

namespace Rilica.Linker;

/// <summary>What a function symbol stands for in a linked program.</summary>
public abstract class FunctionTarget
{
    public required string Name { get; init; }

    /// <summary>The function's number in the table of functions whose address is taken; 0 when it is not taken.</summary>
    public int TableIndex { get; internal set; }

    /// <summary>The type calls of the target are compiled against.</summary>
    public abstract FunctionType Type { get; }
}

/// <summary>A function the program defines.</summary>
public sealed class DefinedFunction : FunctionTarget
{
    public required Function Function { get; init; }
    public override FunctionType Type => Function.FunctionType;
}

/// <summary>A function the program leaves undefined: the host's to give.</summary>
public sealed class ImportedFunction : FunctionTarget
{
    /// <summary>The module the import is asked of (<c>"wasm-import-module"</c>; <c>env</c> without one).</summary>
    public required string ImportModule { get; init; }

    /// <summary>The name within the module (<c>"wasm-import-name"</c>; the symbol's without one).</summary>
    public required string ImportName { get; init; }

    public required Function Declaration { get; init; }

    /// <summary>The declaration's type, but for a function that C declares without a prototype (<c>int f();</c>): then the one it is called with.</summary>
    public override FunctionType Type => TypeOfCalls ?? Declaration.FunctionType;

    /// <summary>The type of the calls where no declaration says one.</summary>
    internal FunctionType? TypeOfCalls { get; init; }
}

/// <summary>A run of bytes of the program's initial memory.</summary>
public sealed record DataSegment(long Address, byte[] Bytes);

/// <summary>A variable with the address the layout gave it.</summary>
public sealed record PlacedVariable(GlobalVariable Variable, long Address);

/// <summary>
/// A piece of data as the layout placed it: what a data segment of an object file is to a linker of objects. Its
/// section is the one the source names or the one LLVM's back end would name (<c>.rodata.NAME</c>), and
/// <paramref name="Output"/> is the output section of the script it went to.
/// </summary>
public sealed record PlacedChunk(Module Module, string Section, string Output, long Address, long Size, int Align, IReadOnlyList<PlacedVariable> Members);

/// <summary>A range of addresses an output section of the script covers.</summary>
public sealed record OutputSectionRange(string Name, long Address, long Size);

/// <summary>A function made known to the host under a name.</summary>
/// <param name="Target">What the host calls by that name.</param>
public sealed record FunctionExport(string Name, FunctionTarget Target)
{
    /// <summary>
    /// The function that has the name in the program, and that a pointer to it is one to: another than <see cref="Target"/> where the
    /// host is to have no exception of the program's (<see cref="EntryGuards"/>).
    /// </summary>
    public FunctionTarget Function { get; init; } = Target;
}

/// <summary>An address made known to the host under a name.</summary>
public sealed record AddressExport(string Name, long Address)
{
    /// <summary>Whether it is that of a thread-local variable (<see cref="LinkedValue.IsThreadLocal"/>).</summary>
    public bool IsThreadLocal { get; init; }

    /// <summary>The bytes that the variable has, or null for a symbol that is no variable of a module: a linker script can define one.</summary>
    public long? Size { get; init; }
}

/// <summary>
/// What each thread's variables begin as: the part of the program's data that has the thread-local variables, which is
/// nobody's own. A thread's are a copy of it, in which a variable is where it is here.
/// </summary>
/// <param name="Address">Where it is, a multiple of <paramref name="Align"/>.</param>
/// <param name="InitializedSize">The bytes to copy. What comes after them is zero.</param>
/// <param name="Size">The bytes that a thread has.</param>
/// <param name="Align">The greatest alignment of a variable.</param>
public sealed record ThreadLocalTemplate(long Address, long InitializedSize, long Size, int Align);

/// <summary>
/// The value of a constant of a linked program: a number, or with <see cref="AddressModel.Host"/> an address of the
/// program's data, which is the number and the place where the data is.
/// </summary>
public readonly record struct LinkedValue(UInt128 Number, bool IsAddress)
{
    /// <summary>
    /// Whether the address is that of a thread-local variable: the number is then where the variable is in
    /// <see cref="LinkedProgram.ThreadLocals"/>, and each thread has another address there.
    /// </summary>
    public bool IsThreadLocal { get; init; }

    /// <summary>
    /// Whether the place where the data is has to be taken from the number: what is left of a distance to an address of
    /// which the other end is not in the constant (<c>-4 - table</c>). It is no address then.
    /// </summary>
    public bool IsLessAddress { get; init; }
}

/// <summary>
/// A linked program: the modules with every symbol resolved, an address for every variable, a number for every
/// function whose address is taken, and the image of the initial memory. Code has no address: it is compiled from the
/// modules afterwards, with these addresses as constants.
/// </summary>
public sealed class LinkedProgram
{
    private readonly Dictionary<GlobalVariable, long> _addresses;
    private readonly Dictionary<string, long> _scriptSymbols;
    private readonly Dictionary<Function, FunctionTarget> _targets;
    private readonly ConstantEvaluator _evaluator;

    internal LinkedProgram(
        IReadOnlyList<Module> modules,
        Dictionary<GlobalVariable, long> addresses,
        Dictionary<string, long> scriptSymbols,
        Dictionary<Function, FunctionTarget> targets,
        Dictionary<string, GlobalValue> definitions)
    {
        Modules = modules;
        _addresses = addresses;
        _scriptSymbols = scriptSymbols;
        _targets = targets;
        Definitions = definitions;
        _evaluator = new ConstantEvaluator(this);
    }

    /// <summary>The modules of the program in the order of the link.</summary>
    public IReadOnlyList<Module> Modules { get; }

    /// <summary>The definition of every symbol that is not local to its module.</summary>
    public IReadOnlyDictionary<string, GlobalValue> Definitions { get; }

    /// <summary>The symbols the linker script defines, with their values.</summary>
    public IReadOnlyDictionary<string, long> ScriptSymbols => _scriptSymbols;

    /// <summary>The table of functions whose address is taken. Entry 0 is the null pointer and stays empty.</summary>
    public IReadOnlyList<FunctionTarget?> Table { get; internal set; } = [];

    /// <summary>
    /// The start and the end of the sections of functions that the program asks for (<c>__start_NAME</c>,
    /// <c>__stop_NAME</c>), as numbers of the table: the section's functions have those from the one up to the other.
    /// </summary>
    public IReadOnlyDictionary<string, int> FunctionSectionBounds { get; internal set; } = new Dictionary<string, int>();

    /// <summary>The size of an entry of the function table in bytes.</summary>
    public const int TableEntrySize = 16;

    /// <summary>
    /// What a pointer to a function is: the function's number in the table, or, where pointers are the host's addresses, where the
    /// function's entry of the table is from the place of the data on. The entries are before the data, the first next to it, so
    /// that where one is does not depend on how many there are.
    /// </summary>
    public long PointerToEntry(int number) => AddressModel == AddressModel.Host ? -(number + 1L) * TableEntrySize : number;

    /// <summary>The function whose <see cref="PointerToEntry"/> a number is, or null for one that is not of a function's entry.</summary>
    public FunctionTarget? FunctionOfPointer(long pointer)
    {
        if (AddressModel == AddressModel.Host)
        {
            pointer = pointer % TableEntrySize == 0 ? -(pointer / TableEntrySize) - 1 : -1;
        }

        return pointer >= 0 && pointer < Table.Count ? Table[(int)pointer] : null;
    }

    public IReadOnlyList<ImportedFunction> Imports { get; internal set; } = [];
    public IReadOnlyList<DataSegment> DataSegments { get; internal set; } = [];

    /// <summary>
    /// The addresses of the words of 64 bits in the initial memory that have an address of the program's data, in their
    /// order: to each, the place where the data is has to be added when the program is loaded. Nothing says that they
    /// are aligned. Empty but for <see cref="AddressModel.Host"/>.
    /// </summary>
    public IReadOnlyList<long> Relocations { get; internal set; } = [];
    public IReadOnlyList<OutputSectionRange> OutputSections { get; internal set; } = [];

    /// <summary>Every piece of data that has an address, in the order of the addresses (<see cref="LinkMap"/> lists them).</summary>
    public IReadOnlyList<PlacedChunk> Chunks { get; internal set; } = [];
    public IReadOnlyList<FunctionExport> FunctionExports { get; internal set; } = [];
    public IReadOnlyList<AddressExport> AddressExports { get; internal set; } = [];

    /// <summary>The program's thread-local variables; null for one that has none.</summary>
    public ThreadLocalTemplate? ThreadLocals { get; internal set; }

    /// <summary>The first address after everything the layout placed.</summary>
    public long MemoryEnd { get; internal set; }

    /// <summary>
    /// The width of a pointer of the program in bits, which every module of it agrees on: 64 (the targets
    /// <c>wasm64</c> and <c>aarch64</c>) or 32 (<c>wasm32</c>).
    /// </summary>
    public int PointerBits { get; internal set; } = 64;

    /// <summary>What the program's modules were compiled for, which says how its functions pass their arguments.</summary>
    public ProgramTarget Target { get; internal set; }

    /// <summary>What the value of a pointer of the program is.</summary>
    public AddressModel AddressModel { get; internal set; }

    /// <summary>Whether several instances of the program run on one memory (<see cref="LinkOptions.SharedMemory"/>).</summary>
    public bool SharedMemory { get; internal set; }

    /// <summary>The most memory the program may be given, in bytes; null: any amount.</summary>
    public long? MaxMemory { get; internal set; }

    /// <summary>The address of a variable's definition.</summary>
    public long AddressOf(GlobalVariable definition) =>
        _addresses.TryGetValue(definition, out long address)
            ? address
            : throw new LinkException($"'{definition.Name}' has no address (its section was discarded, or it is not defined)");

    internal bool TryGetAddress(GlobalVariable definition, out long address) => _addresses.TryGetValue(definition, out address);

    /// <summary>The address of a data symbol or of a symbol of the script, by name.</summary>
    public bool TryGetSymbolAddress(string name, out long address) => TryGetSymbolAddress(name, out address, out _);

    /// <inheritdoc cref="TryGetSymbolAddress(string, out long)"/>
    /// <param name="isThreadLocal">Whether it is that of a thread-local variable (<see cref="LinkedValue.IsThreadLocal"/>).</param>
    public bool TryGetSymbolAddress(string name, out long address, out bool isThreadLocal)
    {
        isThreadLocal = false;
        if (Definitions.TryGetValue(name, out var definition))
        {
            if (definition is GlobalVariable variable)
            {
                isThreadLocal = variable.IsThreadLocal && AddressModel == AddressModel.Host;
                return _addresses.TryGetValue(variable, out address);
            }

            if (definition is GlobalAlias alias)
            {
                // A name of a function has no address in the memory
                Constant aliasee = alias.Aliasee;
                while (aliasee is ConstantExpr { Op: Opcode.BitCast or Opcode.AddrSpaceCast } cast)
                {
                    aliasee = cast.Operands[0];
                }

                if (aliasee is Function or GlobalAlias)
                {
                    address = 0;
                    return false;
                }

                var value = Evaluate(alias);
                address = (long)(ulong)value.Number;
                isThreadLocal = value.IsThreadLocal;
                return true;
            }
        }

        return _scriptSymbols.TryGetValue(name, out address);
    }

    /// <summary>
    /// What a function, as some module names it, is in the program: a definition, an import, or null when the
    /// symbol is weak and undefined or is defined as something that is no function.
    /// </summary>
    public FunctionTarget? ResolveFunction(Function function) => _targets.GetValueOrDefault(function);

    /// <summary>
    /// The function that a name of one stands for in the program (a C library's weak name of a default, its public
    /// name of an internal function), or null when the alias is of something that is no function.
    /// </summary>
    public FunctionTarget? ResolveFunction(GlobalAlias alias)
    {
        GlobalValue? resolved = alias.Resolved ?? alias;
        for (int depth = 0; resolved is GlobalAlias next && depth < 16; depth++)
        {
            resolved = Linker.AliasTarget(next);
        }

        return resolved is Function function ? ResolveFunction(function) : null;
    }

    /// <summary>
    /// The value of a constant as an integer: addresses of variables as laid out, functions as their numbers in the
    /// table, constant expressions computed. With <see cref="AddressModel.Host"/>, <see cref="LinkedValue.IsAddress"/>
    /// says of which the place of the program's data is a part, and <see cref="LinkedValue.IsLessAddress"/> of which it is
    /// subtracted. What is none of these is an error (<see cref="LinkException"/>). An integer of fewer
    /// bits than an address has, and that is one, is the lowest bits of the sum.
    /// </summary>
    public LinkedValue Evaluate(Constant constant) => _evaluator.Evaluate(constant);

    /// <summary>The same, but false for a constant that is none of these, as what is computed from an address otherwise: only code can compute it.</summary>
    public bool TryEvaluate(Constant constant, out LinkedValue value)
    {
        try
        {
            value = _evaluator.Evaluate(constant);
            return true;
        }
        catch (LinkException)
        {
            value = default;
            return false;
        }
    }

    /// <summary>Writes the bytes of a constant of a type, as it lies in memory.</summary>
    /// <param name="addresses">Gets the offset of every word of 64 bits written that is an address (<see cref="LinkedValue.IsAddress"/>).</param>
    /// <param name="ofThread">
    /// Gets that of every such word that is the address of a thread-local variable. Without it those are an error: an
    /// initial value cannot say which thread's variable it means.
    /// </param>
    public void WriteBytes(Constant constant, Span<byte> destination, ICollection<int> addresses, ICollection<int>? ofThread = null) =>
        _evaluator.Write(constant, destination, 0, addresses, ofThread);
}
