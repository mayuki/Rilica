using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Rilica.AArch64.Lifting;
using Rilica.IR;

namespace Rilica.AArch64;

/// <summary>A place in the code of an object.</summary>
public readonly record struct CodePlace(ElfSection Section, int Offset);

/// <summary>What an object's code or data refers to.</summary>
/// <param name="Value">The variable or the function, or the constant that is a number; null for a place in the object's own code.</param>
/// <param name="Offset">The distance from it.</param>
/// <param name="Code">The place in the object's own code.</param>
internal readonly record struct Reference(Constant? Value, long Offset, CodePlace Code)
{
    [MemberNotNullWhen(false, nameof(Value))]
    public bool IsCode => Value is null;
}

/// <summary>
/// An object of machine code as a module of a program: its data as variables of the IR, its names as symbols, and its
/// code as it is in the object, for which there is a function without content for each name.
/// </summary>
/// <remarks>
/// <para>
/// Machine code has no types. As what an entry is called, and what the names are that it refers to, is only known when
/// the program is linked, so the code is translated then (<see cref="MachineCodeBinder"/>), and only what is needed of it.
/// </para>
/// <para>
/// Nothing that is not supported is an error here. Every member of an archive is read, and most of a library's are in no
/// program: what is not supported is told when the object is part of one (<see cref="Problems"/>).
/// </para>
/// </remarks>
public sealed class MachineCodeObject
{
    /// <summary>
    /// The triple of the modules. An object does not say which C library it is for, nor does it matter to a function in
    /// machine code.
    /// </summary>
    private const string Triple = "aarch64-unknown-linux";

    private readonly Dictionary<ElfSection, GlobalVariable> _sections = [];
    private readonly Dictionary<ElfSection, MachineCodeSection> _code = [];
    private readonly Dictionary<ElfSection, List<(MachineCodeRange Range, GlobalVariable Variable)>> _dataInCode = [];
    private readonly Dictionary<ElfSection, Dictionary<int, ElfRelocation>> _codeRelocations = [];

    /// <summary>Where the variables of data that is never written are from.</summary>
    private readonly Dictionary<GlobalVariable, (ElfSection Section, int Start)> _constants = new(ReferenceEqualityComparer.Instance);

    /// <summary>The relocations of the sections that were asked for, by their offsets.</summary>
    private readonly Dictionary<ElfSection, ElfRelocation[]> _relocations = [];

    /// <summary>The places in data that relocations have the addresses of, once they were asked for.</summary>
    private HashSet<(ElfSection Section, long Offset)>? _referred;

    /// <summary>The places where functions begin, once they were asked for.</summary>
    private HashSet<CodePlace>? _functions;
    private readonly Dictionary<ElfSymbol, GlobalValue> _symbols = new(ReferenceEqualityComparer.Instance);

    /// <summary>The names that symbols have in the program where they have others in the object.</summary>
    private readonly Dictionary<ElfSymbol, string> _names = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Function, CodePlace> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _problems = [];

    /// <summary>The inline assembly that functions were made of, by their names.</summary>
    private IReadOnlyDictionary<string, string> _texts = new Dictionary<string, string>();

    /// <summary>Whether there is assembly in it that is in a function of C.</summary>
    internal bool HasInlineAssembly => _texts.Count > 0;

    /// <summary>Whether a piece of inline assembly begins at a place.</summary>
    internal bool IsInlineAssembly(CodePlace place) => _texts.Count > 0 && Code.Object.Symbols.Any(symbol =>
        ReferenceEquals(symbol.Section, place.Section) && (long)symbol.Value == place.Offset && _texts.ContainsKey(symbol.Name));

    private SeparateFunctions? _separateFunctions;

    private MachineCodeObject(string name, MachineCode code)
    {
        Code = code;
        Module = new Module { Name = name, TargetTriple = Triple, PointerType = IRTypes.Pointer, MachineCode = this };
    }

    public MachineCode Code { get; }

    /// <summary>The module that the linker gets.</summary>
    public Module Module { get; }

    /// <summary>The functions without content that stand for the names of code, with where that is.</summary>
    internal IReadOnlyDictionary<Function, CodePlace> Entries => _entries;

    /// <summary>The functions that a branch to them calls.</summary>
    internal SeparateFunctions SeparateFunctions => _separateFunctions ??= new SeparateFunctions(this);

