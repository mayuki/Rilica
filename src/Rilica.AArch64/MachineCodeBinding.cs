using Microsoft.Extensions.Logging;
using Rilica.AArch64.Lifting;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.AArch64;

/// <summary>The translation of the machine code of one program (<see cref="MachineCodeBinder"/>).</summary>
internal sealed partial class MachineCodeBinding(MachineCodeRequest request, MissingMachineCode missing)
{
    /// <summary>The functions named in a message before the rest are only counted.</summary>
    private const int FunctionsNamed = 6;

    /// <summary>A function in machine code as the program has it, for one type.</summary>
    /// <param name="Type">
    /// The type and what is said of its parameters; null for the one that machine code calls, which takes the registers.
    /// </param>
    private sealed record Version(MachineCodeObject Source, CodePlace Place, string? Type, Function Function);

    private readonly MissingMachineCode _missing = missing;

    private bool UsesHostAddresses => request.AddressModel == AddressModel.Host;

    private readonly List<MachineCodeObject> _objects = [.. request.Modules.Select(static module => module.MachineCode).OfType<MachineCodeObject>()];

    /// <summary>The functions without content that stand for the names of code, with where that is.</summary>
    private readonly Dictionary<Function, (MachineCodeObject Source, CodePlace Place)> _entries = new(ReferenceEqualityComparer.Instance);

    /// <summary>The versions of each function, in the order in which they were asked for.</summary>
    private readonly Dictionary<(MachineCodeObject Source, CodePlace Place), List<Version>> _versions = [];

    private readonly Dictionary<Function, Version> _versionOf = new(ReferenceEqualityComparer.Instance);

    /// <summary>The version that a name stands for: the first that was asked for by it.</summary>
    private readonly Dictionary<Function, Version> _named = new(ReferenceEqualityComparer.Instance);

    /// <summary>The version that a function which C declares, or a weak one that it defines, stands for.</summary>
    private readonly Dictionary<Function, Version> _declared = new(ReferenceEqualityComparer.Instance);

    /// <summary>The functions without a type of which C has the address.</summary>
    private readonly HashSet<Function> _addressed = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<(Module Module, string Name), Function> _builtins = [];

    /// <summary>What of the machine code is not supported, and whether it would be gone without the object that has it.</summary>
    private readonly List<(string Text, bool IsOfObject)> _problems = [];

    private readonly PassedRegisters _passed = new();

    /// <summary>The functions that have instructions which the processor lacks, by what these need.</summary>
    private readonly SortedDictionary<string, SortedSet<string>> _lacking = new(StringComparer.Ordinal);

    /// <summary>The places in data of distances to code, by the object: they are zero here.</summary>
    private readonly SortedDictionary<string, List<string>> _distancesToCode = new(StringComparer.Ordinal);

    public BoundMachineCode Run()
    {
        foreach (var source in _objects)
        {
            _problems.AddRange(source.Problems.Select(problem => ($"{source.Module.Name}: {problem}", !source.HasInlineAssembly)));
            foreach (var (function, place) in source.Entries)
            {
                _entries.Add(function, (source, place));
            }
        }

        FindTypes();
        FindAddresses();
        CheckExports();
        foreach (var version in TypedVersions())
        {
            FunctionLifter.Lift(new Context(this, version.Source), version.Source, version.Place, version.Function);
        }

        TranslateWhatHasAnAddress();

        // (after the functions, which show the tables that only jumps go by)
        RelocateData();
        if (_problems.Count > 0)
        {
            throw new LinkException("the program has machine code with what is not supported:\n  " + string.Join("\n  ", _problems.Select(static problem => problem.Text).Distinct()))
            {
                IsOfMachineCode = _problems.TrueForAll(static problem => problem.IsOfObject),
            };
        }

        var definitions = ReplaceFunctions();
        _passed.DropUnread(_objects.SelectMany(static source => source.Module.Functions), FunctionsWithAddresses());
        TellLacking();
        TellDistancesToCode();
        return new BoundMachineCode(
            definitions,
            _declared.Where(pair => pair.Value.Function != definitions[(Function)pair.Key.Resolved!]).ToDictionary(static pair => pair.Key, static pair => pair.Value.Function));
    }

