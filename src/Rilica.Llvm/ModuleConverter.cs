using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using LLVMSharp.Interop;
using Rilica.IR;

namespace Rilica.Llvm;

/// <summary>Converts one LLVM module, through LLVM's C API, into the toolkit's model.</summary>
internal sealed class ModuleConverter
{
    private readonly LLVMModuleRef _module;
    private readonly LLVMTargetDataRef _layout;
    private readonly string _name;

    private readonly Dictionary<IntPtr, IRType> _types = [];
    private readonly Dictionary<IntPtr, Constant> _constants = [];
    private readonly Dictionary<IntPtr, BasicBlock> _blocks = [];

    // The arguments and instructions of the function being converted
    private readonly Dictionary<IntPtr, Value> _locals = [];

    private readonly uint _byVal = AttributeKind("byval");
    private readonly uint _structRet = AttributeKind("sret");
    private readonly uint _zeroExt = AttributeKind("zeroext");
    private readonly uint _signExt = AttributeKind("signext");
    private readonly uint _noReturn = AttributeKind("noreturn");
    private readonly uint _noInline = AttributeKind("noinline");
    private readonly uint _cold = AttributeKind("cold");
    private readonly uint _noUnwind = AttributeKind("nounwind");
    private readonly uint _align = AttributeKind("align");

    /// <summary>The number of the metadata <c>!prof</c>.</summary>
    private readonly uint _profile;

    private MetadataValue? _metadata;

    /// <summary>The inline assembly of which no machine code could be made, with why.</summary>
    private IReadOnlyDictionary<IntPtr, string> _refused = new Dictionary<IntPtr, string>();

    // Debug information, by LLVM's nodes: a location is one node however many instructions are from it
    private readonly Dictionary<IntPtr, DebugLocation> _locations = [];
    private readonly Dictionary<IntPtr, SourceFile?> _files = [];

    public ModuleConverter(LLVMModuleRef module, string name)
    {
        _module = module;
        _layout = module.DataLayoutObject;
        _name = name;
        _profile = module.Context.GetMDKindID("prof", 4);
    }

    /// <summary>What <see cref="Module.Records"/> is to be.</summary>
    public IReadOnlyList<RecordLayout>? Records { get; init; }

    private static uint AttributeKind(string name) => LLVMContextRef.GetEnumAttributeKindForName(name);

    /// <summary>Converts the module.</summary>
    /// <param name="outlined">What became of the assembly in it, or null where that stays as it is.</param>
    public Module Convert(OutlinedAssembly? outlined = null)
    {
        _refused = outlined?.Refused ?? _refused;
        var pointer = (PointerType)ConvertType(_module.Context.CreatePointerType(0));
        var result = new Module
        {
            Name = _name,
            TargetTriple = _module.Target,
            DataLayout = _module.DataLayout,
            ModuleAsm = _module.InlineAsm ?? "",
            PointerType = pointer,
            Assembled = outlined?.Code,
            Records = Records,
        };

        // Every symbol first: an initializer or an instruction may name any of them
        var variables = new List<(LLVMValueRef, GlobalVariable)>();
        for (var g = _module.FirstGlobal; g.Handle != IntPtr.Zero; g = g.NextGlobal)
        {
            var variable = DeclareVariable(g);
            result.Add(variable);
            variables.Add((g, variable));
        }

        var functions = new List<(LLVMValueRef, Function)>();
        for (var f = _module.FirstFunction; f.Handle != IntPtr.Zero; f = f.NextFunction)
        {
            var function = DeclareFunction(f);
            result.Add(function);
            functions.Add((f, function));
        }

        var aliases = new List<(LLVMValueRef, GlobalAlias)>();
        for (var a = _module.FirstGlobalAlias; a.Handle != IntPtr.Zero; a = a.NextGlobalAlias)
        {
            var alias = new GlobalAlias
            {
                Type = ConvertType(a.TypeOf),
                Name = a.Name,
                Linkage = ConvertLinkage(a.Linkage),
                Visibility = ConvertVisibility(a.Visibility),
            };
            _constants[a.Handle] = alias;
            result.Add(alias);
            aliases.Add((a, alias));
        }

        // The blocks of every function before any constant: a block address names a block of another function
        foreach (var (f, function) in functions)
        {
            for (var b = f.FirstBasicBlock; b.Handle != IntPtr.Zero; b = b.Next)
            {
                var block = new BasicBlock { Type = LabelTypeOf(f) };
                function.AddBlock(block);
                _blocks[b.Handle] = block;
            }
        }

        foreach (var (g, variable) in variables)
        {
            if (!g.IsDeclaration)
            {
                variable.Initializer = ConvertConstant(g.Initializer);
            }
        }

        foreach (var (a, alias) in aliases)
        {
            alias.Aliasee = ConvertConstant(a.Aliasee);
        }

        foreach (var (f, function) in functions)
        {
            if (function.Blocks.Count > 0)
            {
                ConvertBody(f, function);
            }
        }

        return result;
    }

    private IRType LabelTypeOf(LLVMValueRef function) => ConvertType(function.Context.LabelType);

    // ---- Types ----

    private IRType ConvertType(LLVMTypeRef type)
    {
        if (_types.TryGetValue(type.Handle, out var known))
        {
            return known;
        }

        IRType result = CreateType(type);
        _types[type.Handle] = result;
        return result;
    }

    /// <summary>
    /// Whether a type is or has a vector whose length is the processor's (<c>&lt;vscale x 4 x i32&gt;</c>, of SVE). It has
    /// no size that LLVM could say, and LLVM ends the process when it is asked for one.
    /// </summary>
    private static bool HasScalableVector(LLVMTypeRef type) => type.Kind switch
    {
        LLVMTypeKind.LLVMScalableVectorTypeKind => true,
        LLVMTypeKind.LLVMArrayTypeKind => HasScalableVector(type.ElementType),
        LLVMTypeKind.LLVMStructTypeKind => type.GetStructElementTypes().Any(HasScalableVector),
        _ => false,
    };

