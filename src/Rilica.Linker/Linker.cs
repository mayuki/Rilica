using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rilica.IR;
using Rilica.Linker.Script;

namespace Rilica.Linker;

/// <summary>What the value of a pointer of the program is.</summary>
public enum AddressModel
{
    /// <summary>
    /// An offset into a memory that the program is given (<c>Rilica.Runtime.LinearMemory</c>) and reaches nothing
    /// outside of. An address of the layout is a pointer's value.
    /// </summary>
    Isolated,

    /// <summary>
    /// An address of the host. The program's data is somewhere in the host's memory, and an address of the layout is a
    /// pointer once the place is added to it: where the data has one is listed (<see cref="LinkedProgram.Relocations"/>).
    /// </summary>
    Host,
}

public sealed class LinkOptions
{
    /// <summary>What the value of a pointer of the program is.</summary>
    public AddressModel AddressModel { get; set; }

    /// <summary>The linker script that lays the data out, or null for the default layout.</summary>
    public LinkerScript? Script { get; set; }

    /// <summary>
    /// The default layout's first address; null: 64 KiB. The memory below it stays unused, so that a null pointer with a
    /// small offset does not point at the program's data. With addresses of the host null is no place in the program's
    /// data, and the default is 0: what is at the start of the data has no offset to be added.
    /// </summary>
    public long? DefaultBase { get; set; }

    /// <summary>
    /// The size of the stack the default layout reserves before the data; null: 1 MiB. A program with addresses of the
    /// host has its variables on the stack of the thread that runs it, and none is reserved for it, unless it has code
    /// that names the stack pointer (what LLVM compiled to WebAssembly).
    /// </summary>
    public long? DefaultStackSize { get; set; }

    /// <summary>
    /// Symbols made known to the host. The member of an archive that defines one is linked for it, and a name that nothing
    /// defines is an error.
    /// </summary>
    public List<string> Exports { get; } = [];

    /// <summary>Symbols made known to the host where the program or an archive defines them.</summary>
    public List<string> ExportsIfDefined { get; } = [];

    /// <summary>
    /// Makes every function that other modules could call known to the host, whatever its visibility: clang hides
    /// symbols by default for the target the programs are compiled for.
    /// </summary>
    public bool ExportAllFunctions { get; set; }

    /// <summary>
    /// Whether data in a section the script does not place is placed after everything else, with a warning (as
    /// wasm-ld does), or is an error.
    /// </summary>
    public bool PlaceOrphans { get; set; } = true;

    /// <summary>The symbol of the variable the stack pointer's first value is taken from.</summary>
    public string StackPointerSymbol { get; set; } = "__stack_pointer";

    /// <summary>
    /// The program's memory is one that several instances of the program run on (wasm-ld's <c>--shared-memory</c>):
    /// the linker then defines <see cref="Linker.InitFlagSymbol"/>, a word after the program's data by which the
    /// instances agree on which of them puts the initial memory there.
    /// </summary>
    public bool SharedMemory { get; set; }

    /// <summary>The most memory the program may be given, in bytes (wasm-ld's <c>--max-memory</c>); null: any amount.</summary>
    public long? MaxMemory { get; set; }

    /// <summary>
    /// What translates the machine code of the program's objects (<see cref="Module.MachineCode"/>). Without it a program
    /// has none: a module with machine code is an error.
    /// </summary>
    public IMachineCodeBinder? MachineCode { get; set; }
}

/// <summary>
/// Links modules of LLVM IR into one program. It does what a linker of object files does up to the point where that
/// one would write code: it resolves symbols, lays the data out by a linker script, numbers the functions whose
/// address is taken and makes the image of the initial memory. Nothing is relocated: the compiler runs afterwards
/// and has every address as a constant. (With <see cref="AddressModel.Host"/> it is a constant from the start of the
/// program's data, and the image has a list of the places to relocate when the program is loaded.)
/// </summary>
public sealed class Linker
{
    private static readonly ActivitySource s_activity = new("Rilica.Linker");

    /// <summary>
    /// The symbol of the word that guards the initialization of a shared memory, as wasm-ld names it: 0 before any
    /// instance has started, 1 while one copies the initial memory, 2 once it is there.
    /// </summary>
    public const string InitFlagSymbol = "__wasm_init_memory_flag";

    /// <summary>
    /// The symbol of the function that calls the program's constructors, as wasm-ld names it. The linker makes the
    /// function; a C library's start (<c>_start</c>, <c>_initialize</c>) calls it before anything else.
    /// </summary>
    public const string CallConstructorsSymbol = "__wasm_call_ctors";

    /// <summary>
    /// What the names of the start and of the end of a section begin with: <c>__start_NAME</c> and <c>__stop_NAME</c>,
    /// which a linker defines for a section whose name could be one of C's (<see cref="BoundedSections"/>).
    /// </summary>
    internal const string SectionStartPrefix = "__start_", SectionStopPrefix = "__stop_";

    private readonly LinkOptions _options;
    private readonly ILogger _logger;
    private readonly List<Module> _modules = [];
    private readonly List<ArchiveCandidate> _archiveMembers = [];
    private readonly HashSet<Module> _members = [];

    /// <summary>For the assembly of a module that is a module of its own here, the one that it is a part of.</summary>
    private readonly Dictionary<Module, Module> _wholes = [];
    private readonly Dictionary<string, Symbol> _symbols = new(StringComparer.Ordinal);

    /// <summary>The declarations that have a definition of their own (<see cref="BoundMachineCode.Declarations"/>).</summary>
    private IReadOnlyDictionary<Function, Function> _bound = new Dictionary<Function, Function>();

    /// <summary>The first module that has functions with landing pads, or null.</summary>
    private Module? _landing;

    /// <summary>Whether the program throws exceptions of its language, and what the host calls in the place of its exports then.</summary>
    private bool _throws;
    private readonly Dictionary<Function, Function> _entries = new(ReferenceEqualityComparer.Instance);

    /// <summary>What was named since the archives were last looked through for it (<see cref="ExtractArchiveMembers"/>).</summary>
    private readonly HashSet<string> _named = new(StringComparer.Ordinal);

    public Linker(LinkOptions? options = null, ILogger? logger = null)
    {
        _options = options ?? new LinkOptions();
        _logger = logger ?? NullLogger.Instance;
    }

    private sealed class Symbol
    {
        public GlobalValue? Definition;
        public bool IsWeak;
        public bool IsReferenced;

        /// <summary>
        /// Whether a definition is to be found for the symbol: a reference that is not weak names it, or the host is to
        /// know it. A weak reference uses a definition that is there and brings none: by it a program finds out whether it
        /// is linked with what it names.
        /// </summary>
        public bool IsNeeded;
    }

    /// <summary>Adds a module that is part of the program whatever refers to it.</summary>
    public void Add(Module module)
    {
        if (!IsForThisModel(module))
        {
            throw new LinkException(
                $"{module.Name} is for a program that is linked with --address-model {ModelOf(module).ToString()!.ToLowerInvariant()}, and this one is not");
        }

        if (ProgramTargets.Of(module.TargetTriple) == ProgramTarget.AArch64Linux && Landings.Run(module))
        {
            _landing ??= module;
        }

        AddAssemblyAliases(module);
        _modules.Add(module);
        AddSymbols(module);
        if (module.AssemblyPart is { } part)
        {
            _wholes.Add(part, module);
            _modules.Add(part);
            AddSymbols(part);
        }
    }