    /// <summary>The versions that C calls. (There are no more of them once the types are found.)</summary>
    private List<Version> TypedVersions() => [.. _versions.Values.SelectMany(static versions => versions).Where(static version => version.Type is not null)];

    // ---- What the program asks for ----

    private static bool HasPrototype(Function function) => function.FunctionType is not { IsVarArg: true, Params: [] };

    /// <summary>The name of machine code that a symbol of another module stands for, or null.</summary>
    private Function? EntryOf(GlobalValue value) => value.Resolved is Function function && _entries.ContainsKey(function) ? function : null;

    private IEnumerable<Module> ModulesOfC => request.Modules.Where(static module => module.MachineCode is null);

    /// <summary>Finds the types with which C declares and calls the functions.</summary>
    private void FindTypes()
    {
        foreach (var module in ModulesOfC)
        {
            var ofItsCalls = new Dictionary<Function, Function>(ReferenceEqualityComparer.Instance);
            foreach (var function in module.Functions)
            {
                if (EntryOf(function) is not { } entry)
                {
                    continue;
                }

                if (SaysItsType(function))
                {
                    _declared.Add(function, VersionOf(entry, function.FunctionType, [.. function.Arguments.Select(static argument => argument.Attributes)]));
                }
                else
                {
                    ofItsCalls.Add(function, entry);
                }
            }

            if (ofItsCalls.Count > 0)
            {
                FindTypesOfCalls(module, ofItsCalls);
            }
        }
    }

    /// <summary>
    /// Whether the type of a declaration is to be believed. One of assembly that is only to have its address is often <c>void
    /// f(void);</c>, and the pointer is of another type: that of a call by the name counts, of which there is mostly none.
    /// </summary>
    private bool SaysItsType(Function declaration) => declaration.FunctionType is { IsVarArg: false } type &&
        (type.Params.Length > 0 || !type.Return.IsVoid || request.Exports.Contains(declaration.Name));

    /// <summary>
    /// Finds the types of functions that C declares without a prototype (<c>int f();</c>), or with any number of arguments,
    /// which are where they are of a function that takes just these. The types are those of the calls. Of more than one,
    /// each has a declaration of its own.
    /// </summary>
    private void FindTypesOfCalls(Module module, Dictionary<Function, Function> entries)
    {
        var calls = module.Functions
            .SelectMany(static function => function.Blocks)
            .SelectMany(static block => block.Instructions)
            .OfType<CallInst>()
            .Where(call => call.Callee is Function callee && entries.ContainsKey(callee))
            .ToList();
        var others = new Dictionary<(Function Function, Version Version), Function>();
        foreach (var call in calls)
        {
            var function = (Function)call.Callee;
            if (call.FunctionType is { IsVarArg: true, Return: var result })
            {
                call.FunctionType = new FunctionType { Return = result, Params = [.. call.Operands.Select(static argument => argument.Type)] };
            }

            var version = VersionOf(entries[function], call.FunctionType, call.ArgumentAttributes);
            if (_declared.TryAdd(function, version) || _declared[function] == version)
            {
                continue;
            }

            if (!others.TryGetValue((function, version), out var other))
            {
                other = new Function { Type = function.Type, Name = function.Name, FunctionType = call.FunctionType, Linkage = function.Linkage, Resolved = function.Resolved };
                others.Add((function, version), other);
                module.Add(other);
                _declared.Add(other, version);
            }

            call.Callee = other;
        }
    }

    /// <summary>
    /// Finds the functions of which C has the address and no type: a declaration that does not say the arguments, and is
    /// not called, or one of a variable.
    /// </summary>
    private void FindAddresses()
    {
        foreach (var module in ModulesOfC)
        {
            foreach (var value in module.Functions.Concat<GlobalValue>(module.Globals))
            {
                if (EntryOf(value) is { } entry && !(value is Function function && _declared.ContainsKey(function)))
                {
                    _addressed.Add(Name(entry).Function);
                }
            }
        }
    }