    private IRType CreateType(LLVMTypeRef type)
    {
        if (HasScalableVector(type))
        {
            return new UnsupportedType { Description = type.PrintToString(), IsScalable = true };
        }

        bool sized = type.IsSized;
        long size = sized ? (long)_layout.ABISizeOfType(type) : 0;
        long storeSize = sized ? (long)_layout.StoreSizeOfType(type) : 0;
        int align = sized ? (int)_layout.ABIAlignmentOfType(type) : 1;

        switch (type.Kind)
        {
            case LLVMTypeKind.LLVMVoidTypeKind:
                return new VoidType();
            case LLVMTypeKind.LLVMLabelTypeKind:
                return new LabelType();
            case LLVMTypeKind.LLVMMetadataTypeKind:
                return new MetadataType();
            case LLVMTypeKind.LLVMTokenTypeKind:
                return new TokenType();
            case LLVMTypeKind.LLVMIntegerTypeKind:
                return new IntType { Bits = (int)type.IntWidth, Size = size, StoreSize = storeSize, Align = align };
            case LLVMTypeKind.LLVMHalfTypeKind:
                return new FloatType { Bits = 16, Size = size, StoreSize = storeSize, Align = align };
            case LLVMTypeKind.LLVMFloatTypeKind:
                return new FloatType { Bits = 32, Size = size, StoreSize = storeSize, Align = align };
            case LLVMTypeKind.LLVMDoubleTypeKind:
                return new FloatType { Bits = 64, Size = size, StoreSize = storeSize, Align = align };
            case LLVMTypeKind.LLVMFP128TypeKind:
                return new FloatType { Bits = 128, Size = size, StoreSize = storeSize, Align = align };
            case LLVMTypeKind.LLVMPointerTypeKind:
                return new PointerType
                {
                    AddressSpace = (int)type.PointerAddressSpace,
                    Bits = (int)_layout.SizeOfTypeInBits(type),
                    Size = size,
                    StoreSize = storeSize,
                    Align = align,
                };
            case LLVMTypeKind.LLVMArrayTypeKind:
                return new ArrayType
                {
                    Element = ConvertType(type.ElementType),
                    Count = (long)type.ArrayLength2,
                    Size = size,
                    StoreSize = storeSize,
                    Align = align,
                };
            case LLVMTypeKind.LLVMVectorTypeKind:
                return new VectorType
                {
                    Element = ConvertType(type.ElementType),
                    Count = (int)type.VectorSize,
                    Size = size,
                    StoreSize = storeSize,
                    Align = align,
                };
            case LLVMTypeKind.LLVMStructTypeKind:
            {
                uint count = sized ? type.StructElementTypesCount : 0;
                var elements = new IRType[count];
                var offsets = new long[count];
                for (uint i = 0; i < count; i++)
                {
                    elements[i] = ConvertType(type.StructGetTypeAtIndex(i));
                    offsets[i] = (long)_layout.OffsetOfElement(type, i);
                }

                return new StructType
                {
                    Elements = elements,
                    Offsets = offsets,
                    IsPacked = sized && type.IsPackedStruct,
                    Name = type.IsLiteralStruct ? null : type.StructName,
                    Size = size,
                    StoreSize = storeSize,
                    Align = align,
                };
            }

            case LLVMTypeKind.LLVMFunctionTypeKind:
            {
                var parameters = type.GetParamTypes();
                var converted = new IRType[parameters.Length];
                for (int i = 0; i < parameters.Length; i++)
                {
                    converted[i] = ConvertType(parameters[i]);
                }

                return new FunctionType
                {
                    Return = ConvertType(type.ReturnType),
                    Params = converted,
                    IsVarArg = type.IsFunctionVarArg,
                };
            }

            default:
                return new UnsupportedType { Description = type.PrintToString(), Size = size, StoreSize = storeSize, Align = align };
        }
    }

    // ---- Symbols ----

    private GlobalVariable DeclareVariable(LLVMValueRef g)
    {
        string section = g.Section;
        var variable = new GlobalVariable
        {
            Type = ConvertType(g.TypeOf),
            Name = g.Name,
            ValueType = ConvertType(g.GlobalValueType),
            Linkage = ConvertLinkage(g.Linkage),
            Visibility = ConvertVisibility(g.Visibility),
            IsConstant = g.IsGlobalConstant,
            Align = Math.Max(1, (int)_layout.PreferredAlignmentOfGlobal(g)),
            Section = string.IsNullOrEmpty(section) ? null : section,
            IsThreadLocal = g.IsThreadLocal,
        };
        _constants[g.Handle] = variable;
        return variable;
    }

    private Function DeclareFunction(LLVMValueRef f)
    {
        var type = (FunctionType)ConvertType(f.GlobalValueType);
        string section = f.Section;
        bool noReturn = false, noInline = false, cold = false, noUnwind = false;
        var attributes = new List<(string, string)>();
        foreach (var attribute in f.GetAttributesAtIndex(LLVMAttributeIndex.LLVMAttributeFunctionIndex))
        {
            if (attribute.IsStringAttribute)
            {
                attributes.Add((attribute.KindAsString, attribute.ValueAsString));
            }
            else if (attribute.IsEnumAttribute)
            {
                uint kind = attribute.KindAsEnum;
                noReturn |= kind == _noReturn;
                noInline |= kind == _noInline;
                cold |= kind == _cold;
                noUnwind |= kind == _noUnwind;
            }
        }

        if (ModuleLoader.MarkOfSection(section) is { } mark)
        {
            attributes.Add(mark);
            section = "";
        }

        var function = new Function
        {
            Type = ConvertType(f.TypeOf),
            Name = f.Name,
            FunctionType = type,
            Linkage = ConvertLinkage(f.Linkage),
            Visibility = ConvertVisibility(f.Visibility),
            Section = string.IsNullOrEmpty(section) ? null : section,
            IsNoReturn = noReturn,
            IsNoInline = noInline,
            IsCold = cold,
            IsNoUnwind = noUnwind,
            SourceFile = SourceFileOf(f),
            ReturnAttributes = ReadParameterAttributes(
                f.GetAttributeCountAtIndex(LLVMAttributeIndex.LLVMAttributeReturnIndex),
                kind => f.GetEnumAttributeAtIndex(LLVMAttributeIndex.LLVMAttributeReturnIndex, kind)),
        };
        foreach (var (key, value) in attributes)
        {
            function.Attributes[key] = value;
        }

        var arguments = new Argument[type.Params.Length];
        for (int i = 0; i < arguments.Length; i++)
        {
            arguments[i] = new Argument
            {
                Type = type.Params[i],
                Index = i,
                Attributes = ReadParameterAttributes(
                    f.GetAttributeCountAtIndex(ParameterIndex(i)),
                    kind => f.GetEnumAttributeAtIndex(ParameterIndex(i), kind)),
            };
        }

        function.Arguments = arguments;
        function.Location = DefinitionOf(f);
        _constants[f.Handle] = function;
        return function;
    }

