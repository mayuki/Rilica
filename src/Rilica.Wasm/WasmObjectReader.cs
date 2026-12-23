using Rilica.IR;

namespace Rilica.Wasm;

/// <summary>
/// Reads a relocatable WebAssembly object, as clang's assembler makes one of a file of assembly, into a module of
/// the IR, so that the few routines and blobs of data a program has in assembly are linked and compiled like the
/// rest of it.
/// </summary>
/// <remarks>
/// <para>
/// This is no compiler of WebAssembly. It takes what hand-written assembly of a kernel port is: data (an
/// <c>.incbin</c>, a table), and routines of straight-line code that set the stack pointer or another global and
/// call on. A routine with control flow, or an instruction outside the small set below, is read as a function of
/// one instruction that is not supported, which the compiler tells of when the function is in the program: a member
/// of an archive that no one needs (wasi-libc's <c>atexit.o</c> among its bitcode) is none of a link's concern.
/// </para>
/// <para>
/// The object's memory says how wide its addresses are: 64 bits (wasm64), or 32.
/// </para>
/// <para>
/// A global of the WebAssembly module (<c>__stack_pointer</c>, <c>current</c>) is read and written by calls of
/// <c>rilica.global.get.NAME</c> and <c>rilica.global.set.NAME</c>, which the compiler knows as its register globals.
/// </para>
/// </remarks>
public static class WasmObjectReader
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

    private sealed class Translation(string name)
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

        private FunctionType TypeOfFunction(int index)
        {
            int type = index < _importedFunctions.Count ? _importedFunctions[index].Type : _definedFunctions[index - _importedFunctions.Count];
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
                var function = new Function { Type = _typesOf.Pointer, Name = symbol.Name, FunctionType = type, Linkage = symbol.Linkage };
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

        private void TranslateBody(ReadOnlySpan<byte> data, Function function, (int Start, int End) body)
        {
            var reader = new WasmReader(data[..body.End], body.Start);
            var block = function.AddBlock(new BasicBlock { Type = _typesOf.Label });
            var stack = new List<Value>();
            var locals = new List<Value>(function.Arguments);
            for (int groups = reader.ReadIndex(); groups > 0; groups--)
            {
                int count = reader.ReadIndex();
                var type = _typesOf.Of(reader.ReadByte());
                for (int i = 0; i < count; i++)
                {
                    locals.Add(type is IntType integer ? new ConstantInt { Type = integer, Value = 0 } : new ConstantZero { Type = type });
                }
            }

            Value Pop() => stack.Count > 0 ? Take(stack) : throw new WasmObjectException($"function '{function.Name}': the stack is empty where a value is used");

            T Append<T>(T instruction)
                where T : Instruction
            {
                instruction.Parent = block;
                block.Instructions.Add(instruction);
                return instruction;
            }

            Relocation? RelocationHere(ref WasmReader r) =>
                _codeRelocations.TryGetValue(r.Position - _codeStart, out var relocation) ? relocation : null;

            void Return()
            {
                var result = function.FunctionType.Return.IsVoid ? null : Pop();
                Append(new Instruction { Type = _typesOf.Void, Op = Opcode.Ret, Operands = result is null ? [] : [result] });
            }

            Value Address(ref WasmReader r)
            {
                // The alignment, then the offset, which a relocation may make the address of a symbol
                r.ReadUnsigned();
                var relocation = RelocationHere(ref r);
                long offset = (long)r.ReadUnsigned();
                Value address = Pop();
                Value? displacement = relocation is { } known
                    ? RelocatedConstant(known, _typesOf.Address)
                    : offset != 0 ? new ConstantInt { Type = _typesOf.Address, Value = (ulong)offset & _typesOf.AddressMask } : null;
                return displacement is null
                    ? address
                    : Append(new Instruction { Type = _typesOf.Address, Op = Opcode.Add, Operands = [address, displacement] });
            }

            while (true)
            {
                if (reader.AtEnd)
                {
                    throw new WasmObjectException($"function '{function.Name}' does not end");
                }

                byte opcode = reader.ReadByte();
                switch (opcode)
                {
                    case 0x00:
                        Append(new Instruction { Type = _typesOf.Void, Op = Opcode.Unreachable });
                        return;

                    case 0x01:
                        break;

                    case 0x0B or 0x0F:
                        Return();
                        return;

                    case 0x10:
                    {
                        var relocation = RelocationHere(ref reader);
                        int index = reader.ReadIndex();
                        Value callee = relocation is { } known ? _symbolValues[known.SymbolIndex] : _functions[index];
                        var type = callee is Function target ? target.FunctionType : TypeOfFunction(_symbols[relocation!.Value.SymbolIndex].Index);
                        var arguments = new Value[type.Params.Length];
                        for (int i = arguments.Length - 1; i >= 0; i--)
                        {
                            arguments[i] = Pop();
                        }

                        var call = Append(new CallInst
                        {
                            Type = type.Return,
                            Op = Opcode.Call,
                            Callee = callee,
                            FunctionType = type,
                            Operands = arguments,
                            ArgumentAttributes = new ParameterAttributes[arguments.Length],
                        });
                        if (!type.Return.IsVoid)
                        {
                            stack.Add(call);
                        }

                        break;
                    }

                    case 0x1A:
                        Pop();
                        break;

                    case 0x20:
                        stack.Add(locals[reader.ReadIndex()]);
                        break;
                    case 0x21:
                        locals[reader.ReadIndex()] = Pop();
                        break;
                    case 0x22:
                        locals[reader.ReadIndex()] = stack[^1];
                        break;

                    case 0x23 or 0x24:
                    {
                        var relocation = RelocationHere(ref reader);
                        int index = reader.ReadIndex();
                        var accessor = GlobalAccessor(index, relocation, isSet: opcode == 0x24);
                        Value[] arguments = opcode == 0x24 ? [Pop()] : [];
                        var call = Append(new CallInst
                        {
                            Type = accessor.FunctionType.Return,
                            Op = Opcode.Call,
                            Callee = accessor,
                            FunctionType = accessor.FunctionType,
                            Operands = arguments,
                            ArgumentAttributes = new ParameterAttributes[arguments.Length],
                        });
                        if (opcode == 0x23)
                        {
                            stack.Add(call);
                        }

                        break;
                    }

                    // i32.load, i64.load and the loads of fewer bits, extended
                    case >= 0x28 and <= 0x35 when opcode is not (0x2A or 0x2B):
                    {
                        var (result, loaded, signed) = opcode switch
                        {
                            0x28 => (_typesOf.I32, _typesOf.I32, false),
                            0x29 => (_typesOf.I64, _typesOf.I64, false),
                            0x2C => (_typesOf.I32, _typesOf.I8, true),
                            0x2D => (_typesOf.I32, _typesOf.I8, false),
                            0x2E => (_typesOf.I32, _typesOf.I16, true),
                            0x2F => (_typesOf.I32, _typesOf.I16, false),
                            0x30 => (_typesOf.I64, _typesOf.I8, true),
                            0x31 => (_typesOf.I64, _typesOf.I8, false),
                            0x32 => (_typesOf.I64, _typesOf.I16, true),
                            0x33 => (_typesOf.I64, _typesOf.I16, false),
                            0x34 => (_typesOf.I64, _typesOf.I32, true),
                            _ => (_typesOf.I64, _typesOf.I32, false),
                        };
                        Value value = Append(new LoadInst { Type = loaded, Op = Opcode.Load, Align = 1, Operands = [Address(ref reader)] });
                        if (loaded != result)
                        {
                            value = Append(new Instruction { Type = result, Op = signed ? Opcode.SExt : Opcode.ZExt, Operands = [value] });
                        }

                        stack.Add(value);
                        break;
                    }

                    // i32.store, i64.store and the stores of fewer bits
                    case 0x36 or 0x37 or (>= 0x3A and <= 0x3E):
                    {
                        var stored = opcode switch
                        {
                            0x36 => _typesOf.I32,
                            0x37 => _typesOf.I64,
                            0x3A or 0x3C => _typesOf.I8,
                            0x3B or 0x3D => _typesOf.I16,
                            _ => _typesOf.I32,
                        };
                        Value value = Pop();
                        var address = Address(ref reader);
                        if (value.Type != stored)
                        {
                            value = Append(new Instruction { Type = stored, Op = Opcode.Trunc, Operands = [value] });
                        }

                        Append(new StoreInst { Type = _typesOf.Void, Op = Opcode.Store, Align = 1, Operands = [value, address] });
                        break;
                    }

                    case 0x41:
                    {
                        // The address of a symbol, where addresses are of 32 bits
                        var relocation = RelocationHere(ref reader);
                        int value = (int)reader.ReadSigned();
                        stack.Add(relocation is { } known ? RelocatedConstant(known, _typesOf.I32) : new ConstantInt { Type = _typesOf.I32, Value = (uint)value });
                        break;
                    }

                    case 0x42:
                    {
                        var relocation = RelocationHere(ref reader);
                        long value = reader.ReadSigned();
                        stack.Add(relocation is { } known ? RelocatedConstant(known, _typesOf.I64) : _typesOf.Int64(value));
                        break;
                    }

                    case 0xA7:
                        stack.Add(Append(new Instruction { Type = _typesOf.I32, Op = Opcode.Trunc, Operands = [Pop()] }));
                        break;
                    case 0xAC:
                        stack.Add(Append(new Instruction { Type = _typesOf.I64, Op = Opcode.SExt, Operands = [Pop()] }));
                        break;
                    case 0xAD:
                        stack.Add(Append(new Instruction { Type = _typesOf.I64, Op = Opcode.ZExt, Operands = [Pop()] }));
                        break;

                    default:
                    {
                        if (BinaryOperation(opcode) is not { } operation)
                        {
                            throw new UntranslatedException(
                                $"0x{opcode:x2} of WebAssembly: an object's code is translated where it is straight-line code of integers, as a port's assembly is, and control flow is not");
                        }

                        Value right = Pop(), left = Pop();
                        stack.Add(Append(new Instruction { Type = left.Type, Op = operation, Operands = [left, right] }));
                        break;
                    }
                }
            }
        }

        /// <summary>A function's code has an instruction that is not translated; the message names it.</summary>
        private sealed class UntranslatedException(string message) : Exception(message);

        private static Value Take(List<Value> stack)
        {
            var value = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            return value;
        }

        /// <summary>The operations of 32 and of 64 bits are 0x12 apart.</summary>
        private static Opcode? BinaryOperation(byte opcode) => opcode switch
        {
            0x6A or 0x7C => Opcode.Add,
            0x6B or 0x7D => Opcode.Sub,
            0x6C or 0x7E => Opcode.Mul,
            0x6D or 0x7F => Opcode.SDiv,
            0x6E or 0x80 => Opcode.UDiv,
            0x6F or 0x81 => Opcode.SRem,
            0x70 or 0x82 => Opcode.URem,
            0x71 or 0x83 => Opcode.And,
            0x72 or 0x84 => Opcode.Or,
            0x73 or 0x85 => Opcode.Xor,
            0x74 or 0x86 => Opcode.Shl,
            0x75 or 0x87 => Opcode.AShr,
            0x76 or 0x88 => Opcode.LShr,
            _ => null,
        };
    }

    /// <summary>The types of a module read from an object, laid out as wasm64 or wasm32 has them.</summary>
    private sealed class WasmTypes(int pointerBits)
    {
        public VoidType Void { get; } = new();
        public LabelType Label { get; } = new();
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