    private void CheckExports()
    {
        foreach (string name in request.Exports)
        {
            if (_entries.Keys.FirstOrDefault(function => function.Name == name && function.Resolved == function) is not { } entry ||
                (_named.TryGetValue(entry, out var named) && named.Type is not null))
            {
                continue;
            }

            if (_versions.TryGetValue(_entries[entry], out var versions) && versions.Find(static version => version.Type is not null) is { } ofOtherName)
            {
                // (C knows the same place by another name)
                _named[entry] = ofOtherName;
            }
            else
            {
                _problems.Add(($"{entry.Parent.Name}: {name} is to be made known to the host, and no C of the program says what it takes: a declaration that C uses does", false));
            }
        }
    }

    // ---- Versions ----

    /// <summary>The version of a function for a type.</summary>
    private Version VersionOf(Function entry, FunctionType type, ParameterAttributes[] attributes)
    {
        string key = KeyOf(type, attributes);
        var version = _versions.GetValueOrDefault(_entries[entry])?.Find(version => version.Type == key);
        if (version is null)
        {
            // Another type's has the same name, by which nothing else finds it. (Nor does the host find what the object
            // hides: a program that makes all of its functions known has no use for the parts of its inline assembly)
            var (source, place) = _entries[entry];
            bool isFirst = !_versions.TryGetValue((source, place), out var others) || !others.Exists(other => other.Function.Name == entry.Name);
            bool isKnown = isFirst && entry.Visibility != Visibility.Hidden;
            version = Add(source, place, key, Shell(entry.Name!, isKnown ? entry.Linkage : Linkage.Internal, type, attributes, source.IsInlineAssembly(place)));
        }

        _named.TryAdd(entry, version);
        return version;
    }

    /// <summary>A text for a type and what is said of its parameters, as far as that changes something of where they are.</summary>
    private static string KeyOf(FunctionType type, ParameterAttributes[] attributes) =>
        $"{Describe(type)} {string.Concat(attributes.Select(static of => of.IsStructReturn ? 'r' : of.ByValType is not null ? 'v' : of.SignExtend ? 's' : '-'))}";

    private Version Add(MachineCodeObject source, CodePlace place, string? type, Function function)
    {
        var version = new Version(source, place, type, function);
        if (!_versions.TryGetValue((source, place), out var versions))
        {
            _versions.Add((source, place), versions = []);
        }

        versions.Add(version);
        _versionOf.Add(function, version);
        return version;
    }

    /// <summary>A type with all that is in it: two modules may have different structures of one name.</summary>
    private static string Describe(IRType type) => type switch
    {
        StructType structure => $"{{{string.Join(',', structure.Elements.Select(Describe))}}}",
        ArrayType array => $"[{array.Count}x{Describe(array.Element)}]",
        FunctionType function => $"{Describe(function.Return)}({string.Join(',', function.Params.Select(Describe))}{(function.IsVarArg ? ",..." : "")})",
        _ => type.ToString()!,
    };

    private static Function Shell(string name, Linkage linkage, FunctionType type, ParameterAttributes[] attributes, bool isInlineAssembly = false) => new()
    {
        Type = IRTypes.Pointer,
        Name = name,
        FunctionType = type,
        Linkage = linkage,
        IsInlineAssembly = isInlineAssembly,
        Arguments = [.. type.Params.Select((parameter, i) => new Argument { Type = parameter, Index = i, Attributes = i < attributes.Length ? attributes[i] : default })],
    };

    /// <summary>
    /// The function whose address is that of a place in the code: one for a type that C has, if there is one, and else the one
    /// that machine code calls, which C calls as well if it comes to its address (<see cref="MakeCallsOfC"/>).
    /// </summary>
    private Version AddressedVersion(MachineCodeObject source, CodePlace place) =>
        _versions.GetValueOrDefault((source, place))?.Find(static version => version.Type is not null) ?? MachineVersion(source, place);