    /// <summary>The file of a function's debug information (its subprogram), or null.</summary>
    private static unsafe string? SourceFileOf(LLVMValueRef function)
    {
        uint length;
        sbyte* name = LLVM.GetDebugLocFilename((LLVMOpaqueValue*)function.Handle, &length);
        return name is null || length == 0 ? null : new string(name, 0, (int)length, System.Text.Encoding.UTF8);
    }

    private static LLVMAttributeIndex ParameterIndex(int parameter) => (LLVMAttributeIndex)(parameter + 1);

    private ParameterAttributes ReadParameterAttributes(uint count, Func<uint, LLVMAttributeRef> get)
    {
        if (count == 0)
        {
            return default;
        }

        var byVal = get(_byVal);
        IRType? byValType = null;
        int byValAlign = 0;
        if (byVal.Handle != IntPtr.Zero)
        {
            byValType = ConvertType(byVal.ValueAsType);
            var align = get(_align);
            byValAlign = align.Handle != IntPtr.Zero ? (int)align.ValueAsInt : 0;
        }

        var structRet = get(_structRet);
        return new ParameterAttributes
        {
            ByValType = byValType,
            ByValAlign = byValAlign,
            StructReturnType = structRet.Handle != IntPtr.Zero ? ConvertType(structRet.ValueAsType) : null,
            ZeroExtend = get(_zeroExt).Handle != IntPtr.Zero,
            SignExtend = get(_signExt).Handle != IntPtr.Zero,
        };
    }

    private static Linkage ConvertLinkage(LLVMLinkage linkage) => linkage switch
    {
        LLVMLinkage.LLVMExternalLinkage => Linkage.External,
        LLVMLinkage.LLVMAvailableExternallyLinkage => Linkage.AvailableExternally,
        LLVMLinkage.LLVMLinkOnceAnyLinkage => Linkage.LinkOnceAny,
        LLVMLinkage.LLVMLinkOnceODRLinkage or LLVMLinkage.LLVMLinkOnceODRAutoHideLinkage => Linkage.LinkOnceODR,
        LLVMLinkage.LLVMWeakAnyLinkage => Linkage.WeakAny,
        LLVMLinkage.LLVMWeakODRLinkage => Linkage.WeakODR,
        LLVMLinkage.LLVMAppendingLinkage => Linkage.Appending,
        LLVMLinkage.LLVMInternalLinkage => Linkage.Internal,
        LLVMLinkage.LLVMPrivateLinkage or LLVMLinkage.LLVMLinkerPrivateLinkage or LLVMLinkage.LLVMLinkerPrivateWeakLinkage => Linkage.Private,
        LLVMLinkage.LLVMExternalWeakLinkage => Linkage.ExternalWeak,
        LLVMLinkage.LLVMCommonLinkage => Linkage.Common,
        _ => Linkage.External,
    };

    private static Visibility ConvertVisibility(LLVMVisibility visibility) => visibility switch
    {
        LLVMVisibility.LLVMHiddenVisibility => Visibility.Hidden,
        LLVMVisibility.LLVMProtectedVisibility => Visibility.Protected,
        _ => Visibility.Default,
    };

    // ---- Constants ----

    private Constant ConvertConstant(LLVMValueRef value)
    {
        if (_constants.TryGetValue(value.Handle, out var known))
        {
            return known;
        }

        var result = CreateConstant(value);
        _constants[value.Handle] = result;
        return result;
    }