    /// <summary>The function by which the program is told of a signal that the processor would raise, as a declaration.</summary>
    internal Function? Fault { get; private set; }

    /// <summary>
    /// The function of a C library that all of its system calls go through, as a declaration, and that of the host's, which is
    /// for programs that have no such library; null where the code has no system call.
    /// </summary>
    internal Function? CallHost { get; private set; }

    /// <inheritdoc cref="CallHost"/>
    internal Function? SystemCall { get; private set; }

    /// <summary>What the object as a whole has that is not supported.</summary>
    internal IReadOnlyList<string> Problems => _problems;

    /// <summary>Reads an object into a module.</summary>
    /// <exception cref="ElfException">The object is damaged.</exception>
    public static Module Read(ReadOnlyMemory<byte> data, string name)
    {
        var result = new MachineCodeObject(name, MachineCode.Of(ElfObject.Read(data)));
        result.CheckSections();
        result.DeclareSections();
        result.DeclareSymbols();
        result.DeclareWhatIsUsed();
        return result.Module;
    }

    /// <summary>
    /// Makes the part of a module of IR (<see cref="Module.AssemblyPart"/>) that is the machine code of the assembly in it
    /// (<see cref="Module.Assembled"/>), where there is any.
    /// </summary>
    /// <remarks>
    /// The two were one file, and each knows names of the other's that no other module is to know. In the program these get
    /// names that nothing else has: what the IR defines for itself gets another name besides its own, and what it declares
    /// and the assembly defines for itself is called otherwise in both.
    /// </remarks>
    public static void ReadAssembly(Module module)
    {
        if (module.Assembled is not { } assembled)
        {
            return;
        }

        var result = new MachineCodeObject(module.Name, MachineCode.Of(ElfObject.Read(assembled.Object)));
        result._problems.AddRange(assembled.Problems);
        result._texts = assembled.Texts;
        result.ShareNames(module, assembled.Suffix);
        result.CheckSections();
        result.DeclareSections();
        result.DeclareSymbols();
        result.DeclareWhatIsUsed();
        module.AssemblyPart = result.Module;
    }

    private void ShareNames(Module module, string suffix)
    {
        var values = new Dictionary<string, GlobalValue>(StringComparer.Ordinal);
        foreach (var value in module.Globals.Concat<GlobalValue>(module.Functions).Concat(module.Aliases))
        {
            if (value.Name is { Length: > 0 } name)
            {
                values.TryAdd(name, value);
            }
        }

        foreach (var symbol in Code.Object.Symbols)
        {
            if (symbol.Name.Length == 0 || !values.TryGetValue(symbol.Name, out var value))
            {
                continue;
            }

            string name = $"{symbol.Name}.{suffix}";
            if (symbol.Place == ElfSymbolPlace.Undefined && value.IsLocal)
            {
                module.Add(new GlobalAlias { Type = value.Type, Name = name, Visibility = Visibility.Hidden, Aliasee = value });
                _names.Add(symbol, name);
            }
            else if (symbol.Place != ElfSymbolPlace.Undefined && symbol.Binding == ElfBinding.Local && value.IsDeclaration)
            {
                value.Name = name;
                _names.Add(symbol, name);
            }
        }
    }

    // ---- Sections ----

    /// <summary>Whether a section is data of the program: it has a place in memory and is not code.</summary>
    private static bool IsData(ElfSection section) =>
        (section.Flags & ElfSectionFlags.Allocate) != 0 && (section.Flags & ElfSectionFlags.Execute) == 0 &&
        section.Type is ElfSectionType.ProgBits or ElfSectionType.NoBits && !IsForUnwinding(section);

    /// <summary>
    /// Whether only an unwinder of machine code reads a section: the description of the frames (which refers to all code of
    /// the object), the tables of the landing pads, and the variables that hold the addresses of the personalities.
    /// </summary>
    private static bool IsForUnwinding(ElfSection section) =>
        section.Name == ".eh_frame" || HasLandingPads(section) || section.Name.Contains("." + PersonalityPrefix, StringComparison.Ordinal);

    /// <summary>The prefix of the variables that hold the address of a personality. Compilers put each into a COMDAT group.</summary>
    private const string PersonalityPrefix = "DW.ref.";