    /// <summary>
    /// Makes the aliases that a module declares in module-level assembly (<c>.weak name</c>, <c>.set name, target</c>:
    /// the kernel's <c>cond_syscall()</c>) symbols of the module. Nothing else of such assembly defines a symbol.
    /// </summary>
    private void AddAssemblyAliases(Module module)
    {
        if (!module.ModuleAsm.Contains(".set", StringComparison.Ordinal) || module.Aliases.Exists(static a => a.Name is not null && a.IsFromAssembly))
        {
            return;
        }

        var weak = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in module.ModuleAsm.Split('\n'))
        {
            string[] words = line.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
            if (words is [".weak", var name])
            {
                weak.Add(name);
            }
            else if (words is [".set", var alias, var target])
            {
                var aliasee = module.Functions.Find(f => f.Name == target) as GlobalValue ?? module.Globals.Find(g => g.Name == target);
                if (aliasee is null)
                {
                    _logger.LogWarning("{Module}: module-level assembly sets '{Alias}' to '{Target}', which the module does not name; the alias is left out", module.Name, alias, target);
                    continue;
                }

                module.Add(new GlobalAlias
                {
                    Type = aliasee.Type,
                    Name = alias,
                    Linkage = weak.Contains(alias) ? Linkage.WeakAny : Linkage.External,
                    Aliasee = aliasee,
                    IsFromAssembly = true,
                });
            }
        }
    }

    /// <summary>
    /// The address model a module says it is for, by a line of module-level assembly
    /// (<c>__asm__(".ident \"rilica.address-model=host\"")</c>, which an assembler puts among an object's comments); null
    /// for one that says nothing, which is for every program.
    /// </summary>
    private static AddressModel? ModelOf(Module module)
    {
        const string Mark = "\"rilica.address-model=";
        if (!module.ModuleAsm.Contains(Mark, StringComparison.Ordinal))
        {
            return null;
        }

        foreach (string line in module.ModuleAsm.Split('\n'))
        {
            string[] words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words is [".ident", var text] && text.StartsWith(Mark, StringComparison.Ordinal))
            {
                return Enum.TryParse<AddressModel>(text[Mark.Length..].TrimEnd('"'), ignoreCase: true, out var model)
                    ? model
                    : throw new LinkException($"{module.Name}: '{line.Trim()}' names no address model");
            }
        }

        return null;
    }

    private bool IsForThisModel(Module module) => ModelOf(module) is not { } model || model == _options.AddressModel;

    /// <summary>
    /// Adds the members of an archive: a member becomes part of the program only when it defines a symbol that the
    /// program refers to (not only weakly) or exports, and does not define. One that says it is for another address model
    /// than the program's is as if it were not there, and one that is for the program's comes before those that are for any.
    /// </summary>
    public void AddArchive(IEnumerable<Module> members) =>
        AddIndexedArchive(members.Select(static module => new ArchiveCandidate(module)));

    /// <summary>The linker can select a member from its definitions and address model alone.</summary>
    public sealed class ArchiveCandidate
    {
        private readonly Func<Module>? _read;
        private Module? _module;

        public ArchiveCandidate(Module module)
        {
            _module = module;
            Model = ModelOf(module);
            Definitions = DefinitionsOf(module);
        }

        /// <summary>Supply metadata recorded from the same module and reader options, in archive order.</summary>
        public ArchiveCandidate(AddressModel? model, IReadOnlyList<string> definitions, Func<Module> read)
        {
            Model = model;
            Definitions = definitions;
            _read = read;
        }

        public AddressModel? Model { get; }
        public IEnumerable<string> Definitions { get; }
        public bool IsLoaded => _module is not null;

        internal Module Load() => _module ??= _read!();
    }

    private static IEnumerable<string> DefinitionsOf(Module module)
    {
        var values = module.AssemblyPart is { } part ? AllValues(module).Concat(AllValues(part)) : AllValues(module);
        foreach (var value in values)
        {
            if (IsSymbol(value) && !value.IsDeclaration && value.Linkage != Linkage.AvailableExternally)
            {
                yield return value.Name!;
            }
        }
    }

    /// <summary>Keep archive order within each group of candidates, including those with the same file name.</summary>
    public void AddIndexedArchive(IEnumerable<ArchiveCandidate> members) =>
        _archiveMembers.AddRange(members.Where(m => m.Model is null || m.Model == _options.AddressModel)
            .OrderBy(static m => m.Model is null));

    public LinkedProgram Link()
    {
        using var activity = s_activity.StartActivity("Link");
        var timer = Stopwatch.StartNew();
        CheckAddressModel();

        ExtractArchiveMembers();
        var target = Target();
        AddJumps();
        AddUnwinder(target);
        AddConstructors();
        var definitions = Resolve();
        if (BindMachineCode())
        {
            definitions = Resolve();
        }

        GuardEntries(target, definitions);
        var targets = ResolveFunctions(out var imports);

        var chunks = CollectChunks();
        if (_options.AddressModel == AddressModel.Host)
        {
            // (a program that asks where its zeroed variables begin finds all of them there)
            bool asksForZeroed = new[] { "edata", "_edata", "__bss_start" }.Any(IsAskedFor);
            chunks = NearVariables.PutFirst(chunks, _modules, takesZeroed: !asksForZeroed);
        }

        var boundedSections = BoundedSections();
        var script = _options.Script ?? DefaultScript(boundedSections.Where(name => chunks.Exists(chunk => chunk.Section == name)));
        var addresses = new Dictionary<GlobalVariable, long>();
        var definedVariables = new Dictionary<string, GlobalVariable>(StringComparer.Ordinal);
        foreach (var (name, definition) in definitions)
        {
            if (definition is GlobalVariable variable)
            {
                definedVariables[name] = variable;
            }
        }

        // What the script asks of the program's own symbols: null for none, -1 for one not placed yet
        var memberChunk = new Dictionary<GlobalVariable, (InputChunk Chunk, long Offset)>();
        foreach (var chunk in chunks)
        {
            foreach (var (variable, offset) in chunk.Members)
            {
                memberChunk[variable] = (chunk, offset);
            }
        }

        long? ProgramSymbol(string name)
        {
            if (!definitions.TryGetValue(name, out var definition))
            {
                return null;
            }

            if (definition is GlobalVariable variable && memberChunk.TryGetValue(variable, out var where) && where.Chunk.Address >= 0)
            {
                return where.Chunk.Address + where.Offset;
            }

            return -1;
        }

        var layout = new Layout(script, chunks, ProgramSymbol, boundedSections, _options.PlaceOrphans, _logger);
        layout.Run();

        foreach (var chunk in chunks)
        {
            if (chunk.Address < 0)
            {
                continue;
            }

            foreach (var (variable, offset) in chunk.Members)
            {
                addresses[variable] = chunk.Address + offset;
            }
        }

        // The guard of a shared memory's initialization lies after everything else: nothing of the program is there,
        // and a kernel that manages the memory itself asks its host where the word is and leaves it alone
        long end = layout.End;
        if (_options.SharedMemory && !definitions.ContainsKey(InitFlagSymbol) && !layout.Symbols.ContainsKey(InitFlagSymbol))
        {
            long flag = (end + 3) & ~3L;
            layout.Symbols[InitFlagSymbol] = flag;
            end = flag + 4;
        }

        int pointerBits = PointerBits();
        if (pointerBits < 64 && _options.AddressModel == AddressModel.Host)
        {
            throw new LinkException($"a program with addresses of the host has pointers of 64 bits, and this one of {pointerBits}");
        }

        if (pointerBits < 64 && end > 1L << pointerBits)
        {
            throw new LinkException($"the program's data ends at 0x{end:x}, which pointers of {pointerBits} bits do not reach");
        }

        // A stable sort: chunks without a size keep the order they were placed in
        var placed = chunks
            .Where(static chunk => chunk.Address >= 0)
            .Select(static chunk => new PlacedChunk(
                chunk.Module, chunk.Section, chunk.Output!, chunk.Address, chunk.Size, chunk.Align,
                [.. chunk.Members.Select(member => new PlacedVariable(member.Variable, chunk.Address + member.Offset))]))
            .OrderBy(static chunk => chunk.Address)
            .ToList();

        var program = new LinkedProgram(_modules, addresses, layout.Symbols, targets, definitions)
        {
            Imports = imports,
            OutputSections = layout.Sections,
            Chunks = placed,
            ThreadLocals = FindThreadLocals(addresses),
            MemoryEnd = end,
            PointerBits = pointerBits,
            Target = target,
            AddressModel = _options.AddressModel,
            SharedMemory = _options.SharedMemory,
            MaxMemory = _options.MaxMemory,
        };

        AssignTable(program, boundedSections);
        (program.DataSegments, program.Relocations) = BuildImage(program, chunks, layout);
        ResolveExports(program, definitions);
        CheckUndefinedData(program);

        _logger.LogInformation(
            "Linked {Modules} modules: {Chunks} chunks of data up to 0x{End:x}, {Relocations} addresses to relocate, {Table} functions in the table, {Imports} imports, in {Elapsed} ms",
            _modules.Count, chunks.Count, layout.End, program.Relocations.Count, program.Table.Count(static entry => entry is not null), imports.Count, timer.ElapsedMilliseconds);
        return program;
    }

    /// <summary>Refuses options that say something of a memory of the program's own, where it has none.</summary>
    private void CheckAddressModel()
    {
        if (_options.AddressModel != AddressModel.Host)
        {
            return;
        }

        // A symbol of a script is a number, and nothing says which are addresses and which are sizes: the one is to be
        // relocated, and the other is not
        string? refused =
            _options.Script is not null ? "is laid out by no linker script" :
            _options.MaxMemory is not null ? "has no most memory that it may be given" :
            _options.SharedMemory ? "has no shared memory" :
            null;
        if (refused is not null)
        {
            throw new LinkException($"a program with addresses of the host {refused}");
        }
    }

    /// <summary>
    /// The target the program's modules are for, which must be one that is compiled: the IR of another looks alike
    /// and passes its arguments in other ways, so that a program of it would run and do the wrong thing. A module
    /// that names no target goes with the others.
    /// </summary>
    private ProgramTarget Target()
    {
        (Module Module, ProgramTarget Target)? first = null;
        foreach (var module in _modules)
        {
            if (module.TargetTriple.Length == 0)
            {
                continue;
            }

            if (ProgramTargets.Of(module.TargetTriple) is not { } target)
            {
                throw new LinkException(
                    $"{module.Name} is for {module.TargetTriple}, which is not supported: a program is for {ProgramTargets.Supported}");
            }

            first ??= (module, target);
            if (target != first.Value.Target)
            {
                throw new LinkException(
                    $"{first.Value.Module.Name} is for {first.Value.Module.TargetTriple} and {module.Name} for {module.TargetTriple}: a program is of one target");
            }
        }

        return first?.Target ?? ProgramTarget.Wasm;
    }

    /// <summary>
    /// The width of the program's pointers: that of its modules, which must be one. A program is of one target,
    /// since the layout of every structure with a pointer in it depends on the width.
    /// </summary>
    private int PointerBits()
    {
        Module? first = null;
        foreach (var module in _modules)
        {
            first ??= module;
            if (module.PointerType.Bits != first.PointerType.Bits)
            {
                throw new LinkException(
                    $"{first.Name} has pointers of {first.PointerType.Bits} bits ({first.TargetTriple}) and {module.Name} of {module.PointerType.Bits} ({module.TargetTriple}): a program is of one target");
            }
        }

        return first?.PointerType.Bits ?? 64;
    }

    // ---- Symbols ----

    private static bool IsSymbol(GlobalValue value) =>
        !value.IsLocal && value.Linkage != Linkage.Appending && value is not Function { IsBuiltin: true };

    /// <summary>The symbol of a name that something of the program refers to, defines or exports.</summary>
    private Symbol SymbolOf(string name)
    {
        _named.Add(name);
        if (!_symbols.TryGetValue(name, out var symbol))
        {
            _symbols[name] = symbol = new Symbol();
        }

        return symbol;
    }

    private void AddSymbols(Module module)
    {
        // A call of a C library's function, by another name: a library that has the function is asked for it, and a
        // program without one is not wrong for that
        void AskFor(string function)
        {
            var called = SymbolOf(function);
            called.IsReferenced = called.IsNeeded = true;
        }

        if (ProgramTargets.Of(module.TargetTriple) == ProgramTarget.AArch64Linux && module.Functions.Exists(ReadsThreadPointer))
        {
            AskFor(Libcalls.ThreadPointer);
        }

        foreach (var value in AllValues(module))
        {
            if (value is Function { IsIntrinsic: true } intrinsic)
            {
                foreach (string function in Libcalls.NamesOf(intrinsic.Name!))
                {
                    AskFor(function);
                }
            }

            if (!IsSymbol(value))
            {
                continue;
            }

            if (Jumps.KeepsMask(value.Name!) && value.Linkage != Linkage.ExternalWeak)
            {
                AskFor(Jumps.MaskKeeper);
            }

            var symbol = SymbolOf(value.Name!);
            bool isDefinition = !value.IsDeclaration && value.Linkage != Linkage.AvailableExternally;
            if (!isDefinition)
            {
                symbol.IsReferenced = true;
                symbol.IsNeeded |= value.Linkage != Linkage.ExternalWeak;
                continue;
            }

            if (symbol.Definition is GlobalVariable { Linkage: Linkage.Common } one && value is GlobalVariable { Linkage: Linkage.Common } other)
            {
                // Each file may know another size of the variable (int f[]; char f[64];), which has room for all
                var (most, least) = other.ValueType.Size > one.ValueType.Size ? (other, one) : (one, other);
                most.Align = Math.Max(most.Align, least.Align);
                symbol.Definition = most;
                continue;
            }

            // (a common variable goes before a weak one, as with linkers of objects)
            bool isWeak = value.IsWeakDefinition;
            if (symbol.Definition is null || (symbol.IsWeak && (!isWeak || (value.Linkage == Linkage.Common))))
            {
                symbol.Definition = value;
                symbol.IsWeak = isWeak;
            }
            else if (!symbol.IsWeak && !isWeak)
            {
                throw new LinkException($"duplicate symbol: {value.Name} (in {symbol.Definition.Parent.Name} and in {module.Name})")
                {
                    IsOfMachineCode = (symbol.Definition.Parent.MachineCode ?? module.MachineCode) is not null,
                };
            }
        }
    }

    /// <summary>Whether a function has assembly that reads the thread pointer.</summary>
    private static bool ReadsThreadPointer(Function function) =>
        function.Blocks.Any(static block => block.Instructions.Any(static instruction =>
            instruction is CallInst { Callee: InlineAsm assembly } && Libcalls.NameOf(assembly) == Libcalls.ThreadPointer));

    private static IEnumerable<GlobalValue> AllValues(Module module)
    {
        foreach (var variable in module.Globals)
        {
            yield return variable;
        }

        foreach (var function in module.Functions)
        {
            yield return function;
        }

        foreach (var alias in module.Aliases)
        {
            yield return alias;
        }
    }

    private void ExtractArchiveMembers()
    {
        var members = _archiveMembers;

        // A name that members of two archives define is taken from the first of them, whichever member asks for it
        // and wherever that one is: a library that is put before another replaces what it defines of the other's
        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < members.Count; i++)
        {
            foreach (string name in members[i].Definitions)
            {
                first.TryAdd(name, i);
            }
        }

        // What the host is to know is needed, whether the program names it or not. (That is no reference: the linker makes
        // CallConstructorsSymbol for one that the program has.)
        foreach (string name in _options.Exports.Concat(_options.ExportsIfDefined))
        {
            SymbolOf(name).IsNeeded = true;
        }

        // What a member needs of those before it is taken before anything after it: of the members that define a name
        // weakly, the first that is taken has it
        var names = new PriorityQueue<string, int>();
        do
        {
            foreach (string name in _named)
            {
                if (first.TryGetValue(name, out int place))
                {
                    names.Enqueue(name, place);
                }
            }

            _named.Clear();
            if (names.TryDequeue(out string? next, out int index) && IsWanted(members[index], _symbols[next]))
            {
                var module = members[index].Load();
                if (_members.Add(module))
                {
                    Add(module);
                }
            }
        }
        while (names.Count > 0 || _named.Count > 0);

        bool IsWanted(ArchiveCandidate member, Symbol symbol) =>
            symbol.Definition is null ? symbol.IsNeeded : (symbol.IsReferenced || symbol.IsNeeded) && TakesThePlaceOf(member, symbol);

        // Of a member that is for the program's address model, what another member defines weakly does not keep it out:
        // which of the two was asked for first, that one for something else, would decide otherwise
        bool TakesThePlaceOf(ArchiveCandidate member, Symbol symbol) =>
            symbol.IsWeak && _wholes.GetValueOrDefault(symbol.Definition!.Parent, symbol.Definition.Parent) is var other &&
            _members.Contains(other) && member.Model is not null && ModelOf(other) is null;
    }

    // ---- Constructors ----

    /// <summary>
    /// Makes <see cref="CallConstructorsSymbol"/>: a function that calls what the modules list in
    /// <c>llvm.global_ctors</c> (C's <c>constructor</c> attribute, the initializers of C++'s static objects) or put into the
    /// section that these become in an object (<see cref="PriorityOfSection"/>), by priority and then in the order of the
    /// link. A linker of objects makes this function too, since only it sees every module's list; nothing calls it but the
    /// program (its C library's start) or the host.
    /// </summary>
    private void AddConstructors()
    {
        var constructors = new List<(ulong Priority, Function Function)>();
        int destructors = 0;
        var notCalled = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var variable in module.Globals)
            {
                if (PriorityOfSection(variable) is { } priorityOfSection)
                {
                    // (linkonce data that lost to another of its name is dropped)
                    if (variable.Linkage is Linkage.LinkOnceAny or Linkage.LinkOnceODR && _symbols[variable.Name!].Definition != variable)
                    {
                        continue;
                    }

                    foreach (var entry in variable.Initializer is ConstantAggregate several ? several.Elements : [variable.Initializer!])
                    {
                        if (entry is Function function)
                        {
                            constructors.Add((priorityOfSection, function));
                        }
                        else if (entry is not (ConstantNull or ConstantZero))
                        {
                            throw new LinkException($"{module.Name}: '{variable.Name}' is in the section {variable.Section} and names no function that is to run at the start");
                        }
                    }

                    continue;
                }

                if (IsInSectionThatIsNotCalled(variable))
                {
                    notCalled.Add(variable.Section!);
                    continue;
                }

                if (variable.Linkage != Linkage.Appending || variable.Initializer is not ConstantAggregate list)
                {
                    continue;
                }

                if (variable.Name == "llvm.global_dtors")
                {
                    destructors += list.Elements.Length;
                    continue;
                }

                if (variable.Name != "llvm.global_ctors")
                {
                    continue;
                }

                foreach (var entry in list.Elements)
                {
                    if (entry is ConstantAggregate { Elements: [ConstantInt priority, Function function, ..] })
                    {
                        constructors.Add(((ulong)priority.Value, function));
                    }
                    else if (entry is not (ConstantZero or ConstantAggregate { Elements: [_, ConstantNull or ConstantZero, ..] }))
                    {
                        throw new LinkException($"{module.Name}: an entry of llvm.global_ctors that names no function");
                    }
                }
            }
        }

        if (destructors > 0)
        {
            // (clang makes these of C's destructor attribute alone: C++ registers its destructors with __cxa_atexit)
            _logger.LogWarning(
                "{Count} function(s) of llvm.global_dtors (C's destructor attribute) are not called when the program ends: this is not supported", destructors);
        }

        foreach (string section in notCalled)
        {
            _logger.LogWarning("The functions that variables in the section {Section} name are not called when the program starts or ends: this is not supported", section);
        }

        _symbols.TryGetValue(CallConstructorsSymbol, out var symbol);
        if (symbol?.Definition is not null || _modules.Count == 0)
        {
            return;
        }

        bool isReferenced = symbol is { IsReferenced: true };
        bool isExported = _options.ExportAllFunctions || _options.Exports.Contains(CallConstructorsSymbol) || _options.ExportsIfDefined.Contains(CallConstructorsSymbol);
        if (constructors.Count == 0 && !isReferenced && !_options.Exports.Contains(CallConstructorsSymbol))
        {
            return;
        }

        if (!isReferenced && !isExported)
        {
            _logger.LogWarning(
                "The program has {Count} constructor(s), and it neither calls {Symbol} nor exports it: nothing can run them",
                constructors.Count, CallConstructorsSymbol);
        }

        var first = _modules[0];
        var made = new Module { Name = "<constructors>", TargetTriple = first.TargetTriple, DataLayout = first.DataLayout, PointerType = first.PointerType };
        var nothing = new VoidType();
        var caller = new Function
        {
            Type = first.PointerType,
            Name = CallConstructorsSymbol,
            FunctionType = new FunctionType { Return = nothing, Params = [] },
            Linkage = Linkage.External,
        };
        var block = caller.AddBlock(new BasicBlock { Type = new LabelType() });
        foreach (var (_, constructor) in constructors.OrderBy(static c => c.Priority))
        {
            if (constructor.FunctionType.Params.Length != 0)
            {
                throw new LinkException($"{constructor.Parent.Name}: the constructor '{constructor.Name}' takes arguments");
            }

            block.Instructions.Add(new CallInst
            {
                Type = constructor.FunctionType.Return,
                Op = Opcode.Call,
                Callee = constructor,
                FunctionType = constructor.FunctionType,
                Parent = block,
            });
        }

        block.Instructions.Add(new Instruction { Type = nothing, Op = Opcode.Ret, Parent = block });
        made.Add(caller);
        Add(made);
    }

    /// <summary>
    /// The priority of the constructors that a variable in <c>.init_array</c> names, or null for any other variable. Natively
    /// the startup code calls the functions in that section, and Rust has no other way to declare a constructor.
    /// </summary>
    private ulong? PriorityOfSection(GlobalVariable variable)
    {
        const ulong Usual = 65535;
        return !IsInSection(variable, Constructors) ? null
            : variable.Section!.Length == Constructors.Length ? Usual
            : ulong.TryParse(variable.Section.AsSpan(Constructors.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ulong priority) ? priority
            : null;
    }

    private const string Constructors = ".init_array";

    /// <summary>
    /// Whether a variable is in another of the sections whose functions a native program calls when it starts or ends, or in
    /// <c>.init_array</c> with a suffix that is no priority.
    /// </summary>
    private bool IsInSectionThatIsNotCalled(GlobalVariable variable) =>
        PriorityOfSection(variable) is null &&
        SectionsOfStartAndEnd.Any(name => IsInSection(variable, name));

    private static readonly string[] SectionsOfStartAndEnd = [Constructors, ".preinit_array", ".fini_array", ".ctors", ".dtors"];

    /// <summary>Whether the program has a variable in a section NAME or NAME.SUFFIX.</summary>
    /// <remarks>With a linker script the program finds the section by symbols of the script, and calls the functions itself.</remarks>
    private bool IsInSection(GlobalVariable variable, string name) =>
        _options.Script is null && variable is { IsDeclaration: false, Linkage: not Linkage.AvailableExternally, Section: { } section } &&
        section.StartsWith(name, StringComparison.Ordinal) && (section.Length == name.Length || section[name.Length] == '.');

    // ---- Jumps ----

    /// <summary>
    /// Makes the functions that note a place of a function and go back to it (<see cref="Jumps"/>): those that the
    /// program refers to, not only weakly, and that nothing of it defines, its libraries included.
    /// </summary>
    private void AddJumps()
    {
        Module? made = null;
        bool keepsMasks = _symbols.TryGetValue(Jumps.MaskKeeper, out var keeper) && keeper.Definition is not null;
        foreach (string name in Jumps.Names)
        {
            if (!_symbols.TryGetValue(name, out var symbol) || symbol.Definition is not null || !symbol.IsNeeded)
            {
                continue;
            }

            // (the type is that of the first module that declares it as C does. An object of WebAssembly has numbers
            // where C has pointers, and is not what the functions are made for: where nothing else names one, it
            // stays an import.)
            var first = _modules[0];
            var function = _modules
                .SelectMany(static module => module.Functions)
                .Where(function => function.Name == name && IsSymbol(function))
                .Select(declaration => Jumps.Make(name, declaration.FunctionType, first.PointerType, keepsMasks))
                .FirstOrDefault(static made => made is not null);
            if (function is not null)
            {
                made ??= new Module { Name = Jumps.ModuleName, TargetTriple = first.TargetTriple, DataLayout = first.DataLayout, PointerType = first.PointerType };
                made.Add(function);
                if (Jumps.KeeperOf(function) is { } called)
                {
                    made.Add(called);
                }
            }
        }

        if (made is not null)
        {
            Add(made);
        }
    }

    // ---- Exceptions ----

    /// <summary>
    /// Makes the functions by which exceptions of the program's language are thrown and taken (<see cref="Unwinder"/>): those
    /// that the program refers to, not only weakly, and that nothing of it defines.
    /// </summary>
    private void AddUnwinder(ProgramTarget target)
    {
        // (elsewhere the registers that a pad is entered with have other numbers, or none: nothing is compiled there that throws)
        if (target != ProgramTarget.AArch64Linux)
        {
            return;
        }

        Module? made = null;
        foreach (string name in Unwinder.Names)
        {
            if (!_symbols.TryGetValue(name, out var symbol))
            {
                continue;
            }

            if (symbol.Definition is not null)
            {
                // One that walks the frames of a machine's stack finds none here, and would say of each exception that nobody
                // takes it
                if (_landing is not null)
                {
                    throw new LinkException(
                        $"{symbol.Definition.Parent.Name} defines '{name}', and functions of {_landing.Name} catch exceptions, for which Rilica makes that function: "
                        + "the library that has it (libunwind, libgcc_eh) is to be left out of the link");
                }

                continue;
            }

            if (symbol.IsNeeded)
            {
                var first = _modules[0];
                made ??= new Module { Name = Unwinder.ModuleName, TargetTriple = first.TargetTriple, DataLayout = first.DataLayout, PointerType = first.PointerType };
                made.Add(Unwinder.Make(name, first.PointerType));
                _throws |= Unwinder.Throws(name);
            }
        }

        if (made is not null)
        {
            Add(made);
        }
    }

    /// <summary>
    /// Has no exception get out of a program that throws any: the host calls functions that have a landing pad
    /// (<see cref="EntryGuards"/>). Once it is known what every name is.
    /// </summary>
    private void GuardEntries(ProgramTarget target, Dictionary<string, GlobalValue> definitions)
    {
        if (!_throws)
        {
            return;
        }

        var guards = new EntryGuards(
            _modules.Find(static module => module.Name == Unwinder.ModuleName)!,
            hasStack: _options.AddressModel != AddressModel.Host,
            name => FunctionOf(definitions.GetValueOrDefault(name)));

        // The first function of each thread, which the host is given the address of
        foreach (var module in _modules.Where(static module => module.Functions.Exists(static function => function.IsMethodAddress)))
        {
            foreach (var call in module.Functions.SelectMany(static function => function.Blocks).SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                if (call is { Callee: Function { IsMethodAddress: true }, Operands: [Function first] } && FunctionOf(first.Resolved) is { IsDeclaration: false } function)
                {
                    call.Operands[0] = guards.StartOf(function);
                }
            }
        }

        // The exports, of which one starts the program or the library
        var exported = new HashSet<Function>(ReferenceEqualityComparer.Instance);
        exported.UnionWith(
            _options.Exports.Concat(_options.ExportsIfDefined).Select(name => FunctionOf(definitions.GetValueOrDefault(name)))
                .Concat(_modules.SelectMany(static module => module.Functions).Where(function => ExportedNameOf(function) is not null))
                .OfType<Function>().Where(static function => !function.IsDeclaration));
        Function?[] starts = [.. ((string[])[ProgramTargets.StartOf(target), ProgramTargets.StartOfLibrary]).Select(name => FunctionOf(definitions.GetValueOrDefault(name)))];
        foreach (var function in exported)
        {
            _entries.Add(function, starts.Contains(function) ? guards.StartOf(function) : guards.ExportOf(function));
        }
    }

    // ---- Machine code ----

    /// <summary>
    /// Has the machine code of the program translated, now that it is known what every name is: what a function is called
    /// with decides its type, which machine code does not say. The symbols are to be resolved again afterwards; whether
    /// that is so is what is returned.
    /// </summary>
    private bool BindMachineCode()
    {
        var modules = _modules.FindAll(static module => module.MachineCode is not null);
        if (modules.Count == 0)
        {
            return false;
        }

        if (_options.MachineCode is not { } binder)
        {
            throw new LinkException($"{modules[0].Name} is machine code, and nothing was given to translate it");
        }

        var bound = binder.Bind(new MachineCodeRequest(_modules, _options.Exports, _options.AddressModel, _logger));
        foreach (var symbol in _symbols.Values)
        {
            if (symbol.Definition is Function function && bound.Definitions.TryGetValue(function, out var translated))
            {
                symbol.Definition = translated;
            }
        }

        _bound = bound.Declarations;
        return true;
    }

    /// <summary>Sets <see cref="GlobalValue.Resolved"/> of every symbol of every module.</summary>
    private Dictionary<string, GlobalValue> Resolve()
    {
        var definitions = new Dictionary<string, GlobalValue>(StringComparer.Ordinal);
        foreach (var (name, symbol) in _symbols)
        {
            if (symbol.Definition is not null)
            {
                definitions[name] = symbol.Definition;
            }
        }

        foreach (var module in _modules)
        {
            foreach (var value in AllValues(module))
            {
                if (value.IsLocal)
                {
                    value.Resolved = value;
                }
                else if (IsSymbol(value))
                {
                    value.Resolved = value is Function function && _bound.TryGetValue(function, out var version) ? version : _symbols[value.Name!].Definition;
                }
            }
        }

        return definitions;
    }

    /// <summary>
    /// Finds what every function symbol stands for: through aliases to a definition, or an import where nothing
    /// defines it.
    /// </summary>
    private Dictionary<Function, FunctionTarget> ResolveFunctions(out List<ImportedFunction> imports)
    {
        var targets = new Dictionary<Function, FunctionTarget>();
        var defined = new Dictionary<Function, DefinedFunction>();
        var imported = new Dictionary<string, ImportedFunction>(StringComparer.Ordinal);
        imports = [];

        foreach (var module in _modules)
        {
            foreach (var function in module.Functions)
            {
                if (function.IsBuiltin || function.Linkage == Linkage.Appending)
                {
                    continue;
                }

                GlobalValue? resolved = function.Resolved;
                for (int depth = 0; resolved is GlobalAlias alias && depth < 16; depth++)
                {
                    resolved = AliasTarget(alias);
                }

                if (resolved is Function { IsDeclaration: false } definition)
                {
                    if (!defined.TryGetValue(definition, out var target))
                    {
                        defined[definition] = target = new DefinedFunction { Name = definition.Name!, Function = definition };
                    }

                    targets[function] = target;
                }
                else if (resolved is null && function.Linkage != Linkage.ExternalWeak)
                {
                    if (!imported.TryGetValue(function.Name!, out var import))
                    {
                        var declaration = HasPrototype(function) ? function : DeclarationWithPrototype(function.Name!) ?? function;
                        import = new ImportedFunction
                        {
                            Name = function.Name!,
                            ImportModule = function.GetAttribute("wasm-import-module") ?? "env",
                            ImportName = function.GetAttribute("wasm-import-name") ?? function.Name!,
                            Declaration = declaration,
                            TypeOfCalls = HasPrototype(declaration) ? null : TypeOfCalls(declaration),
                        };
                        imported[function.Name!] = import;
                        imports.Add(import);
                    }

                    targets[function] = import;
                }
            }
        }

        return targets;
    }

    /// <summary>
    /// Whether a declaration says what the function takes. One in C without a prototype (<c>int f();</c>) does not: in IR
    /// it is <c>i32 (...)</c>, as if it took any number of arguments, and clang marks it for WebAssembly, where a function
    /// has the one type that it is imported with.
    /// </summary>
    private static bool HasPrototype(Function function) =>
        function.GetAttribute("no-prototype") is null || function.FunctionType is not { IsVarArg: true, Params: [] };

    private Function? DeclarationWithPrototype(string name) =>
        _modules.SelectMany(static module => module.Functions).FirstOrDefault(function => function.Name == name && !function.IsLocal && HasPrototype(function));

    /// <summary>
    /// The type of an import that no declaration has a prototype of: that of its first call, as LLVM's back end for
    /// WebAssembly has it. One that is never called takes nothing.
    /// </summary>
    private FunctionType TypeOfCalls(Function declaration) =>
        _modules.SelectMany(static module => module.Functions)
            .SelectMany(static function => function.Blocks)
            .SelectMany(static block => block.Instructions)
            .OfType<CallInst>()
            .FirstOrDefault(call => call.Callee is Function { IsLocal: false } callee && callee.Name == declaration.Name && !call.FunctionType.IsVarArg)
            ?.FunctionType
        ?? new FunctionType { Return = declaration.FunctionType.Return, Params = [] };

    /// <summary>What an alias names, when that is a symbol and nothing computed from one.</summary>
    internal static GlobalValue? AliasTarget(GlobalAlias alias)
    {
        Constant aliasee = alias.Aliasee;
        while (aliasee is ConstantExpr { Op: Opcode.BitCast or Opcode.AddrSpaceCast } cast)
        {
            aliasee = cast.Operands[0];
        }

        return aliasee is GlobalValue value ? value.Resolved : null;
    }

    /// <summary>The function that a symbol stands for, through aliases, or null for one that is no function.</summary>
    private static Function? FunctionOf(GlobalValue? value)
    {
        for (int depth = 0; value is GlobalAlias alias && depth < 16; depth++)
        {
            value = AliasTarget(alias);
        }

        return value as Function;
    }

    // ---- Layout ----

    /// <summary>The name of the section a variable goes to, as LLVM's back end names the sections of an object.</summary>
    internal static string SectionOf(GlobalVariable variable)
    {
        if (variable.Section is not null)
        {
            return variable.Section;
        }

        // A private symbol has the assembler's prefix for local labels
        string name = variable.Linkage == Linkage.Private ? ".L" + variable.Name : variable.Name!;
        bool isZero = variable.Initializer is { } initializer && IsZeroOrUndefined(initializer);
        if (variable.IsThreadLocal)
        {
            return (isZero ? ".tbss." : ".tdata.") + name;
        }

        if (isZero && !variable.IsConstant)
        {
            return ".bss." + name;
        }

        return (variable.IsConstant ? ".rodata." : ".data.") + name;
    }

    /// <summary>
    /// Whether a value is all zero bits or has no value to keep, as a compiler's back end asks before it puts a
    /// variable with the zeroed data: zero, null, undef, or an aggregate of nothing but those (an empty structure is
    /// written as undef, alone or inside what holds it). Minus zero is not zero bits.
    /// </summary>
    private static bool IsZeroOrUndefined(Constant value) => value switch
    {
        ConstantZero or ConstantNull or ConstantUndef => true,
        ConstantInt constant => constant.IsZero,
        ConstantFloat constant => constant.IsZeroBits,
        ConstantAggregate aggregate => Array.TrueForAll(aggregate.Elements, IsZeroOrUndefined),
        _ => false,
    };

    private List<InputChunk> CollectChunks()
    {
        var chunks = new List<InputChunk>();
        foreach (var module in _modules)
        {
            // The variables of one module that name the same section make one chunk, at the place of the first
            var named = new Dictionary<string, InputChunk>(StringComparer.Ordinal);
            foreach (var variable in module.Globals)
            {
                if (variable.IsDeclaration || variable.Linkage is Linkage.Appending or Linkage.AvailableExternally)
                {
                    continue;
                }

                // A definition that lost to another of its name: linkonce data is dropped, as a comdat would be
                bool isLive = variable.Resolved == variable;
                if (!isLive && variable.Linkage is Linkage.LinkOnceAny or Linkage.LinkOnceODR)
                {
                    continue;
                }

                // (what makes a section's variables a thread's own is a flag of the section, which its name need not say)
                string section = SectionOf(variable);
                if (variable is { IsThreadLocal: true, Section: not null } && _options.AddressModel == AddressModel.Host)
                {
                    section = ".tdata." + section;
                }

                InputChunk? chunk;
                if (variable.Section is null)
                {
                    chunk = new InputChunk { Section = section, Module = module };
                    chunks.Add(chunk);
                }
                else if (!named.TryGetValue(section, out chunk))
                {
                    named[section] = chunk = new InputChunk { Section = section, Module = module };
                    chunks.Add(chunk);
                }

                long offset = AlignUp(chunk.Size, variable.Align);
                chunk.Members.Add((variable, offset));
                chunk.Size = offset + variable.ValueType.Size;
                chunk.Align = Math.Max(chunk.Align, variable.Align);
            }
        }

        return chunks;
    }

    /// <summary>
    /// Where the thread-local variables are, which the default layout places one after another: those that are zero at
    /// first after the others.
    /// </summary>
    private static ThreadLocalTemplate? FindThreadLocals(Dictionary<GlobalVariable, long> addresses)
    {
        long start = long.MaxValue, initialized = 0, end = 0;
        int align = 1;
        foreach (var (variable, address) in addresses)
        {
            if (!variable.IsThreadLocal)
            {
                continue;
            }

            long after = address + variable.ValueType.Size;
            start = Math.Min(start, address);
            end = Math.Max(end, after);
            align = Math.Max(align, variable.Align);
            if (!IsZeroOrUndefined(variable.Initializer!))
            {
                initialized = Math.Max(initialized, after);
            }
        }

        if (start == long.MaxValue)
        {
            return null;
        }

        // A variable is as aligned in a copy as here, where the copy begins at a multiple of what any of them asks
        start -= start % align;
        return new ThreadLocalTemplate(start, Math.Max(initialized - start, 0), end - start, align);
    }

    private static long AlignUp(long value, long align) => align <= 1 ? value : (value + align - 1) / align * align;

    private long StackSize()
    {
        if (_options.AddressModel != AddressModel.Host || NamesStackPointer())
        {
            return _options.DefaultStackSize ?? 1 << 20;
        }

        return _options.DefaultStackSize is null
            ? 0
            : throw new LinkException("a program with addresses of the host has no stack of its own whose size could be said: its variables are on that of the thread that runs it");
    }

    /// <summary>Whether code of the program reads or writes the stack pointer itself: no function of C does.</summary>
    private bool NamesStackPointer()
    {
        foreach (var module in _modules)
        {
            foreach (var function in module.Functions)
            {
                if (function.IsRegisterAccessor && function.Name!.EndsWith("." + _options.StackPointerSymbol, StringComparison.Ordinal))
                {
                    return true;
                }

                foreach (var block in function.Blocks)
                {
                    foreach (var instruction in block.Instructions)
                    {
                        if (instruction is CallInst { Callee: InlineAsm asm } &&
                            asm.Statements.Any(statement => statement.Contains(_options.StackPointerSymbol, StringComparison.Ordinal)))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The layout of a program that brings no script. The stack is before the data and not after it: it grows downwards, and
    /// one that is too small would write over the data and go on. The names that linkers of machine code give the ends of
    /// text, of data and of the program (<c>etext</c>, <c>edata</c>, <c>end</c>) are there where the program asks for them:
    /// they are no reserved ones, and <c>end</c> is a likely name for something else.
    /// </summary>
    /// <param name="named">The sections that are to lie in one piece each, for the program asks for their bounds.</param>
    private LinkerScript DefaultScript(IEnumerable<string> named) => ScriptParser.Parse(
        $$"""
        SECTIONS
        {
          . = {{_options.DefaultBase ?? (_options.AddressModel == AddressModel.Host ? 0 : 0x10000)}};
          __stack_low = .;
          . = . + {{StackSize()}};
          . = ALIGN(16);
          __stack_high = .;
          {{_options.StackPointerSymbol}} = .;
          __dso_handle = .;
          {{Provide("etext", "_etext")}}
          {{(_options.AddressModel == AddressModel.Host ? $"{NearVariables.Section} : {{ *({NearVariables.Section}.*) }}" : "")}}
          .rodata : { *(.rodata .rodata.*) }
          .data : { *(.data .data.*) }
          {{Provide("edata", "_edata")}}
          .tdata : { *(.tdata .tdata.*) *(.tbss .tbss.*) }
          {{Provide("__bss_start")}}
          .bss : { *(.bss .bss.*) *(COMMON) }
          {{string.Join(' ', named.Select(static name => $"{name} : {{ *({name}) }}"))}}
          .other : { *(*) }
          __data_end = .;
          {{Provide("end", "_end")}}
          . = ALIGN(16);
          __heap_base = .;
          . = ALIGN(65536);
          __heap_end = .;
        }
        """,
        "<default layout>");

    /// <summary>
    /// Assignments of the place in the layout to those of the names that the program refers to as variables and does not
    /// define. A function of such a name is one that is missing, as any other: an address of data is no function here.
    /// </summary>
    private string Provide(params string[] names) => string.Join(' ', names.Where(IsAskedFor).Select(static name => $"{name} = .;"));

    /// <summary>Whether the program refers to a variable of the name and does not define it.</summary>
    private bool IsAskedFor(string name) =>
        _symbols.TryGetValue(name, out var symbol) && symbol.Definition is null &&
        _modules.Exists(module => module.Globals.Exists(variable => variable.Name == name && !variable.IsLocal));

    /// <summary>
    /// The names of the sections whose start or end the program refers to by <c>__start_NAME</c> or <c>__stop_NAME</c>
    /// and does not define itself. A linker of machine code defines the two for every section whose name could be one
    /// of C's; here a section that nobody asks about stays where it would be without them.
    /// </summary>
    private SortedSet<string> BoundedSections()
    {
        var sections = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (name, symbol) in _symbols)
        {
            string? section =
                symbol.Definition is not null ? null
                : name.StartsWith(SectionStartPrefix, StringComparison.Ordinal) ? name[SectionStartPrefix.Length..]
                : name.StartsWith(SectionStopPrefix, StringComparison.Ordinal) ? name[SectionStopPrefix.Length..]
                : null;
            if (!string.IsNullOrEmpty(section) && !char.IsAsciiDigit(section[0]) && section.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                sections.Add(section);
            }
        }

        return sections;
    }

    // ---- The function table ----

    /// <summary>
    /// Numbers the functions whose address is taken, in the order the program names them: module by module, the
    /// initializers of a module's variables first and its code after them. The same program gets the same numbers.
    /// </summary>
    /// <remarks>
    /// The first is 1, as WebAssembly's linker has it. In a program for Linux it is 3: C compares a signal's handler with
    /// 1 and 2, addresses that no function has there (<c>SIG_IGN</c>, and <c>SIG_HOLD</c> of <c>sigset</c>).
    /// </remarks>
    private void AssignTable(LinkedProgram program, SortedSet<string> boundedSections)
    {
        var table = program.Target == ProgramTarget.AArch64Linux ? new List<FunctionTarget?> { null, null, null } : [null];
        int firstNumber = table.Count;
        var visited = new HashSet<Constant>(ReferenceEqualityComparer.Instance);

        void Take(Function function)
        {
            if (function.IsBuiltin)
            {
                return;
            }

            GlobalValue? resolved = function.Resolved ?? function;
            for (int depth = 0; resolved is GlobalAlias alias && depth < 16; depth++)
            {
                Visit(alias.Aliasee);
                resolved = AliasTarget(alias);
            }

            var target = program.ResolveFunction(function);
            if (target is not null && target.TableIndex == 0)
            {
                target.TableIndex = table.Count;
                table.Add(target);
            }
        }

        void Visit(Value value)
        {
            if (value is not Constant constant || constant is ConstantInt or ConstantNull or ConstantZero or ConstantUndef or ConstantBytes or ConstantFloat)
            {
                return;
            }

            if (!visited.Add(constant))
            {
                return;
            }

            switch (constant)
            {
                case Function function:
                    Take(function);
                    break;
                case GlobalAlias alias:
                    Visit(alias.Aliasee);
                    break;

                // (what a variable is declared as may be a function: machine code does not say what it takes the address of)
                case GlobalVariable { IsDeclaration: true, Resolved: { } and not GlobalVariable and var other }:
                    Visit(other);
                    break;
                case ConstantAggregate aggregate:
                    foreach (var element in aggregate.Elements)
                    {
                        Visit(element);
                    }

                    break;
                case ConstantExpr expression:
                    foreach (var operand in expression.Operands)
                    {
                        Visit(operand);
                    }

                    break;
            }
        }

        foreach (var module in _modules)
        {
            foreach (var variable in module.Globals)
            {
                if (variable.Initializer is not null && variable.Linkage != Linkage.Appending)
                {
                    Visit(variable.Initializer);
                }
            }

            foreach (var function in module.Functions)
            {
                foreach (var block in function.Blocks)
                {
                    foreach (var instruction in block.Instructions)
                    {
                        foreach (var operand in instruction.Operands)
                        {
                            Visit(operand);
                        }
                    }
                }
            }
        }

        // An exported symbol that is an alias of a function has the function's address as its value
        program.Table = NumberSectionsTogether(program, table, firstNumber, boundedSections);
    }

    /// <summary>
    /// Gives the functions of a section whose bounds the program asks for the last numbers, one after another, and the
    /// bounds the numbers around them. A function has no place in the memory, but a program that asks whether one is of
    /// the section (libc++, whether <c>operator new</c> is still its own) compares addresses, and a function's is its
    /// number.
    /// </summary>
    private List<FunctionTarget?> NumberSectionsTogether(
        LinkedProgram program, List<FunctionTarget?> table, int firstNumber, SortedSet<string> boundedSections)
    {
        // (also a section all of whose functions lost to others of their names is there)
        var sections = boundedSections
            .Where(name => _modules.Exists(module => module.Functions.Exists(function => !function.IsDeclaration && function.Section == name)))
            .ToList();
        if (sections.Count == 0)
        {
            return table;
        }

        // A stable sort, with the functions of no such section first
        string? SectionOf(FunctionTarget? target) =>
            target is DefinedFunction { Function.Section: { } section } && sections.Contains(section) ? section : null;
        List<FunctionTarget?> ordered = [.. table.Take(firstNumber), .. table.Skip(firstNumber).OrderBy(SectionOf, StringComparer.Ordinal)];
        for (int number = firstNumber; number < ordered.Count; number++)
        {
            ordered[number]!.TableIndex = number;
        }

        var bounds = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string section in sections)
        {
            int first = ordered.FindIndex(target => SectionOf(target) == section);
            int start = first < 0 ? ordered.Count : first;
            int stop = start + ordered.Count(target => SectionOf(target) == section);

            // (where pointers are addresses the entry of a higher number has the lower address)
            (bounds[SectionStartPrefix + section], bounds[SectionStopPrefix + section]) =
                program.AddressModel == AddressModel.Host ? (stop - 1, start - 1) : (start, stop);
        }

        program.FunctionSectionBounds = bounds;
        return ordered;
    }

    // ---- The image ----

    /// <summary>The initial memory, and the addresses in it of the words that have an address of the program's data.</summary>
    private (List<DataSegment> Segments, List<long> Relocations) BuildImage(LinkedProgram program, List<InputChunk> chunks, Layout layout)
    {
        long low = long.MaxValue, high = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.Address >= 0 && chunk.Size > 0)
            {
                low = Math.Min(low, chunk.Address);
                high = Math.Max(high, chunk.Address + chunk.Size);
            }
        }

        foreach (var (address, bytes) in layout.Data)
        {
            low = Math.Min(low, address);
            high = Math.Max(high, address + bytes.Length);
        }

        if (high <= low)
        {
            return ([], []);
        }

        if (high - low > int.MaxValue / 2)
        {
            throw new LinkException($"the data of the program spans 0x{low:x} to 0x{high:x}, which is too much for one image");
        }

        var image = new byte[high - low];
        var relocations = new List<long>();
        var offsets = new List<int>();
        foreach (var chunk in chunks)
        {
            if (chunk.Address < 0)
            {
                continue;
            }

            foreach (var (variable, offset) in chunk.Members)
            {
                // One without a size is at an address that may be outside the image: past its last byte, or before its first
                if (variable.ValueType.Size == 0)
                {
                    continue;
                }

                long address = chunk.Address + offset;
                try
                {
                    program.WriteBytes(variable.Initializer!, image.AsSpan((int)(address - low), (int)variable.ValueType.Size), offsets);
                }
                catch (RelocationException e)
                {
                    throw new LinkException($"the initial value of '{variable.Name}' ({chunk.Module.Name}) has what is not known before the program is loaded: {e.Message}")
                    {
                        IsOfMachineCode = chunk.Module.MachineCode is not null,
                    };
                }

                relocations.AddRange(offsets.Select(at => address + at));
                offsets.Clear();
            }
        }

        foreach (var (address, bytes) in layout.Data)
        {
            bytes.CopyTo(image.AsSpan((int)(address - low)));
        }

        relocations.Sort();
        return (SplitAtZeros(image, low), relocations);
    }

    /// <summary>
    /// Cuts an image into the runs that are not zero. Memory is zero where no segment lies, so zero-initialized
    /// data is not stored, whatever section it is in.
    /// </summary>
    private static List<DataSegment> SplitAtZeros(byte[] image, long baseAddress)
    {
        // A gap of zeros shorter than this stays inside a segment
        const int MinimumGap = 64;
        var segments = new List<DataSegment>();
        int position = 0;
        while (position < image.Length)
        {
            int start = image.AsSpan(position).IndexOfAnyExcept((byte)0);
            if (start < 0)
            {
                break;
            }

            start += position;
            int end = start;
            while (end < image.Length)
            {
                int zeros = image.AsSpan(end).IndexOf((byte)0);
                if (zeros < 0)
                {
                    end = image.Length;
                    break;
                }

                end += zeros;
                int next = image.AsSpan(end).IndexOfAnyExcept((byte)0);
                if (next < 0 || next >= MinimumGap)
                {
                    break;
                }

                end += next;
            }

            segments.Add(new DataSegment(baseAddress + start, image[start..end]));
            position = end;
        }

        return segments;
    }

    // ---- Exports and checks ----

    private void ResolveExports(LinkedProgram program, Dictionary<string, GlobalValue> definitions)
    {
        var functions = new List<FunctionExport>();
        var addresses = new List<AddressExport>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void ExportFunction(string name, Function function)
        {
            if (program.ResolveFunction(function) is { } itself && seen.Add(name))
            {
                functions.Add(new FunctionExport(name, _entries.TryGetValue(function, out var entry) ? program.ResolveFunction(entry)! : itself) { Function = itself });
            }
        }

        bool ExportSymbol(string name)
        {
            if (definitions.TryGetValue(name, out var definition))
            {
                if (FunctionOf(definition) is { } function)
                {
                    ExportFunction(name, function);
                    return true;
                }
            }

            if (program.TryGetSymbolAddress(name, out long address, out bool isThreadLocal))
            {
                if (seen.Add(name))
                {
                    addresses.Add(new AddressExport(name, address) { IsThreadLocal = isThreadLocal, Size = (definition as GlobalVariable)?.ValueType.Size });
                }

                return true;
            }

            return false;
        }

        foreach (string name in _options.Exports)
        {
            if (!ExportSymbol(name))
            {
                throw new LinkException($"the exported symbol '{name}' is not defined");
            }
        }

        foreach (string name in _options.ExportsIfDefined)
        {
            ExportSymbol(name);
        }

        foreach (var function in _modules.SelectMany(static module => module.Functions))
        {
            if (ExportedNameOf(function) is { } name)
            {
                ExportFunction(name, function);
            }
        }

        program.FunctionExports = functions;
        program.AddressExports = addresses;
    }

    /// <summary>
    /// The name that the host knows a function by which the options do not name: a function may say it by its attribute, and all may
    /// be asked for.
    /// </summary>
    private string? ExportedNameOf(Function function) =>
        function.IsDeclaration || function.Resolved != function ? null :
        function.GetAttribute("wasm-export-name") ?? (_options.ExportAllFunctions && !function.IsLocal ? function.Name : null);

    /// <summary>A variable that nothing defines cannot be an import: its address would have to be known.</summary>
    private void CheckUndefinedData(LinkedProgram program)
    {
        var undefined = new List<string>();
        foreach (var module in _modules)
        {
            foreach (var variable in module.Globals)
            {
                if (variable.IsDeclaration && variable.Resolved is null && variable.Linkage != Linkage.ExternalWeak &&
                    !program.ScriptSymbols.ContainsKey(variable.Name!) && !program.FunctionSectionBounds.ContainsKey(variable.Name!) &&
                    !variable.Name!.StartsWith("llvm.", StringComparison.Ordinal))
                {
                    undefined.Add($"{variable.Name} (referenced by {module.Name})");
                }
            }
        }

        if (undefined.Count > 0)
        {
            throw new LinkException("undefined data symbols:\n  " + string.Join("\n  ", undefined.Distinct().Take(50))) { IsOfUndefinedSymbols = true };
        }
    }
}