    private Constant CreateConstant(LLVMValueRef value)
    {
        var type = ConvertType(value.TypeOf);
        if (type is UnsupportedType { IsScalable: true })
        {
            // (what its elements are matters to nobody: the function that has it is not compiled, for its type)
            return new ConstantUndef { Type = type };
        }

        switch (value.Kind)
        {
            // (one number or null pointer can stand for a vector that has it in every element)
            case LLVMValueKind.LLVMConstantFPValueKind or LLVMValueKind.LLVMConstantIntValueKind or LLVMValueKind.LLVMConstantPointerNullValueKind when type is VectorType vector:
                return value.IsNull ? new ConstantZero { Type = type } : CreateSplat(value, vector);

            case LLVMValueKind.LLVMConstantIntValueKind when type is IntType { Bits: > 128 } wide:
            {
                var data = new byte[(wide.Bits + 7) / 8];
                ReadWideInteger(value, wide.Bits).TryWriteBytes(data, out _, isUnsigned: true);
                return new ConstantBytes { Type = type, Data = data };
            }

            case LLVMValueKind.LLVMConstantIntValueKind:
                return new ConstantInt { Type = type, Value = ReadInteger(value, (IntType)type) };

            case LLVMValueKind.LLVMConstantFPValueKind when type is not FloatType:
            {
                // (the initial value of a variable of a type that is not compiled, such as bfloat)
                var data = new byte[type.StoreSize];
                return ((BigInteger)ReadBits(value, data.Length * 8)).TryWriteBytes(data, out _, isUnsigned: true)
                    ? new ConstantBytes { Type = type, Data = data }
                    : throw new ModuleLoadException($"{_name}: the constant '{value.PrintToString()}' is not read");
            }

            case LLVMValueKind.LLVMConstantFPValueKind:
                return new ConstantFloat
                {
                    Type = type,
                    Value = value.GetConstRealDouble(out _),
                    QuadBits = type is FloatType { Bits: 128 } ? ReadBits(value, 128) : UInt128.Zero,
                };

            case LLVMValueKind.LLVMConstantPointerNullValueKind:
                return new ConstantNull { Type = type };

            case LLVMValueKind.LLVMConstantAggregateZeroValueKind:
                return new ConstantZero { Type = type };

            case LLVMValueKind.LLVMUndefValueValueKind:
                return new ConstantUndef { Type = type };

            case LLVMValueKind.LLVMPoisonValueValueKind:
                return new ConstantUndef { Type = type, IsPoison = true };

            case LLVMValueKind.LLVMConstantArrayValueKind:
            case LLVMValueKind.LLVMConstantStructValueKind:
            case LLVMValueKind.LLVMConstantVectorValueKind:
            {
                int count = value.OperandCount;
                var elements = new Constant[count];
                for (int i = 0; i < count; i++)
                {
                    elements[i] = ConvertConstant(value.GetOperand((uint)i));
                }

                return new ConstantAggregate { Type = type, Elements = elements };
            }

            case LLVMValueKind.LLVMConstantDataArrayValueKind:
            case LLVMValueKind.LLVMConstantDataVectorValueKind:
                return new ConstantBytes { Type = type, Data = value.GetRawDataValues().ToArray() };

            case LLVMValueKind.LLVMConstantExprValueKind:
                return CreateConstantExpr(value, type);

            case LLVMValueKind.LLVMBlockAddressValueKind:
                return new BlockAddress((Function)ConvertConstant(value.BlockAddressFunction), _blocks[value.BlockAddressBasicBlock.Handle]) { Type = type };

            default:
                throw new ModuleLoadException($"{_name}: a constant of an unsupported kind ({value.Kind}): {value.PrintToString()}");
        }
    }