    private static bool HasLandingPads(ElfSection section) => section.Name is ".gcc_except_table" || section.Name.StartsWith(".gcc_except_table.", StringComparison.Ordinal);

    /// <summary>
    /// Whether every landing pad of the object belongs to Rust, whose <c>compiler_builtins</c> has pads with empty filters
    /// that no exception ever reaches. C++ has the same table for a <c>throw()</c> function, whose pad may call destructors.
    /// </summary>
    private bool HasOnlyPersonalityOfRust()
    {
        // (the other relocations of the section are those to the code and the tables of the object itself)
        string[] personalities =
        [
            .. from section in Code.Object.Sections
               where section.Name == ".eh_frame"
               from relocation in section.Relocations
               let symbol = relocation.Symbol
               where symbol is { Place: ElfSymbolPlace.Undefined } || symbol?.Name.StartsWith(PersonalityPrefix, StringComparison.Ordinal) == true
               select symbol.Name,
        ];
        return personalities.Length > 0 && personalities.All(static name => name is "rust_eh_personality" or PersonalityPrefix + "rust_eh_personality");
    }

    /// <summary>Whether a section is a COMDAT group that holds anything but the address of a personality.</summary>
    private bool IsGroup(ElfSection section) =>
        section.Type == ElfSectionType.Group &&
        !(section.Info < Code.Object.Symbols.Count && Code.Object.Symbols[(int)section.Info].Name.StartsWith(PersonalityPrefix, StringComparison.Ordinal));

    /// <summary>Notes the sections that mean something to a linker which is not done here.</summary>
    private void CheckSections()
    {
        bool isOfRust = HasOnlyPersonalityOfRust();
        foreach (var section in Code.Object.Sections)
        {
            bool isAllocated = (section.Flags & ElfSectionFlags.Allocate) != 0;
            string? problem =
                section.Type is ElfSectionType.InitArray or ElfSectionType.FiniArray or ElfSectionType.PreinitArray ||
                (isAllocated && section.Name is ".init" or ".fini" or ".ctors" or ".dtors") ? "functions that run at the start or the end of the program"
                : IsGroup(section) ? "a group of which a program has one (COMDAT)"
                : HasLandingPads(section) && !(isOfRust && ExceptionTable.HasOnlyEmptyFilters(section)) ? "landing pads, by which an exception enters machine code"
                : isAllocated && (section.Flags & ElfSectionFlags.ThreadLocal) != 0 ? "variables of each thread"
                : null;
            if (problem is not null && section.Size > 0)
            {
                _problems.Add($"the section {section.Name}: {problem}");
            }
        }
    }

    private void DeclareSections()
    {
        foreach (var section in Code.Object.Sections)
        {
            if (IsData(section))
            {
                _sections.Add(section, Declare(section, $"{section.Name}.{section.Index}", section.Data, (long)section.Size, section.Name, 0));
            }
        }

        foreach (var code in Code.Sections)
        {
            var section = code.Section;
            _code.Add(section, code);
            var relocations = new Dictionary<int, ElfRelocation>();
            foreach (var relocation in section.Relocations)
            {
                if (relocation.Type != ElfRelocationType.NONE && !relocations.TryAdd((int)relocation.Offset, relocation))
                {
                    _problems.Add($"two relocations at one place ({Describe(new CodePlace(section, (int)relocation.Offset))})");
                }
            }

            _codeRelocations.Add(section, relocations);
            var data = new List<(MachineCodeRange, GlobalVariable)>();
            foreach (var range in code.Ranges)
            {
                if (!range.IsCode)
                {
                    // (as aligned as it was in the code)
                    data.Add((range, Declare(
                        section, $"{section.Name}.{section.Index}.{range.Start}", section.Data[range.Start..range.End], range.End - range.Start, ".rodata" + section.Name, range.Start)));
                }
            }

            _dataInCode.Add(section, data);
        }
    }