    /// <summary>The version that a name stands for, whether a type was found for it or not.</summary>
    private Version Name(Function entry)
    {
        if (!_named.TryGetValue(entry, out var version))
        {
            var (source, place) = _entries[entry];
            _named.Add(entry, version = AddressedVersion(source, place));
        }

        return version;
    }

    /// <summary>The value whose address is that of what machine code refers to.</summary>
    private Constant AddressOf(MachineCodeObject source, Reference reference)
    {
        if (reference.IsCode)
        {
            return AddressedVersion(source, reference.Code).Function;
        }

        switch (reference.Value)
        {
            // A name of this object that another one has a definition of which goes before
            case Function function when _entries.TryGetValue(function, out var own):
                return AddressedVersion(own.Source, own.Place).Function;

            case GlobalValue value when EntryOf(value) is { } entry:
                Name(entry);
                break;
        }

        return reference.Value;
    }

    private Function BuiltinOf(Module module, string name, FunctionType type)
    {
        if (!_builtins.TryGetValue((module, name), out var function))
        {
            _builtins.Add((module, name), function = Shell(name, Linkage.External, type, []));
        }

        return function;
    }

    /// <summary>
    /// Puts what was translated in the modules, in place of what stood for it, and takes out the names of others that no
    /// function which is translated uses: a program is not wrong for what is missing to one that it does not need.
    /// </summary>
    /// <returns>What each name stands for, or null.</returns>
    private Dictionary<Function, Function?> ReplaceFunctions()
    {
        foreach (var source in _objects)
        {
            source.Module.Functions.RemoveAll(_entries.ContainsKey);
        }

        // From what is certainly of the program to all that it names. (A function that machine code calls, or has the address
        // of, may have been asked for by something that fell away since.)
        var used = new HashSet<Constant>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<(Module Module, Function Function)>();
        foreach (var version in TypedVersions())
        {
            pending.Enqueue((version.Source.Module, version.Function));
        }

        foreach (var function in _addressed)
        {
            Use(function);
        }

        foreach (var initializer in _objects.SelectMany(static source => source.Module.Globals).Select(static variable => variable.Initializer).OfType<Constant>())
        {
            Use(initializer);
        }

        TakePending();
        if (_pointerCall is not null && used.Contains(_pointerCall))
        {
            // (which functions pointers may be of shows once all that is used is there)
            MakePointerCall(_pointerCall);
            pending.Enqueue((_objects[0].Module, _pointerCall));
            TakePending();
        }

        foreach (var function in MakeCallsOfC())
        {
            pending.Enqueue((_objects[0].Module, function));
        }

        TakePending();

        foreach (var source in _objects)
        {
            source.Module.Functions.RemoveAll(function => function.IsDeclaration && !used.Contains(function));
            source.Module.Globals.RemoveAll(variable => variable.IsDeclaration && !used.Contains(variable));
        }

        foreach (var ((module, _), function) in _builtins)
        {
            if (used.Contains(function))
            {
                module.Add(function);
            }
        }

        return _entries.Keys.ToDictionary(
            static entry => entry,
            entry => _named.TryGetValue(entry, out var version) && (version.Type is not null || used.Contains(version.Function)) ? version.Function : null);

        void TakePending()
        {
            while (pending.TryDequeue(out var next))
            {
                next.Module.Add(next.Function);
                foreach (var instruction in next.Function.Blocks.SelectMany(static block => block.Instructions))
                {
                    foreach (var constant in instruction.Operands.OfType<Constant>())
                    {
                        Use(constant);
                    }

                    if (instruction is CallInst { Callee: Constant callee })
                    {
                        Use(callee);
                    }
                }
            }
        }

        void Use(Constant constant)
        {
            if (!used.Add(constant))
            {
                return;
            }

            switch (constant)
            {
                case ConstantExpr expression:
                    Array.ForEach(expression.Operands, Use);
                    break;
                case ConstantAggregate aggregate:
                    Array.ForEach(aggregate.Elements, Use);
                    break;
                case Function function when _versionOf.TryGetValue(function, out var version) && version.Type is null:
                    Translate(version);
                    pending.Enqueue((version.Source.Module, function));
                    break;
                case Function function when _bridges.Contains(function):
                    pending.Enqueue((_objects[0].Module, function));
                    break;
                case GlobalValue value when EntryOf(value) is { } entry && _named.TryGetValue(entry, out var named):
                    Use(named.Function);
                    break;
            }
        }
    }

