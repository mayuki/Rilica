using Rilica.IR;

namespace Rilica.Wasm;

/// <summary>
/// Reads a relocatable WebAssembly object into a module of the IR, so that what a program has that is no bitcode
/// (the few files of assembly of a kernel port, a member of a library that was compiled to an object) is linked and
/// compiled like the rest of it.
/// </summary>
/// <remarks>
/// <para>
/// Data (an <c>.incbin</c>, a table) becomes variables, and a function's code is translated to the IR where it is
/// of the instructions that clang's back end writes of C: those of WebAssembly 1.0, the sign extensions, the
/// conversions that do not trap and the copying and filling of memory. A function with anything else (vectors,
/// threads, exceptions, references) is read as a function of one instruction that is not supported, which the
/// compiler tells of when the function is in the program: a member of an archive that no one needs is none of a
/// link's concern.
/// </para>
/// <para>
/// The object's memory says how wide its addresses are: 64 bits (wasm64), or 32.
/// </para>
/// <para>
/// A global of the WebAssembly module (<c>__stack_pointer</c>, <c>current</c>) is read and written by calls of
/// <c>rilica.global.get.NAME</c> and <c>rilica.global.set.NAME</c>, which the compiler knows as its register globals.
/// </para>
/// </remarks>
public static partial class WasmObjectReader
{
    public const string GlobalGetPrefix = "rilica.global.get.", GlobalSetPrefix = "rilica.global.set.";