    private GlobalVariable Declare(ElfSection section, string name, ReadOnlyMemory<byte> data, long size, string inSection, int start)
    {
        ulong align = start == 0 ? section.Alignment : Math.Min(section.Alignment, (ulong)(start & -start));
        var type = IRTypes.Bytes(size);
        var variable = new GlobalVariable
        {
            Type = IRTypes.Pointer,
            Name = name,
            ValueType = type,
            Linkage = Linkage.Private,
            Align = (int)Math.Min(align, 1 << 16),
            Section = inSection,
            IsConstant = !MayChange(section),

            // What is relocated in it is put there when the program is linked
            Initializer = section.Type == ElfSectionType.NoBits ? new ConstantZero { Type = type } : new ConstantBytes { Type = type, Data = data.ToArray() },
        };
        Module.Add(variable);
        if (variable.IsConstant && section.Type != ElfSectionType.NoBits)
        {
            _constants.Add(variable, (section, start));
        }

        return variable;
    }

    // ---- Symbols ----

    private static Linkage LinkageOf(ElfSymbol symbol) =>
        symbol.Binding != ElfBinding.Weak ? Linkage.External
        : symbol.Place == ElfSymbolPlace.Undefined ? Linkage.ExternalWeak
        : Linkage.WeakAny;

    private void DeclareSymbols()
    {
        var called = Code.Sections
            .SelectMany(static section => section.Section.Relocations)
            .Where(static relocation => relocation.Type is ElfRelocationType.CALL26 or ElfRelocationType.JUMP26 or ElfRelocationType.CONDBR19 or ElfRelocationType.TSTBR14)
            .Select(static relocation => relocation.Symbol)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var symbol in Code.Object.Symbols)
        {
            if (symbol.Name.Length == 0 || (symbol.Binding == ElfBinding.Local && !_names.ContainsKey(symbol)))
            {
                continue;
            }

            if (symbol.Type == ElfSymbolType.IndirectFunction)
            {
                _problems.Add($"{symbol.Name}: a function that is chosen when the program is loaded (IFUNC)");
            }

            GlobalValue? value = symbol.Place switch
            {
                ElfSymbolPlace.Undefined => called.Contains(symbol) ? DeclareFunction(symbol) : DeclareVariable(symbol),
                ElfSymbolPlace.Common => DeclareCommon(symbol),
                ElfSymbolPlace.Absolute => DeclareName(symbol, new ConstantExpr
                {
                    Type = IRTypes.Pointer,
                    Op = Opcode.IntToPtr,
                    Operands = [IRTypes.Constant(IRTypes.I64, symbol.Value)],
                }),
                _ => DeclareDefinition(symbol),
            };
            if (value is not null)
            {
                Module.Add(value);
                _symbols.Add(symbol, value);
            }
        }
    }

    /// <summary>Declares what the code may need that no name in it says.</summary>
    private void DeclareWhatIsUsed()
    {
        // A program with a C library tells its handler of an illegal instruction by this. (A weak name takes nothing into a
        // program)
        Fault = Declare("__rilica_fault", IRTypes.Void, [IRTypes.I32, IRTypes.I32], Linkage.ExternalWeak, isNoReturn: true);

        const uint systemCall = 0xD400_0001, itsNumber = 0xFFFF << 5, readThread = 0xD53B_D040, itsRegister = 0b11111;
        if (HasInstruction(systemCall, itsNumber))
        {
            IRType[] parameters = [.. Enumerable.Repeat(IRTypes.I64, 7)];
            CallHost = Declare("__rilica_call_host", IRTypes.I64, parameters, Linkage.ExternalWeak);
            SystemCall = Declare("__rilica_syscall", IRTypes.I64, parameters, Linkage.External);
        }

        if (HasInstruction(readThread, itsRegister))
        {
            // (the linker knows by it that a function of the C library is needed)
            Declare("llvm.thread.pointer", IRTypes.Pointer, [], Linkage.External);
        }
    }

    private Function Declare(string name, IRType result, IRType[] parameters, Linkage linkage, bool isNoReturn = false)
    {
        var function = Module.Functions.Find(function => function.Name == name);
        if (function is null)
        {
            Module.Add(function = new Function
            {
                Type = IRTypes.Pointer,
                Name = name,
                FunctionType = new FunctionType { Return = result, Params = parameters },
                Linkage = linkage,
                IsNoReturn = isNoReturn,
            });
        }

        return function;
    }

    /// <summary>Whether an instruction is anywhere in the code, whatever its operand is.</summary>
    private bool HasInstruction(uint instruction, uint operand)
    {
        foreach (var code in Code.Sections)
        {
            foreach (var range in code.Ranges)
            {
                var words = code.Section.Data.Span[range.Start..range.End];
                for (int at = 0; range.IsCode && at + A64Instruction.Size <= words.Length; at += A64Instruction.Size)
                {
                    if ((BinaryPrimitives.ReadUInt32LittleEndian(words[at..]) & ~operand) == instruction)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>The name that a symbol has in the program.</summary>
    private string NameOf(ElfSymbol symbol) => _names.GetValueOrDefault(symbol, symbol.Name);

    /// <summary>A function of another object. What it takes is not known, as with one that C declares without a prototype.</summary>
    private Function DeclareFunction(ElfSymbol symbol)
    {
        var function = new Function
        {
            Type = IRTypes.Pointer,
            Name = NameOf(symbol),
            FunctionType = new FunctionType { Return = IRTypes.Void, Params = [], IsVarArg = true },
            Linkage = LinkageOf(symbol),
        };
        function.Attributes["no-prototype"] = "";
        return function;
    }

    private GlobalVariable DeclareVariable(ElfSymbol symbol) =>
        new() { Type = IRTypes.Pointer, Name = NameOf(symbol), ValueType = IRTypes.I8, Linkage = LinkageOf(symbol) };

    private GlobalVariable DeclareCommon(ElfSymbol symbol)
    {
        var type = IRTypes.Bytes((long)symbol.Size);
        return new GlobalVariable
        {
            Type = IRTypes.Pointer,
            Name = NameOf(symbol),
            ValueType = type,
            Linkage = Linkage.Common,
            Align = (int)Math.Clamp(symbol.Value, 1, 1 << 16),
            Initializer = new ConstantZero { Type = type },
        };
    }

    private GlobalAlias DeclareName(ElfSymbol symbol, Constant place) =>
        new() { Type = IRTypes.Pointer, Name = NameOf(symbol), Linkage = LinkageOf(symbol), Aliasee = place };

    private GlobalValue? DeclareDefinition(ElfSymbol symbol)
    {
        var place = PlaceIn(symbol.Section!, (long)symbol.Value);
        if (place is null)
        {
            return null;
        }

        if (!place.Value.IsCode)
        {
            return DeclareName(symbol, IRTypes.Place(place.Value.Value, place.Value.Offset));
        }

        var function = new Function
        {
            Type = IRTypes.Pointer,
            Name = NameOf(symbol),
            FunctionType = new FunctionType { Return = IRTypes.Void, Params = [] },
            Linkage = LinkageOf(symbol),
            Visibility = symbol.Binding == ElfBinding.Local || symbol.Visibility is ElfVisibility.Hidden or ElfVisibility.Internal ? Visibility.Hidden : Visibility.Default,
        };
        var block = function.AddBlock(new BasicBlock { Type = IRTypes.Label });
        block.Instructions.Add(new Instruction { Op = Opcode.Unreachable, Type = IRTypes.Void, Parent = block });
        _entries.Add(function, place.Value.Code);
        return function;
    }

    // ---- What refers to what ----

    /// <summary>What is at a place of a section; null for a section that is no part of the program.</summary>
    private Reference? PlaceIn(ElfSection section, long offset)
    {
        if (_sections.TryGetValue(section, out var variable))
        {
            return new Reference(variable, offset, default);
        }

        if (!_code.TryGetValue(section, out var code))
        {
            return null;
        }

        // (outside the section there is no code either, but what is computed from the place may be in it again: an element of a
        // table refers to a function with the distance from the table added, which is taken off once it is read)
        int place = (int)Math.Clamp(offset, int.MinValue, int.MaxValue);
        if (place >= 0 && place < section.Data.Length && !code.IsCodeAt((ulong)place))
        {
            var (range, inCode) = _dataInCode[section].Find(data => place >= data.Range.Start && place < data.Range.End);
            return new Reference(inCode, place - range.Start, default);
        }

        return new Reference(null, 0, new CodePlace(section, place));
    }

    /// <summary>What a relocation refers to; null for what is no part of the program.</summary>
    internal Reference? ReferenceOf(ElfRelocation relocation)
    {
        var symbol = relocation.Symbol;
        if (symbol is null)
        {
            return new Reference(new ConstantNull { Type = IRTypes.Pointer }, relocation.Addend, default);
        }

        // A name that another object may define instead goes by the name; the others are where they are
        if (symbol is { Place: ElfSymbolPlace.Section, Section: { } section } && (symbol.Binding != ElfBinding.Weak || !_symbols.ContainsKey(symbol)))
        {
            return PlaceIn(section, (long)symbol.Value + relocation.Addend);
        }

        if (_symbols.TryGetValue(symbol, out var value))
        {
            // (of a program that is linked it is known which of them it is)
            return value is Function function && _entries.TryGetValue(function, out var own)
                ? function.Resolved is null || function.Resolved == function
                    ? PlaceIn(own.Section, own.Offset + relocation.Addend)
                    : new Reference(function.Resolved, relocation.Addend, default)
                : new Reference(value, relocation.Addend, default);
        }

        return symbol.Place == ElfSymbolPlace.Absolute ? new Reference(new ConstantNull { Type = IRTypes.Pointer }, (long)symbol.Value + relocation.Addend, default)
            : null;
    }

    /// <summary>
    /// Where an instruction leads or points that has a distance in it: a place in this object's code, or else what a
    /// relocation names (null for what is no part of the program).
    /// </summary>
    internal Reference? ReferenceOf(CodePlace at, A64Instruction instruction) =>
        RelocationAt(at) is { } relocation ? ReferenceOf(relocation) : ReferenceFrom(at, instruction.Distance);

    /// <summary>The place in this object's code where an instruction leads that has a distance in it, or null.</summary>
    internal CodePlace? PlaceOf(CodePlace at, A64Instruction instruction) =>
        ReferenceOf(at, instruction) is { IsCode: true } reference ? reference.Code : null;

    /// <summary>What is at a distance from an instruction, as one without a relocation says it.</summary>
    internal Reference? ReferenceFrom(CodePlace place, long distance) => PlaceIn(place.Section, place.Offset + distance);

    internal ElfRelocation? RelocationAt(CodePlace place) =>
        _codeRelocations[place.Section].TryGetValue(place.Offset, out var relocation) ? relocation : null;

    /// <summary>The instruction at a place, or null where there is none: data, or the end of the section.</summary>
    internal A64Instruction? InstructionAt(CodePlace place)
    {
        var section = place.Section;
        const int last = A64Instruction.Size - 1;
        if (place.Offset % A64Instruction.Size != 0 || !_code[section].IsCodeAt((ulong)place.Offset) || !_code[section].IsCodeAt((ulong)(place.Offset + last)))
        {
            return null;
        }

        return new A64Instruction(BinaryPrimitives.ReadUInt32LittleEndian(section.Data.Span[place.Offset..]));
    }

    /// <summary>
    /// What a load of up to 8 bytes gives where nothing writes: a number, or an address that is put there when the program
    /// is linked; null where that is not known.
    /// </summary>
    internal (ulong Number, Reference? Address)? ConstantAt(Reference place, long size)
    {
        if (ConstantsAt(place, size) is not var (section, at))
        {
            return null;
        }

        foreach (var relocation in RelocationsIn(section, (int)at, (int)(at + size)))
        {
            return relocation.Type == ElfRelocationType.ABS64 && relocation.Offset == (ulong)at && size == sizeof(ulong) && ReferenceOf(relocation) is { } address
                ? (0, address)
                : null;
        }

        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        section.Data.Span.Slice((int)at, (int)size).CopyTo(bytes);
        return (BinaryPrimitives.ReadUInt64LittleEndian(bytes), null);
    }

    /// <summary>The bytes that a load gives where nothing writes; null where that is not known, or where an address is among them.</summary>
    internal byte[]? BytesAt(Reference place, long size) =>
        ConstantsAt(place, size) is var (section, at) && !RelocationsIn(section, (int)at, (int)(at + size)).Any()
            ? section.Data.Span.Slice((int)at, (int)size).ToArray()
            : null;

    /// <summary>Where some bytes are in a section, if nothing writes there.</summary>
    private (ElfSection Section, long At)? ConstantsAt(Reference place, long size)
    {
        if (place.Value is not GlobalVariable variable || !_constants.TryGetValue(variable, out var from))
        {
            return null;
        }

        long at = from.Start + place.Offset;
        return at >= from.Start && at + size <= from.Section.Data.Length ? (from.Section, at) : null;
    }

    /// <summary>Whether a symbol says that a place is where a function begins.</summary>
    internal bool IsFunction(CodePlace place)
    {
        _functions ??=
        [
            .. from symbol in Code.Object.Symbols
               where symbol.Type == ElfSymbolType.Function
               let section = symbol.Section
               where section is not null
               select new CodePlace(section, (int)symbol.Value),
        ];
        return _functions.Contains(place);
    }

    // ---- Tables ----

    internal bool IsCode(ElfSection section) => _code.ContainsKey(section);

    /// <summary>An address as a distance from the start of a section that nothing writes, or else from what it is of.</summary>
    internal (object In, ulong Offset) AddressOf(Reference reference) =>
        reference.IsCode ? (reference.Code.Section, (ulong)reference.Code.Offset)
        : reference.Value is GlobalVariable variable && _constants.TryGetValue(variable, out var from) ? (from.Section, (ulong)(from.Start + reference.Offset))
        : (reference.Value, (ulong)reference.Offset);

    /// <summary>
    /// What an element has of a table that nothing writes: a number, or an address, or the distance to one from something
    /// else, each as a distance from the start of a section or of what has a name. Null where that is not known.
    /// </summary>
    internal (object? In, object? Less, ulong Number)? ElementAt(ElfSection section, long offset, int size)
    {
        if (MayChange(section) || offset < 0 || offset + size > section.Data.Length ||
            (_code.TryGetValue(section, out var code) && code.IsCodeAt((ulong)offset)))
        {
            return null;
        }

        foreach (var relocation in RelocationsIn(section, (int)offset, (int)offset + size))
        {
            if (relocation.Offset != (ulong)offset || SizeOf(relocation.Type) != size || ReferenceOf(relocation) is not { } reference)
            {
                return null;
            }

            var (within, distance) = AddressOf(reference);
            return relocation.Type switch
            {
                ElfRelocationType.ABS64 => (within, null, distance),
                ElfRelocationType.PREL64 or ElfRelocationType.PREL32 when ReferenceEquals(within, section) =>
                    (null, null, unchecked(distance - (ulong)offset) & (ulong.MaxValue >> (64 - (size * 8)))),
                ElfRelocationType.PREL64 or ElfRelocationType.PREL32 => (within, section, unchecked(distance - (ulong)offset)),
                _ => null,
            };
        }

        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        section.Data.Span.Slice((int)offset, size).CopyTo(bytes);
        return (null, null, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
    }

    /// <summary>
    /// Whether a program may write into a section. (One with addresses that are the same once they are known can be written
    /// only for these to be put in: <c>.data.rel.ro</c>.)
    /// </summary>
    private static bool MayChange(ElfSection section) =>
        (section.Flags & ElfSectionFlags.Write) != 0 && section.Name != ".data.rel.ro" && !section.Name.StartsWith(".data.rel.ro.", StringComparison.Ordinal);

    /// <summary>
    /// Where a table ends, and whether that is known: from the size of the symbol that it is of. Without one it ends at the
    /// next symbol at the latest.
    /// </summary>
    internal (long End, bool IsKnown) EndOfTable(ElfSection section, long offset)
    {
        long end = section.Data.Length;
        long? known = null;
        foreach (var symbol in Code.Object.Symbols)
        {
            if (symbol.Section != section || symbol.Place != ElfSymbolPlace.Section || symbol.Type == ElfSymbolType.Section || symbol.Name is "" or ['$', ..])
            {
                continue;
            }

            long start = (long)symbol.Value, last = start + (long)symbol.Size;
            if (start <= offset && offset < last)
            {
                known = Math.Min(last, known ?? section.Data.Length);
            }
            else if (start > offset)
            {
                end = Math.Min(start, end);
            }
        }

        return (known ?? end, known is not null);
    }

    /// <summary>
    /// Whether the data that begins at a place in a section has addresses of functions, or of what other objects define, and
    /// none of a place within a function.
    /// </summary>
    internal bool HasFunctions(ElfSection section, long offset)
    {
        bool isAny = false;
        foreach (var relocation in RelocationsIn(section, (int)offset, (int)EndOfTable(section, offset).End))
        {
            if (ReferenceOf(relocation) is not { } reference)
            {
                continue;
            }

            if (reference.IsCode && !IsFunction(reference.Code))
            {
                return false;
            }

            isAny |= reference.IsCode || reference.Value is GlobalValue { Linkage: not Linkage.Private };
        }

        return isAny;
    }

    /// <summary>
    /// Whether something in the object has the address of a place in a section, so that something begins there. (A distance
    /// within a section that the assembler has computed says nothing of it.)
    /// </summary>
    internal bool IsReferredTo(ElfSection section, long offset)
    {
        _referred ??=
        [
            .. from of in Code.Object.Sections
               from relocation in of.Relocations
               where relocation.Type != ElfRelocationType.NONE
               let reference = ReferenceOf(relocation)
               where reference is not null && !reference.Value.IsCode
               let place = AddressOf(reference.Value)
               where place.In is ElfSection
               select ((ElfSection)place.In, (long)place.Offset),
        ];
        return _referred.Contains((section, offset));
    }

    /// <summary>The relocations that change bytes from one offset of a section up to another.</summary>
    private IEnumerable<ElfRelocation> RelocationsIn(ElfSection section, int start, int end)
    {
        if (!_relocations.TryGetValue(section, out var all))
        {
            // (a table may have thousands of elements, each of which is looked for)
            _relocations.Add(section, all = [.. section.Relocations.Where(static relocation => relocation.Type != ElfRelocationType.NONE).OrderBy(static relocation => relocation.Offset)]);
        }

        int low = 0, high = all.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            (low, high) = all[middle].Offset + LargestRelocation <= (ulong)start ? (middle + 1, high) : (low, middle);
        }

        for (; low < all.Length && all[low].Offset < (ulong)end; low++)
        {
            if (all[low].Offset + (ulong)SizeOf(all[low].Type) > (ulong)start)
            {
                yield return all[low];
            }
        }
    }

    private const int LargestRelocation = 8;

    /// <summary>The bytes that a relocation of data changes; those of code change an instruction.</summary>
    private static int SizeOf(ElfRelocationType type) => type switch
    {
        ElfRelocationType.ABS64 or ElfRelocationType.PREL64 => 8,
        ElfRelocationType.ABS16 or ElfRelocationType.PREL16 => 2,
        _ => 4,
    };

    /// <summary>
    /// The name of a place for a message: the symbol that is the nearest before it, and the distance
    /// (<c>memcpy+0x48</c>). For inline assembly it is the text, which is what the reader has in the source.
    /// </summary>
    internal string Describe(CodePlace place)
    {
        ElfSymbol? nearest = null;
        foreach (var symbol in Code.Object.Symbols)
        {
            if (ReferenceEquals(symbol.Section, place.Section) && symbol.Name.Length > 0 && symbol.Name[0] != '$' && (long)symbol.Value <= place.Offset &&
                (nearest is null || symbol.Value > nearest.Value || (symbol.Value == nearest.Value && nearest.Binding == ElfBinding.Local)))
            {
                nearest = symbol;
            }
        }

        string name = nearest?.Name ?? place.Section.Name;
        if (_texts.TryGetValue(name, out string? text))
        {
            const int enough = 100;
            text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return $"the assembly \"{(text.Length > enough ? $"{text.AsSpan(0, enough)}..." : text)}\"";
        }

        int distance = place.Offset - (int)(nearest?.Value ?? 0);
        return distance == 0 ? name : distance < 0 ? $"{name}-0x{-(long)distance:x}" : $"{name}+0x{distance:x}";
    }

    // ---- Data ----

    /// <summary>The variables that have relocations in them, with where each is in its section.</summary>
    internal IEnumerable<(GlobalVariable Variable, ElfSection Section, int Start, int End)> RelocatedData()
    {
        foreach (var (section, variable) in _sections)
        {
            if (section.Relocations.Count > 0)
            {
                yield return (variable, section, 0, section.Data.Length);
            }
        }

        foreach (var (section, data) in _dataInCode)
        {
            foreach (var (range, variable) in data)
            {
                if (section.Relocations.Any(relocation => relocation.Offset >= (ulong)range.Start && relocation.Offset < (ulong)range.End))
                {
                    yield return (variable, section, range.Start, range.End);
                }
            }
        }
    }
}