    /// <summary>
    /// Translates the functions that nothing calls by their names. This has to be before their addresses are put into the data,
    /// since only a function says which of the addresses there are places where it goes by a table, and no functions.
    /// </summary>
    private void TranslateWhatHasAnAddress()
    {
        var seen = new HashSet<Constant>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<Constant>([.. TypedVersions().Select(static version => version.Function), .. _addressed]);
        foreach (var source in _objects)
        {
            foreach (var (_, section, start, end) in source.RelocatedData())
            {
                foreach (var relocation in section.Relocations)
                {
                    if (relocation.Offset >= (ulong)start && relocation.Offset < (ulong)end && relocation.Type != ElfRelocationType.NONE &&
                        source.ReferenceOf(relocation) is { IsCode: true, Code: var place } && source.IsFunction(place))
                    {
                        pending.Enqueue(AddressedVersion(source, place).Function);
                    }
                }
            }
        }

        while (pending.TryDequeue(out var next))
        {
            if (!seen.Add(next))
            {
                continue;
            }

            switch (next)
            {
                case ConstantExpr expression:
                    Array.ForEach(expression.Operands, pending.Enqueue);
                    break;

                case Function function when _versionOf.TryGetValue(function, out var version):
                    if (version.Type is null)
                    {
                        Translate(version);
                    }

                    foreach (var instruction in function.Blocks.SelectMany(static block => block.Instructions))
                    {
                        foreach (var constant in instruction.Operands.OfType<Constant>())
                        {
                            pending.Enqueue(constant);
                        }

                        if (instruction is CallInst { Callee: Constant callee })
                        {
                            pending.Enqueue(callee);
                        }
                    }

                    break;

                case GlobalValue value when EntryOf(value) is { } entry && _named.TryGetValue(entry, out var named):
                    pending.Enqueue(named.Function);
                    break;
            }
        }
    }

    // ---- Data ----

    /// <summary>
    /// Makes the initial values of the variables that have relocations: the bytes of the object with constants between them
    /// where something is to be put.
    /// </summary>
    private void RelocateData()
    {
        foreach (var source in _objects)
        {
            foreach (var (variable, section, start, end) in source.RelocatedData())
            {
                var elements = new List<Constant>();
                int written = start;
                foreach (var relocation in section.Relocations
                    .Where(relocation => relocation.Type != ElfRelocationType.NONE && relocation.Offset >= (ulong)start && relocation.Offset < (ulong)end)
                    .OrderBy(static relocation => relocation.Offset))
                {
                    int at = (int)relocation.Offset;
                    string? problem = null;
                    var value = Relocated(source, section, relocation, IRTypes.Place(variable, at - start), ref problem);
                    if (value is not null && (at < written || at + value.Type.Size > end))
                    {
                        problem = at < written ? "two relocations that write to one place" : "a relocation that writes after the end of the section";
                    }

                    if (problem is not null || value is null)
                    {
                        _problems.Add(($"{source.Module.Name}: {problem} (at {section.Name}+0x{at:x})", !source.HasInlineAssembly));
                        continue;
                    }

                    AddBytes(written, at);
                    elements.Add(value);
                    written = at + (int)value.Type.Size;
                }

                AddBytes(written, end);
                variable.Initializer = new ConstantAggregate { Type = IRTypes.Packed([.. elements.Select(static element => element.Type)]), Elements = [.. elements] };

                void AddBytes(int from, int to)
                {
                    if (to > from)
                    {
                        elements.Add(new ConstantBytes { Type = IRTypes.Bytes(to - from), Data = section.Data[from..to].ToArray() });
                    }
                }
            }
        }
    }