    public static bool IsWasm(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[0] == 0 && data[1] == (byte)'a' && data[2] == (byte)'s' && data[3] == (byte)'m';

    public static Module Read(ReadOnlySpan<byte> data, string name)
    {
        try
        {
            return new Translation(name).Run(data);
        }
        catch (WasmObjectException e)
        {
            throw new WasmObjectException($"{name}: {e.Message}");
        }
    }

    private const uint FlagWeak = 1, FlagLocal = 2, FlagUndefined = 0x10, FlagExplicitName = 0x40;
    private const byte KindFunction = 0, KindData = 1, KindGlobal = 2;

    private sealed class Symbol
    {
        public byte Kind;
        public uint Flags;
        public string Name = "";
        public int Index;
        public int Segment;
        public long Offset;

        public bool IsDefined => (Flags & FlagUndefined) == 0;

        public Linkage Linkage =>
            (Flags & FlagLocal) != 0 ? Linkage.Internal
            : (Flags & FlagWeak) != 0 ? (IsDefined ? Linkage.WeakAny : Linkage.ExternalWeak)
            : Linkage.External;
    }

    private readonly record struct Relocation(byte Type, int SymbolIndex, long Addend);

    private sealed record FunctionShape(byte[] Parameters, byte[] Results);

    private sealed record Segment(string Name, int Align, int DataOffset, int Length);

    private sealed partial class Translation(string name)
    {
        private readonly List<FunctionShape> _types = [];
        private readonly List<(string Module, string Name, int Type)> _importedFunctions = [];
        private readonly List<(string Module, string Name, byte Type)> _importedGlobals = [];
        private readonly List<int> _definedFunctions = [];
        private readonly List<byte> _definedGlobals = [];
        private readonly List<(int Start, int End)> _bodies = [];
        private readonly List<Segment> _segments = [];
        private readonly List<(string Name, int Align)> _segmentInfo = [];
        private readonly List<Symbol> _symbols = [];
        private readonly List<(uint Priority, int Symbol)> _constructors = [];
        private readonly Dictionary<int, Relocation> _codeRelocations = [];
        private readonly Dictionary<int, Relocation> _dataRelocations = [];
        private int _codeSection = -1, _dataSection = -1, _codeStart, _dataStart;

        private bool _memory64 = true;
        private WasmTypes _typesOf = null!;
        private Module _module = null!;
        private readonly Dictionary<int, GlobalValue> _symbolValues = [];
        private readonly Dictionary<int, Function> _functions = [];
        private readonly Dictionary<string, Function> _accessors = new(StringComparer.Ordinal);

        public Module Run(ReadOnlySpan<byte> data)
        {
            ReadSections(data);
            _typesOf = new WasmTypes(_memory64 ? 64 : 32);
            _module = new Module
            {
                Name = name,
                TargetTriple = _memory64 ? "wasm64-unknown-unknown" : "wasm32-unknown-unknown",
                PointerType = _typesOf.Pointer,
            };
            DeclareSymbols(data);
            for (int i = 0; i < _bodies.Count; i++)
            {
                int index = _importedFunctions.Count + i;
                if (_functions.TryGetValue(index, out var function))
                {
                    try
                    {
                        TranslateBody(data, function, _bodies[i]);
                    }
                    catch (UntranslatedException e)
                    {
                        // Told when the function is compiled, with everything else that is not
                        function.Blocks.Clear();
                        var block = function.AddBlock(new BasicBlock { Type = _typesOf.Label });
                        foreach (var instruction in (Instruction[])
                            [
                                new UnsupportedInst { Type = _typesOf.Void, Op = Opcode.Unreachable, Description = e.Message },
                                new Instruction { Type = _typesOf.Void, Op = Opcode.Unreachable },
                            ])
                        {
                            instruction.Parent = block;
                            block.Instructions.Add(instruction);
                        }
                    }
                }
            }

            return _module;
        }

        // ---- Reading ----

        private void ReadSections(ReadOnlySpan<byte> data)
        {
            var reader = new WasmReader(data, 8);
            for (int ordinal = 0; !reader.AtEnd; ordinal++)
            {
                byte id = reader.ReadByte();
                int size = reader.ReadIndex();
                int start = reader.Position;
                var section = new WasmReader(data[..(start + size)], start);
                switch (id)
                {
                    case 1:
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            if (section.ReadByte() != 0x60)
                            {
                                throw new WasmObjectException("a type that is no function type");
                            }

                            byte[] parameters = section.ReadBytes(section.ReadIndex()).ToArray();
                            byte[] results = section.ReadBytes(section.ReadIndex()).ToArray();
                            _types.Add(new FunctionShape(parameters, results));
                        }

                        break;

                    case 2:
                        ReadImports(ref section);
                        break;

                    case 3:
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            _definedFunctions.Add(section.ReadIndex());
                        }

                        break;

                    case 6:
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            _definedGlobals.Add(section.ReadByte());
                            section.ReadByte();
                            SkipExpression(ref section);
                        }

                        break;

                    case 10:
                        _codeSection = ordinal;
                        _codeStart = start;
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            int length = section.ReadIndex();
                            _bodies.Add((section.Position, section.Position + length));
                            section.Skip(length);
                        }

                        break;

                    case 11:
                        _dataSection = ordinal;
                        _dataStart = start;
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            ulong flags = section.ReadUnsigned();
                            if (flags == 2)
                            {
                                section.ReadIndex();
                            }

                            if (flags != 1)
                            {
                                SkipExpression(ref section);
                            }

                            int length = section.ReadIndex();
                            _segments.Add(new Segment("", 1, section.Position, length));
                            section.Skip(length);
                        }

                        break;