    /// <summary>A vector with the same number in every element, in the form that a vector of different ones has.</summary>
    private unsafe Constant CreateSplat(LLVMValueRef value, VectorType type)
    {
        LLVMValueRef element = LLVM.GetAggregateElement(value, 0);
        if (type.Element is not (FloatType { Bits: <= 64 } or IntType { Bits: 8 or 16 or 32 or 64 }))
        {
            var elements = new Constant[type.Count];
            Array.Fill(elements, ConvertConstant(element));
            return new ConstantAggregate { Type = type, Elements = elements };
        }

        // (the bits, and not the number: a NaN has more of them than a double says)
        int size = (int)type.Element.Size;
        ulong bits = type.Element is FloatType ? (ulong)ReadBits(element, size * 8) : element.ConstIntZExt;
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, bits);
        var data = new byte[type.Count * size];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = bytes[i % size];
        }

        return new ConstantBytes { Type = type, Data = data };
    }

    private static UInt128 ReadInteger(LLVMValueRef value, IntType type) =>
        type.Bits <= 64 ? value.ConstIntZExt : (UInt128)ReadWideInteger(value, type.Bits);

    /// <summary>
    /// The bits of an integer constant as a number that is not negative. The C API reads at most 64 bits of one: it is
    /// read from its text ("i128 -5").
    /// </summary>
    private static BigInteger ReadWideInteger(LLVMValueRef value, int width)
    {
        string text = value.PrintToString();
        int space = text.LastIndexOf(' ');
        var number = BigInteger.Parse(text.AsSpan(space + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return number.Sign < 0 ? number + (BigInteger.One << width) : number;
    }

    /// <summary>
    /// The bits of a floating point constant. The C API gives one as a double and no more, and the text that LLVM has for it
    /// is another with each version. So LLVM makes an integer of the same bits.
    /// </summary>
    private UInt128 ReadBits(LLVMValueRef value, int width)
    {
        var integer = LLVMValueRef.CreateConstBitCast(value, _module.Context.GetIntType((uint)width));
        return integer.Kind == LLVMValueKind.LLVMConstantIntValueKind
            ? (UInt128)ReadWideInteger(integer, width)
            : throw new ModuleLoadException($"{_name}: the constant '{value.PrintToString()}' is not read as a number of {width} bits");
    }

    private ConstantExpr CreateConstantExpr(LLVMValueRef value, IRType type)
    {
        var opcode = ConvertOpcode(value.ConstOpcode);
        int count = value.OperandCount;
        var operands = new Constant[count];
        for (int i = 0; i < count; i++)
        {
            operands[i] = ConvertConstant(value.GetOperand((uint)i));
        }

        return new ConstantExpr
        {
            Type = type,
            Op = opcode,
            Operands = operands,
            // (The wrapper's property answers for instructions alone; the C function also answers for a constant expression)
            SourceElementType = opcode == Opcode.GetElementPtr ? ConvertType(SourceElementTypeOf(value)) : null,
            Predicate = opcode == Opcode.ICmp ? ConvertPredicate(value.ICmpPredicate) : default,
        };
    }

    private static unsafe int[] ShuffleMaskOf(LLVMValueRef shuffle)
    {
        var mask = new int[LLVM.GetNumMaskElements((LLVMOpaqueValue*)shuffle.Handle)];
        for (uint n = 0; n < (uint)mask.Length; n++)
        {
            mask[n] = LLVM.GetMaskValue((LLVMOpaqueValue*)shuffle.Handle, n);
        }

        return mask;
    }

    private static unsafe LLVMTypeRef SourceElementTypeOf(LLVMValueRef gep) => LLVM.GetGEPSourceElementType((LLVMOpaqueValue*)gep.Handle);

    // ---- Debug information ----

    /// <summary>Where an instruction is from: its <c>!dbg</c>, or null.</summary>
    private unsafe DebugLocation? LocationOf(LLVMValueRef instruction)
    {
        var location = LLVM.InstructionGetDebugLoc((LLVMOpaqueValue*)instruction.Handle);
        return location is null ? null : ConvertLocation(location);
    }

    /// <summary>Where a function is defined: the file and the line of its subprogram, or null.</summary>
    private unsafe DebugLocation? DefinitionOf(LLVMValueRef function)
    {
        var subprogram = LLVM.GetSubprogram((LLVMOpaqueValue*)function.Handle);
        if (subprogram is null)
        {
            return null;
        }

        return new DebugLocation { File = FileOf(LLVM.DIScopeGetFile(subprogram)), Line = (int)LLVM.DISubprogramGetLine(subprogram) };
    }

    private unsafe DebugLocation ConvertLocation(LLVMOpaqueMetadata* location)
    {
        if (_locations.TryGetValue((IntPtr)location, out var known))
        {
            return known;
        }

        // The file is that of the location's scope (a block of a function, or a part of one that is from another file)
        var scope = LLVM.DILocationGetScope(location);
        var inlinedAt = LLVM.DILocationGetInlinedAt(location);
        var result = new DebugLocation
        {
            File = scope is null ? null : FileOf(LLVM.DIScopeGetFile(scope)),
            Line = (int)LLVM.DILocationGetLine(location),
            Column = (int)LLVM.DILocationGetColumn(location),
            InlinedAt = inlinedAt is null ? null : ConvertLocation(inlinedAt),
        };
        _locations[(IntPtr)location] = result;
        return result;
    }

    private unsafe SourceFile? FileOf(LLVMOpaqueMetadata* file)
    {
        if (file is null)
        {
            return null;
        }

        if (!_files.TryGetValue((IntPtr)file, out var known))
        {
            uint length;
            sbyte* text = LLVM.DIFileGetFilename(file, &length);
            string name = text is null ? "" : new string(text, 0, (int)length, System.Text.Encoding.UTF8);
            text = LLVM.DIFileGetDirectory(file, &length);
            string directory = text is null ? "" : new string(text, 0, (int)length, System.Text.Encoding.UTF8);
            _files[(IntPtr)file] = known = name.Length == 0 ? null : new SourceFile { Name = name, Directory = directory };
        }

        return known;
    }

    // ---- Function bodies ----

    private void ConvertBody(LLVMValueRef f, Function function)
    {
        _locals.Clear();
        for (uint i = 0; i < (uint)function.Arguments.Length; i++)
        {
            _locals[f.GetParam(i).Handle] = function.Arguments[i];
        }

        // Instructions first and their operands afterwards: an operand may be defined in a later block
        var created = new List<(LLVMValueRef, Instruction)>();
        int id = 0;
        for (var b = f.FirstBasicBlock; b.Handle != IntPtr.Zero; b = b.Next)
        {
            var block = _blocks[b.Handle];
            for (var i = b.FirstInstruction; i.Handle != IntPtr.Zero; i = i.NextInstruction)
            {
                var instruction = CreateInstruction(i);
                var location = LocationOf(i);
                if (i.InstructionOpcode == LLVMOpcode.LLVMInvoke)
                {
                    Append(MarkOfInvoke(Unwinding.Begin, new VoidType(), function.Type));
                    Append(instruction);
                    var landed = MarkOfInvoke(Unwinding.Landed, new IntType { Bits = 1, Size = 1, StoreSize = 1, Align = 1 }, function.Type);
                    Append(landed);
                    Append(new BranchInst
                    {
                        Type = new VoidType(),
                        Op = Opcode.Br,
                        TrueTarget = Block(i.UnwindDest),
                        FalseTarget = Block(i.NormalDest),
                        TrueWeight = 1,
                        FalseWeight = UsualWeight,
                        Operands = [landed],
                    });
                }
                else
                {
                    Append(instruction);
                }

                _locals[i.Handle] = instruction;
                created.Add((i, instruction));

                void Append(Instruction instruction)
                {
                    instruction.Parent = block;
                    instruction.Id = id++;
                    instruction.Location = location;
                    block.Instructions.Add(instruction);
                }
            }
        }

        foreach (var (i, instruction) in created)
        {
            FillOperands(i, instruction);
        }

        // (a function may name one that has nothing to ask it, and then it does not matter what that is)
        if (f.HasPersonalityFn && created.Exists(static each => each.Item2 is LandingPadInst))
        {
            function.Personality = ConvertConstant(f.PersonalityFn);
        }
    }

    /// <summary>The weight of the way on from an <c>invoke</c>, where that to the landing pad has 1: LLVM's own.</summary>
    private const uint UsualWeight = (1 << 20) - 1;

    /// <summary>A call that says of the code around it what an <c>invoke</c> does (<see cref="Unwinding"/>).</summary>
    private static CallInst MarkOfInvoke(string name, IRType type, IRType pointer)
    {
        var signature = new FunctionType { Return = type, Params = [] };
        return new CallInst
        {
            Type = type,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = pointer, Name = name, FunctionType = signature, Linkage = Linkage.External },
        };
    }

    private BasicBlock Block(LLVMBasicBlockRef block) => _blocks[block.Handle];

    private Instruction CreateInstruction(LLVMValueRef i)
    {
        var type = ConvertType(i.TypeOf);
        var llvmOpcode = i.InstructionOpcode;
        switch (llvmOpcode)
        {
            case LLVMOpcode.LLVMUncondBr or LLVMOpcode.LLVMCondBr:
            {
                bool isConditional = llvmOpcode == LLVMOpcode.LLVMCondBr;
                var (weight, otherWeight) = isConditional ? WeightsOf(i) : default;
                return new BranchInst
                {
                    Type = type,
                    Op = Opcode.Br,
                    TrueTarget = Block(i.GetSuccessor(0)),
                    FalseTarget = isConditional ? Block(i.GetSuccessor(1)) : null,
                    TrueWeight = weight,
                    FalseWeight = otherWeight,
                };
            }

            case LLVMOpcode.LLVMSwitch when ConvertType(i.GetOperand(0).TypeOf) is IntType { Bits: > 128 } wide:
                return new UnsupportedInst { Type = type, Op = Opcode.Unsupported, Description = $"switch {wide}" };

            case LLVMOpcode.LLVMSwitch:
            {
                uint successors = i.SuccessorsCount;
                var cases = new (ConstantInt, BasicBlock)[successors - 1];
                for (uint n = 1; n < successors; n++)
                {
                    cases[n - 1] = ((ConstantInt)ConvertConstant(i.GetSwitchCaseValue(n)), Block(i.GetSuccessor(n)));
                }

                return new SwitchInst
                {
                    Type = type, Op = Opcode.Switch, DefaultTarget = Block(i.SwitchDefaultDest), Cases = cases,
                    IsAlwaysACase = i.SwitchDefaultDest.FirstInstruction.InstructionOpcode == LLVMOpcode.LLVMUnreachable,
                };
            }

            case LLVMOpcode.LLVMIndirectBr:
            {
                var destinations = new BasicBlock[i.SuccessorsCount];
                for (uint n = 0; n < (uint)destinations.Length; n++)
                {
                    destinations[n] = Block(i.GetSuccessor(n));
                }

                return new IndirectBrInst { Type = type, Op = Opcode.IndirectBr, Destinations = destinations };
            }

            case LLVMOpcode.LLVMAlloca:
                return new AllocaInst
                {
                    Type = type,
                    Op = Opcode.Alloca,
                    AllocatedType = ConvertType(i.AllocatedType),
                    Align = Math.Max(1, (int)i.Alignment),
                };

            case LLVMOpcode.LLVMLoad:
                return new LoadInst
                {
                    Type = type,
                    Op = Opcode.Load,
                    Align = Math.Max(1, (int)i.Alignment),
                    IsVolatile = i.Volatile,
                    Ordering = ConvertOrdering(i.Ordering),
                };

            case LLVMOpcode.LLVMStore:
                return new StoreInst
                {
                    Type = type,
                    Op = Opcode.Store,
                    Align = Math.Max(1, (int)i.Alignment),
                    IsVolatile = i.Volatile,
                    Ordering = ConvertOrdering(i.Ordering),
                };

            case LLVMOpcode.LLVMGetElementPtr:
                return new GetElementPtrInst
                {
                    Type = type,
                    Op = Opcode.GetElementPtr,
                    SourceElementType = ConvertType(SourceElementTypeOf(i)),
                    IsInBounds = i.IsInBounds,
                };

            case LLVMOpcode.LLVMICmp:
                return new ICmpInst { Type = type, Op = Opcode.ICmp, Predicate = ConvertPredicate(i.ICmpPredicate) };

            case LLVMOpcode.LLVMFCmp:
                return new FCmpInst { Type = type, Op = Opcode.FCmp, Predicate = (FloatPredicate)(int)i.FCmpPredicate };

            case LLVMOpcode.LLVMPHI:
            {
                var blocks = new BasicBlock[i.IncomingCount];
                for (uint n = 0; n < (uint)blocks.Length; n++)
                {
                    blocks[n] = Block(i.GetIncomingBlock(n));
                }

                return new PhiInst { Type = type, Op = Opcode.Phi, IncomingBlocks = blocks };
            }

            case LLVMOpcode.LLVMLandingPad:
                return new LandingPadInst { Type = type, Op = Opcode.LandingPad, IsCleanup = i.IsCleanup };

            case LLVMOpcode.LLVMCall:
            case LLVMOpcode.LLVMInvoke:
            {
                uint arguments = i.ArgOperandsCount;
                var attributes = new ParameterAttributes[arguments];
                for (int n = 0; n < attributes.Length; n++)
                {
                    var index = ParameterIndex(n);
                    attributes[n] = ReadParameterAttributes(
                        i.GetCallSiteAttributeCount(index),
                        kind => i.GetCallSiteEnumAttribute(index, kind));
                }

                return new CallInst
                {
                    Type = type,
                    Op = Opcode.Call,
                    FunctionType = (FunctionType)ConvertType(i.CalledFunctionType),
                    ArgumentAttributes = attributes,

                    // (LLVM asks that of a call only)
                    IsTailCall = llvmOpcode == LLVMOpcode.LLVMCall && i.IsTailCall,
                    IsMustTail = llvmOpcode == LLVMOpcode.LLVMCall && i.TailCallKind == LLVMTailCallKind.LLVMTailCallKindMustTail,
                };
            }

            case LLVMOpcode.LLVMExtractValue:
                return new ExtractValueInst { Type = type, Op = Opcode.ExtractValue, Indices = ReadIndices(i) };

            case LLVMOpcode.LLVMInsertValue:
                return new InsertValueInst { Type = type, Op = Opcode.InsertValue, Indices = ReadIndices(i) };

            case LLVMOpcode.LLVMAtomicRMW:
                return new AtomicRMWInst
                {
                    Type = type,
                    Op = Opcode.AtomicRMW,
                    Operation = ConvertRmw(i.AtomicRMWBinOp),
                    Ordering = ConvertOrdering(i.Ordering),
                    IsVolatile = i.Volatile,
                };

            case LLVMOpcode.LLVMAtomicCmpXchg:
                return new AtomicCmpXchgInst
                {
                    Type = type,
                    Op = Opcode.AtomicCmpXchg,
                    SuccessOrdering = ConvertOrdering(i.CmpXchgSuccessOrdering),
                    FailureOrdering = ConvertOrdering(i.CmpXchgFailureOrdering),
                    IsWeak = i.Weak,
                    IsVolatile = i.Volatile,
                };

            case LLVMOpcode.LLVMShuffleVector:
                // (the mask is no operand: LLVM keeps it apart, with -1 where an element is not defined)
                return new ShuffleVectorInst { Type = type, Op = Opcode.ShuffleVector, Mask = ShuffleMaskOf(i) };

            case LLVMOpcode.LLVMFence:
                return new FenceInst { Type = type, Op = Opcode.Fence, Ordering = ConvertOrdering(i.Ordering) };

            default:
            {
                var opcode = ConvertOpcode(llvmOpcode);
                if (opcode == Opcode.Unsupported)
                {
                    return new UnsupportedInst { Type = type, Op = opcode, Description = DescribeUnsupported(i) };
                }

                return new Instruction { Type = type, Op = opcode };
            }
        }
    }

    private static int[] ReadIndices(LLVMValueRef i)
    {
        var indices = i.GetIndices();
        var result = new int[indices.Length];
        for (int n = 0; n < result.Length; n++)
        {
            result[n] = (int)indices[n];
        }

        return result;
    }

    /// <summary>
    /// The weights that a branch with two targets has (<c>!prof !{!"branch_weights", i32 1, i32 2000}</c>, from
    /// <c>__builtin_expect</c> or a profile; the first of them may come after <c>!"expected"</c>), or zeros.
    /// </summary>
    private unsafe (uint True, uint False) WeightsOf(LLVMValueRef branch)
    {
        if (branch.GetMetadata(_profile) is not { Handle: not 0 } node || LLVM.GetMDNodeNumOperands(node) is var count && count is not (3 or 4))
        {
            return default;
        }

        var operands = stackalloc LLVMOpaqueValue*[4];
        LLVM.GetMDNodeOperands(node, operands);
        LLVMValueRef first = operands[count - 2], second = operands[count - 1];
        return TextOf(operands[0]) == "branch_weights" && first.Kind == LLVMValueKind.LLVMConstantIntValueKind && second.Kind == LLVMValueKind.LLVMConstantIntValueKind
            ? ((uint)first.ConstIntZExt, (uint)second.ConstIntZExt)
            : default;
    }

    private void FillOperands(LLVMValueRef i, Instruction instruction)
    {
        switch (instruction)
        {
            case BranchInst branch:
                branch.Operands = branch.IsConditional ? [ConvertOperand(i.Condition)] : [];
                break;

            case SwitchInst or IndirectBrInst:
                instruction.Operands = [ConvertOperand(i.GetOperand(0))];
                break;

            case PhiInst phi:
            {
                var values = new Value[phi.IncomingBlocks.Length];
                for (uint n = 0; n < (uint)values.Length; n++)
                {
                    values[n] = ConvertOperand(i.GetIncomingValue(n));
                }

                phi.Operands = values;
                break;
            }

            case CallInst call:
            {
                var arguments = new Value[call.ArgumentAttributes.Length];
                for (uint n = 0; n < (uint)arguments.Length; n++)
                {
                    arguments[n] = ConvertOperand(i.GetArgOperand(n));
                }

                call.Operands = arguments;
                call.Callee = ConvertOperand(i.CalledValue);
                break;
            }

            case UnsupportedInst:
                break;

            case LandingPadInst:
                instruction.Operands = ClausesOf(i);
                break;

            default:
            {
                int count = i.OperandCount;
                var operands = new Value[count];
                for (int n = 0; n < count; n++)
                {
                    operands[n] = ConvertOperand(i.GetOperand((uint)n));
                }

                instruction.Operands = operands;
                break;
            }
        }
    }

    private unsafe Value[] ClausesOf(LLVMValueRef pad)
    {
        var clauses = new Value[LLVM.GetNumClauses((LLVMOpaqueValue*)pad.Handle)];
        for (uint n = 0; n < (uint)clauses.Length; n++)
        {
            clauses[n] = ConvertConstant(LLVM.GetClause((LLVMOpaqueValue*)pad.Handle, n));
        }

        return clauses;
    }

    /// <summary>LLVM's name of an instruction, and why no machine code was made of it where that was asked for (<c>asm goto</c>).</summary>
    private unsafe string DescribeUnsupported(LLVMValueRef instruction)
    {
        string name = instruction.InstructionOpcode.ToString();
        return instruction.InstructionOpcode == LLVMOpcode.LLVMCallBr && _refused.TryGetValue((nint)LLVM.GetCalledValue(instruction), out string? why)
            ? $"{name}: {why}"
            : name;
    }

    public InlineAsm ConvertInlineAssembly(LLVMValueRef value) => new()
    {
        Type = ConvertType(value.TypeOf),
        AsmString = value.InlineAsmString,
        Constraints = value.InlineAsmConstraintString,
        HasSideEffects = value.InlineAsmHasSideEffects,
        FunctionType = (FunctionType)ConvertType(value.InlineAsmFunctionType),
        Problem = _refused.GetValueOrDefault(value.Handle),
    };

    private Value ConvertOperand(LLVMValueRef value)
    {
        if (_locals.TryGetValue(value.Handle, out var local))
        {
            return local;
        }

        switch (value.Kind)
        {
            case LLVMValueKind.LLVMInlineAsmValueKind:
                return ConvertInlineAssembly(value);

            case LLVMValueKind.LLVMMetadataAsValueValueKind:
                return TextOf(value) is { } text
                    ? new MetadataValue { Type = ConvertType(value.TypeOf), Text = text }
                    : _metadata ??= new MetadataValue { Type = ConvertType(value.TypeOf) };

            case LLVMValueKind.LLVMBasicBlockValueKind:
                return _blocks[value.AsBasicBlock().Handle];

            case LLVMValueKind.LLVMInstructionValueKind:
            case LLVMValueKind.LLVMArgumentValueKind:
                throw new ModuleLoadException($"{_name}: an operand of another function: {value.PrintToString()}");

            default:
                return ConvertConstant(value);
        }
    }

    /// <summary>The string that metadata is, or null for metadata of another kind.</summary>
    private static unsafe string? TextOf(LLVMValueRef metadata)
    {
        uint length;
        sbyte* text = LLVM.GetMDString((LLVMOpaqueValue*)metadata.Handle, &length);
        return text is null ? null : new string(text, 0, (int)length, System.Text.Encoding.UTF8);
    }

    // ---- Enumerations ----

    private static Opcode ConvertOpcode(LLVMOpcode opcode) => opcode switch
    {
        LLVMOpcode.LLVMRet => Opcode.Ret,
        LLVMOpcode.LLVMUnreachable => Opcode.Unreachable,
        LLVMOpcode.LLVMResume => Opcode.Resume,
        LLVMOpcode.LLVMAdd => Opcode.Add,
        LLVMOpcode.LLVMSub => Opcode.Sub,
        LLVMOpcode.LLVMMul => Opcode.Mul,
        LLVMOpcode.LLVMUDiv => Opcode.UDiv,
        LLVMOpcode.LLVMSDiv => Opcode.SDiv,
        LLVMOpcode.LLVMURem => Opcode.URem,
        LLVMOpcode.LLVMSRem => Opcode.SRem,
        LLVMOpcode.LLVMShl => Opcode.Shl,
        LLVMOpcode.LLVMLShr => Opcode.LShr,
        LLVMOpcode.LLVMAShr => Opcode.AShr,
        LLVMOpcode.LLVMAnd => Opcode.And,
        LLVMOpcode.LLVMOr => Opcode.Or,
        LLVMOpcode.LLVMXor => Opcode.Xor,
        LLVMOpcode.LLVMFAdd => Opcode.FAdd,
        LLVMOpcode.LLVMFSub => Opcode.FSub,
        LLVMOpcode.LLVMFMul => Opcode.FMul,
        LLVMOpcode.LLVMFDiv => Opcode.FDiv,
        LLVMOpcode.LLVMFRem => Opcode.FRem,
        LLVMOpcode.LLVMFNeg => Opcode.FNeg,
        LLVMOpcode.LLVMGetElementPtr => Opcode.GetElementPtr,
        LLVMOpcode.LLVMTrunc => Opcode.Trunc,
        LLVMOpcode.LLVMZExt => Opcode.ZExt,
        LLVMOpcode.LLVMSExt => Opcode.SExt,
        LLVMOpcode.LLVMFPToUI => Opcode.FPToUI,
        LLVMOpcode.LLVMFPToSI => Opcode.FPToSI,
        LLVMOpcode.LLVMUIToFP => Opcode.UIToFP,
        LLVMOpcode.LLVMSIToFP => Opcode.SIToFP,
        LLVMOpcode.LLVMFPTrunc => Opcode.FPTrunc,
        LLVMOpcode.LLVMFPExt => Opcode.FPExt,
        LLVMOpcode.LLVMPtrToInt or LLVMOpcode.LLVMPtrToAddr => Opcode.PtrToInt,
        LLVMOpcode.LLVMIntToPtr => Opcode.IntToPtr,
        LLVMOpcode.LLVMBitCast => Opcode.BitCast,
        LLVMOpcode.LLVMAddrSpaceCast => Opcode.AddrSpaceCast,
        LLVMOpcode.LLVMICmp => Opcode.ICmp,
        LLVMOpcode.LLVMFCmp => Opcode.FCmp,
        LLVMOpcode.LLVMSelect => Opcode.Select,
        LLVMOpcode.LLVMVAArg => Opcode.VAArg,
        LLVMOpcode.LLVMExtractElement => Opcode.ExtractElement,
        LLVMOpcode.LLVMInsertElement => Opcode.InsertElement,
        LLVMOpcode.LLVMShuffleVector => Opcode.ShuffleVector,
        LLVMOpcode.LLVMFreeze => Opcode.Freeze,
        _ => Opcode.Unsupported,
    };

    private static IntPredicate ConvertPredicate(LLVMIntPredicate predicate) => predicate switch
    {
        LLVMIntPredicate.LLVMIntEQ => IntPredicate.Eq,
        LLVMIntPredicate.LLVMIntNE => IntPredicate.Ne,
        LLVMIntPredicate.LLVMIntUGT => IntPredicate.Ugt,
        LLVMIntPredicate.LLVMIntUGE => IntPredicate.Uge,
        LLVMIntPredicate.LLVMIntULT => IntPredicate.Ult,
        LLVMIntPredicate.LLVMIntULE => IntPredicate.Ule,
        LLVMIntPredicate.LLVMIntSGT => IntPredicate.Sgt,
        LLVMIntPredicate.LLVMIntSGE => IntPredicate.Sge,
        LLVMIntPredicate.LLVMIntSLT => IntPredicate.Slt,
        _ => IntPredicate.Sle,
    };

    private static AtomicOrdering ConvertOrdering(LLVMAtomicOrdering ordering) => ordering switch
    {
        LLVMAtomicOrdering.LLVMAtomicOrderingNotAtomic => AtomicOrdering.NotAtomic,
        LLVMAtomicOrdering.LLVMAtomicOrderingUnordered => AtomicOrdering.Unordered,
        LLVMAtomicOrdering.LLVMAtomicOrderingMonotonic => AtomicOrdering.Monotonic,
        LLVMAtomicOrdering.LLVMAtomicOrderingAcquire => AtomicOrdering.Acquire,
        LLVMAtomicOrdering.LLVMAtomicOrderingRelease => AtomicOrdering.Release,
        LLVMAtomicOrdering.LLVMAtomicOrderingAcquireRelease => AtomicOrdering.AcquireRelease,
        _ => AtomicOrdering.SequentiallyConsistent,
    };

    private static AtomicRMWOp ConvertRmw(LLVMAtomicRMWBinOp operation) => operation switch
    {
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpXchg => AtomicRMWOp.Xchg,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpAdd => AtomicRMWOp.Add,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpSub => AtomicRMWOp.Sub,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpAnd => AtomicRMWOp.And,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpNand => AtomicRMWOp.Nand,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpOr => AtomicRMWOp.Or,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpXor => AtomicRMWOp.Xor,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpMax => AtomicRMWOp.Max,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpMin => AtomicRMWOp.Min,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpUMax => AtomicRMWOp.UMax,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpUMin => AtomicRMWOp.UMin,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpFAdd => AtomicRMWOp.FAdd,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpFSub => AtomicRMWOp.FSub,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpFMax => AtomicRMWOp.FMax,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpFMin => AtomicRMWOp.FMin,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpFMaximum => AtomicRMWOp.FMaximum,
        LLVMAtomicRMWBinOp.LLVMAtomicRMWBinOpFMinimum => AtomicRMWOp.FMinimum,
        _ => AtomicRMWOp.Unsupported,
    };
}