    /// <summary>What a relocation puts into data, or null for what is not supported.</summary>
    private Constant? Relocated(MachineCodeObject source, ElfSection section, ElfRelocation relocation, Constant place, ref string? problem)
    {
        (int bits, bool isDistance) = relocation.Type switch
        {
            ElfRelocationType.ABS64 => (64, false),
            ElfRelocationType.ABS32 => (32, false),
            ElfRelocationType.ABS16 => (16, false),
            ElfRelocationType.PREL64 => (64, true),
            ElfRelocationType.PREL32 => (32, true),
            ElfRelocationType.PREL16 => (16, true),
            _ => (0, false),
        };
        if (bits == 0)
        {
            problem = $"a relocation of a kind that is not supported in data ({FunctionLifter.NameOf(relocation.Type)})";
            return null;
        }

        if (source.ReferenceOf(relocation) is not { } reference)
        {
            problem = "the address of something in machine code that is no part of the program (a section for a debugger or for unwinding)";
            return null;
        }

        var type = IRTypes.OfBits(bits);
        bool isOfTable = _tables.TryGetValue((section, (long)relocation.Offset), out bool isOfCall);
        if (reference.IsCode && (isDistance || (isOfTable && !isOfCall)))
        {
            // Code has no place in memory from which a distance could be. The elements of a table of jumps are read from the
            // object. (An address in one would be that of a function, which nobody calls. That of one that is called is what
            // it is: others may have the address from there as well)
            if (!isOfTable)
            {
                NoteDistanceToCode(source, $"{section.Name}+0x{relocation.Offset:x}");
            }

            return IRTypes.Constant(type, 0);
        }

        if (isDistance && reference.Value is GlobalValue { Resolved: { } resolved } && IsFunction(resolved))
        {
            problem = $"the distance to the function {resolved.Name}, which has no place in memory";
            return null;
        }

        if (reference.IsCode && _bases.Remove((source, reference.Code)) && MachineVersion(source, reference.Code) is var version && !_summaries.ContainsKey(version))
        {
            // (a jump goes by the distances from this place, but whoever has its address from here may go to it as well)
            version.Function.Blocks.Clear();
        }

        var address = IRTypes.Place(AddressOf(source, reference), reference.Offset);
        if (bits == 64 && !isDistance)
        {
            return address;
        }

        Constant number = IRTypes.Number(address);
        if (isDistance)
        {
            number = new ConstantExpr { Type = IRTypes.I64, Op = Opcode.Sub, Operands = [number, IRTypes.Number(place)] };
        }

        return bits == 64 ? number : new ConstantExpr { Type = type, Op = Opcode.Trunc, Operands = [number] };
    }

    private void NoteDistanceToCode(MachineCodeObject source, string place)
    {
        if (!_distancesToCode.TryGetValue(source.Module.Name, out var places))
        {
            _distancesToCode.Add(source.Module.Name, places = []);
        }

        places.Add(place);
    }

    private static bool IsFunction(GlobalValue value) => EndOfAliases(value) is Function;

    /// <summary>What a value is another name of, if it is one.</summary>
    private static GlobalValue EndOfAliases(GlobalValue value)
    {
        for (int depth = 0; value is GlobalAlias { Aliasee: GlobalValue { Resolved: { } next } } && depth < 16; depth++)
        {
            value = next;
        }

        return value;
    }

    // ---- What there is to tell ----

    private void TellLacking()
    {
        foreach (var (requirement, functions) in _lacking)
        {
            request.Logger.LogWarning(
                "{Count} function(s) in machine code need {Requirement}, which a program does not find here. One that asks for it first, as most do, calls other functions instead; one that does not ask ends at such an instruction ({Functions}{More})",
                functions.Count, requirement, string.Join(", ", functions.Take(FunctionsNamed)), functions.Count > FunctionsNamed ? ", ..." : "");
        }
    }

    private void TellDistancesToCode()
    {
        foreach (var (name, places) in _distancesToCode)
        {
            request.Logger.LogWarning(
                "{Object}: {Count} distance(s) in its data are to code, which has no place in memory: the program finds zero there ({Places}{More})",
                name, places.Count, string.Join(", ", places.Take(FunctionsNamed)), places.Count > FunctionsNamed ? ", ..." : "");
        }
    }
}