                    case 0:
                        ReadCustom(ref section);
                        break;
                }

                reader.Position = start + size;
            }

            for (int i = 0; i < _segments.Count && i < _segmentInfo.Count; i++)
            {
                _segments[i] = _segments[i] with { Name = _segmentInfo[i].Name, Align = _segmentInfo[i].Align };
            }
        }

        private void ReadImports(ref WasmReader section)
        {
            for (int count = section.ReadIndex(); count > 0; count--)
            {
                string module = section.ReadName();
                string field = section.ReadName();
                switch (section.ReadByte())
                {
                    case 0:
                        _importedFunctions.Add((module, field, section.ReadIndex()));
                        break;
                    case 1:
                        section.ReadByte();
                        SkipLimits(ref section);
                        break;
                    case 2:
                        // The memory an object imports is the program's: its flags say whether addresses are of 64 bits
                        _memory64 = (SkipLimits(ref section) & 4) != 0;
                        break;
                    case 3:
                        _importedGlobals.Add((module, field, section.ReadByte()));
                        section.ReadByte();
                        break;
                    default:
                        throw new WasmObjectException($"an import of a kind that is not supported ({module}.{field})");
                }
            }
        }

        /// <summary>Skips the limits of a memory or a table, and returns their flags.</summary>
        private static ulong SkipLimits(ref WasmReader section)
        {
            ulong flags = section.ReadUnsigned();
            section.ReadUnsigned();
            if ((flags & 1) != 0)
            {
                section.ReadUnsigned();
            }

            return flags;
        }

        /// <summary>Skips a constant expression: one constant, then <c>end</c>.</summary>
        private static void SkipExpression(ref WasmReader section)
        {
            byte opcode = section.ReadByte();
            switch (opcode)
            {
                case 0x41 or 0x42:
                    section.ReadSigned();
                    break;
                case 0x23:
                    section.ReadUnsigned();
                    break;
                case 0x43:
                    section.Skip(4);
                    break;
                case 0x44:
                    section.Skip(8);
                    break;
                case 0x0B:
                    return;
                default:
                    throw new WasmObjectException($"a constant expression with the instruction 0x{opcode:x2}");
            }

            if (section.ReadByte() != 0x0B)
            {
                throw new WasmObjectException("a constant expression of more than one instruction");
            }
        }

        private void ReadCustom(ref WasmReader section)
        {
            string name = section.ReadName();
            if (name == "linking")
            {
                section.ReadUnsigned();
                while (!section.AtEnd)
                {
                    byte type = section.ReadByte();
                    int size = section.ReadIndex();
                    int end = section.Position + size;
                    if (type == 5)
                    {
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            string segment = section.ReadName();
                            int align = 1 << section.ReadIndex();
                            section.ReadUnsigned();
                            _segmentInfo.Add((segment, align));
                        }
                    }
                    else if (type == 6)
                    {
                        // The functions to run before anything else, each with its priority
                        for (int count = section.ReadIndex(); count > 0; count--)
                        {
                            uint priority = (uint)section.ReadUnsigned();
                            _constructors.Add((priority, section.ReadIndex()));
                        }
                    }
                    else if (type == 8)
                    {
                        ReadSymbols(ref section);
                    }

                    section.Position = end;
                }
            }
            else if (name.StartsWith("reloc.", StringComparison.Ordinal))
            {
                int target = section.ReadIndex();
                var relocations = target == _codeSection ? _codeRelocations : target == _dataSection ? _dataRelocations : null;
                for (int count = section.ReadIndex(); count > 0; count--)
                {
                    byte type = section.ReadByte();
                    int offset = section.ReadIndex();
                    int symbol = section.ReadIndex();

                    // The relocations of addresses and of offsets into sections have an addend
                    long addend = type is 3 or 4 or 5 or 8 or 9 or 11 or 14 or 15 or 16 or 17 or 21 or 22 or 23 or 25 ? section.ReadSigned() : 0;
                    relocations?.Add(offset, new Relocation(type, symbol, addend));
                }
            }
        }

        private void ReadSymbols(ref WasmReader section)
        {
            for (int count = section.ReadIndex(); count > 0; count--)
            {
                var symbol = new Symbol { Kind = section.ReadByte(), Flags = (uint)section.ReadUnsigned() };
                switch (symbol.Kind)
                {
                    case KindData:
                        symbol.Name = section.ReadName();
                        if (symbol.IsDefined)
                        {
                            symbol.Segment = section.ReadIndex();
                            symbol.Offset = (long)section.ReadUnsigned();
                            section.ReadUnsigned();
                        }

                        break;

                    case 3:
                        section.ReadIndex();
                        break;

                    default:
                        symbol.Index = section.ReadIndex();
                        if (symbol.IsDefined || (symbol.Flags & FlagExplicitName) != 0)
                        {
                            symbol.Name = section.ReadName();
                        }
                        else if (symbol.Kind == KindFunction)
                        {
                            symbol.Name = _importedFunctions[symbol.Index].Name;
                        }
                        else if (symbol.Kind == KindGlobal)
                        {
                            symbol.Name = _importedGlobals[symbol.Index].Name;
                        }

                        break;
                }

                _symbols.Add(symbol);
            }
        }

        // ---- Symbols ----

        private FunctionType TypeOfFunction(int index) =>
            TypeOfShape(index < _importedFunctions.Count ? _importedFunctions[index].Type : _definedFunctions[index - _importedFunctions.Count]);

        /// <summary>The type of a function from its number among the object's types, as a call through the table names it.</summary>
        private FunctionType TypeOfShape(int type)
        {
            if (type < 0 || type >= _types.Count)
            {
                throw new WasmObjectException($"the type {type}, where the object has {_types.Count}");
            }

            var shape = _types[type];
            if (shape.Results.Length > 1)
            {
                throw new WasmObjectException("a function with more than one result is not supported");
            }

            return new FunctionType
            {
                Return = shape.Results.Length == 0 ? _typesOf.Void : _typesOf.Of(shape.Results[0]),
                Params = [.. shape.Parameters.Select(_typesOf.Of)],
            };
        }

        private void DeclareSymbols(ReadOnlySpan<byte> data)
        {
            // Functions
            for (int i = 0; i < _symbols.Count; i++)
            {
                var symbol = _symbols[i];
                if (symbol.Kind != KindFunction)
                {
                    continue;
                }

                if (_functions.TryGetValue(symbol.Index, out var existing))
                {
                    // A second name of a function
                    var alias = new GlobalAlias { Type = _typesOf.Pointer, Name = symbol.Name, Linkage = symbol.Linkage, Aliasee = existing };
                    _module.Add(alias);
                    _symbolValues[i] = alias;
                    continue;
                }

                var type = TypeOfFunction(symbol.Index);
                var function = new Function { Type = _typesOf.Pointer, Name = symbol.Name, FunctionType = type, Linkage = symbol.Linkage, TakesItsFrame = true };
                function.Arguments = [.. type.Params.Select((p, n) => new Argument { Type = p, Index = n })];
                if (!symbol.IsDefined)
                {
                    var (module, field, _) = _importedFunctions[symbol.Index];
                    if (module != "env")
                    {
                        function.Attributes["wasm-import-module"] = module;
                        function.Attributes["wasm-import-name"] = field;
                    }
                }

                _module.Add(function);
                _functions[symbol.Index] = function;
                _symbolValues[i] = function;
            }

            // Data: a segment is one variable, and a symbol in it is the variable or a name of a place in it
            var segmentVariables = new GlobalVariable?[_segments.Count];
            for (int s = 0; s < _segments.Count; s++)
            {
                var segment = _segments[s];
                var inside = _symbols.Where(symbol => symbol.Kind == KindData && symbol.IsDefined && symbol.Segment == s).ToList();
                if (segment.Length == 0 && inside.Count == 0)
                {
                    continue;
                }

                // The content comes last: it may name a symbol of a segment that follows
                var whole = inside.Count == 1 && inside[0].Offset == 0 ? inside[0] : null;
                var variable = new GlobalVariable
                {
                    Type = _typesOf.Pointer,
                    Name = whole?.Name ?? $"{segment.Name}.{s}",
                    ValueType = _typesOf.Bytes(segment.Length),
                    Linkage = whole?.Linkage ?? Linkage.Private,
                    Align = segment.Align,
                    Section = segment.Name.Length > 0 ? segment.Name : null,
                };
                _module.Add(variable);
                segmentVariables[s] = variable;
            }

            for (int i = 0; i < _symbols.Count; i++)
            {
                var symbol = _symbols[i];
                if (symbol.Kind != KindData)
                {
                    continue;
                }

                if (!symbol.IsDefined)
                {
                    var declaration = new GlobalVariable { Type = _typesOf.Pointer, Name = symbol.Name, ValueType = _typesOf.I8, Linkage = symbol.Linkage };
                    _module.Add(declaration);
                    _symbolValues[i] = declaration;
                    continue;
                }

                var variable = segmentVariables[symbol.Segment]!;
                if (variable.Name == symbol.Name && symbol.Offset == 0)
                {
                    _symbolValues[i] = variable;
                    continue;
                }

                Constant place = symbol.Offset == 0
                    ? variable
                    : new ConstantExpr
                    {
                        Type = _typesOf.Pointer,
                        Op = Opcode.GetElementPtr,
                        SourceElementType = _typesOf.I8,
                        Operands = [variable, _typesOf.Int64(symbol.Offset)],
                    };
                var alias = new GlobalAlias { Type = _typesOf.Pointer, Name = symbol.Name, Linkage = symbol.Linkage, Aliasee = place };
                _module.Add(alias);
                _symbolValues[i] = alias;
            }

            for (int s = 0; s < _segments.Count; s++)
            {
                if (segmentVariables[s] is { } variable)
                {
                    variable.Initializer = SegmentInitializer(data, _segments[s]);
                }
            }

            DeclareConstructors();
        }

        /// <summary>
        /// The object's list of constructors (C's <c>constructor</c> attribute, the initializers of C++'s static
        /// objects) as the variable that bitcode has them in, <c>llvm.global_ctors</c>, which the linker reads.
        /// </summary>
        private void DeclareConstructors()
        {
            if (_constructors.Count == 0)
            {
                return;
            }

            var entryType = _typesOf.Packed([_typesOf.I32, _typesOf.Pointer]);
            var entries = new Constant[_constructors.Count];
            for (int i = 0; i < entries.Length; i++)
            {
                var (priority, index) = _constructors[i];
                if (index >= _symbols.Count || _symbols[index].Kind != KindFunction || !_functions.TryGetValue(_symbols[index].Index, out var function))
                {
                    throw new WasmObjectException($"a constructor that is symbol {index}, which is no function");
                }

                entries[i] = new ConstantAggregate { Type = entryType, Elements = [new ConstantInt { Type = _typesOf.I32, Value = priority }, function] };
            }

            long size = entryType.Size * entries.Length;
            var listType = new ArrayType { Element = entryType, Count = entries.Length, Size = size, StoreSize = size, Align = 1 };
            _module.Add(new GlobalVariable
            {
                Type = _typesOf.Pointer,
                Name = "llvm.global_ctors",
                ValueType = listType,
                Linkage = Linkage.Appending,
                Initializer = new ConstantAggregate { Type = listType, Elements = entries },
            });
        }

        /// <summary>The content of a segment: its bytes, with an address where a relocation asks for one.</summary>
        private Constant SegmentInitializer(ReadOnlySpan<byte> data, Segment segment)
        {
            int start = segment.DataOffset - _dataStart;
            var relocations = _dataRelocations.Where(r => r.Key >= start && r.Key < start + segment.Length).OrderBy(static r => r.Key).ToList();
            var bytes = data.Slice(segment.DataOffset, segment.Length);
            if (relocations.Count == 0)
            {
                return new ConstantBytes { Type = _typesOf.Bytes(segment.Length), Data = bytes.ToArray() };
            }

            var elements = new List<Constant>();
            int position = 0;
            foreach (var (offset, relocation) in relocations)
            {
                int at = offset - start;
                if (at > position)
                {
                    elements.Add(new ConstantBytes { Type = _typesOf.Bytes(at - position), Data = bytes[position..at].ToArray() });
                }

                bool wide = relocation.Type is 16 or 19 or 22;
                if (!wide && relocation.Type is not (5 or 2 or 8))
                {
                    throw new WasmObjectException($"a relocation of type {relocation.Type} in data is not supported");
                }

                elements.Add(RelocatedConstant(relocation, wide ? _typesOf.I64 : _typesOf.I32));
                position = at + (wide ? 8 : 4);
            }

            if (position < segment.Length)
            {
                elements.Add(new ConstantBytes { Type = _typesOf.Bytes(segment.Length - position), Data = bytes[position..].ToArray() });
            }

            return new ConstantAggregate { Type = _typesOf.Packed([.. elements.Select(static e => e.Type)]), Elements = [.. elements] };
        }

        /// <summary>The value a relocation stands for: the address of its symbol and its addend, as an integer.</summary>
        private Constant RelocatedConstant(Relocation relocation, IntType type)
        {
            if (!_symbolValues.TryGetValue(relocation.SymbolIndex, out var symbol))
            {
                throw new WasmObjectException($"a relocation against symbol {relocation.SymbolIndex}, which is neither a function nor data");
            }

            Constant value = new ConstantExpr { Type = type, Op = Opcode.PtrToInt, Operands = [symbol] };
            if (relocation.Addend != 0)
            {
                value = new ConstantExpr
                {
                    Type = type,
                    Op = Opcode.Add,
                    Operands = [value, new ConstantInt { Type = type, Value = (UInt128)(ulong)relocation.Addend & (type.Bits == 64 ? ulong.MaxValue : uint.MaxValue) }],
                };
            }

            return value;
        }

        // ---- Code ----

        private Function GlobalAccessor(int global, Relocation? relocation, bool isSet)
        {
            string globalName;
            byte valueType;
            if (relocation is { } r)
            {
                var symbol = _symbols[r.SymbolIndex];
                globalName = symbol.Name;
                global = symbol.Index;
            }
            else
            {
                globalName = global < _importedGlobals.Count ? _importedGlobals[global].Name : $"global{global}";
            }

            valueType = global < _importedGlobals.Count ? _importedGlobals[global].Type : _definedGlobals[global - _importedGlobals.Count];
            string accessor = (isSet ? GlobalSetPrefix : GlobalGetPrefix) + globalName;
            if (!_accessors.TryGetValue(accessor, out var function))
            {
                var type = _typesOf.Of(valueType);
                var functionType = isSet
                    ? new FunctionType { Return = _typesOf.Void, Params = [type] }
                    : new FunctionType { Return = type, Params = [] };
                function = new Function { Type = _typesOf.Pointer, Name = accessor, FunctionType = functionType, Linkage = Linkage.External };
                function.Arguments = [.. functionType.Params.Select((p, n) => new Argument { Type = p, Index = n })];
                _module.Add(function);
                _accessors[accessor] = function;
            }

            return function;
        }

        /// <summary>A function's code has an instruction that is not translated; the message names it.</summary>
        private sealed class UntranslatedException(string message) : Exception(message);
    }

    /// <summary>The types of a module read from an object, laid out as wasm64 or wasm32 has them.</summary>
    private sealed class WasmTypes(int pointerBits)
    {
        public VoidType Void { get; } = new();
        public LabelType Label { get; } = new();
        public IntType I1 { get; } = new() { Bits = 1, Size = 1, StoreSize = 1, Align = 1 };
        public IntType I8 { get; } = new() { Bits = 8, Size = 1, StoreSize = 1, Align = 1 };
        public IntType I16 { get; } = new() { Bits = 16, Size = 2, StoreSize = 2, Align = 2 };
        public IntType I32 { get; } = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
        public IntType I64 { get; } = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };
        public FloatType F32 { get; } = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
        public FloatType F64 { get; } = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };
        public PointerType Pointer { get; } = new() { Bits = pointerBits, Size = pointerBits / 8, StoreSize = pointerBits / 8, Align = pointerBits / 8 };

        /// <summary>The integer an address is in the object's code.</summary>
        public IntType Address => pointerBits == 64 ? I64 : I32;

        public ulong AddressMask => pointerBits == 64 ? ulong.MaxValue : uint.MaxValue;

        public IRType Of(byte valueType) => valueType switch
        {
            0x7F => I32,
            0x7E => I64,
            0x7D => F32,
            0x7C => F64,
            _ => throw new WasmObjectException($"a value of type 0x{valueType:x2} is not supported"),
        };

        public ConstantInt Int64(long value) => new() { Type = I64, Value = (ulong)value };

        public ArrayType Bytes(int length) => new() { Element = I8, Count = length, Size = length, StoreSize = length, Align = 1 };

        public StructType Packed(IRType[] elements)
        {
            var offsets = new long[elements.Length];
            long offset = 0;
            for (int i = 0; i < elements.Length; i++)
            {
                offsets[i] = offset;
                offset += elements[i].Size;
            }

            return new StructType { Elements = elements, Offsets = offsets, IsPacked = true, Size = offset, StoreSize = offset, Align = 1 };
        }
    }
}
