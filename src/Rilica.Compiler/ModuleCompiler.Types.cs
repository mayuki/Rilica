using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Rilica.Compiler.Emit;
using Rilica.Compiler.Types;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

// The types of C that the exports of a library have where a description of its headers is given (CompilerOptions.Types).
internal sealed partial class ModuleCompiler
{
    /// <summary>The exports whose methods have the types of the description, by their names.</summary>
    private readonly Dictionary<string, DescribedFunction> _typedExports = new(StringComparer.Ordinal);

    /// <summary>The types that are made of those of the description, by the names that they have there.</summary>
    private readonly Dictionary<string, TypeDef> _describedTypes = new(StringComparer.Ordinal);

    /// <summary>The types that stand for arrays in C#, of which a field or a pointer has one.</summary>
    private readonly Dictionary<CType.Array, TypeDef> _arrayTypes = [];

    /// <summary>What the headers say of the program (<see cref="CompilerOptions.Types"/>), without the fields of the types that are to have none.</summary>
    private TypeDescription? _description;

    private void CheckTypes()
    {
        if (Options.Types is not { } types)
        {
            return;
        }

        string? refused =
            !UsesHostAddresses ? "whose pointers are addresses of the host" :
            HasStateArgument || IsHosted ? "whose state is in static fields" :
            Options.Main is not null ? "that others call, and not for one that starts by itself" :
            null;
        if (refused is not null)
        {
            throw new CompileException($"the types of C headers are for a library {refused}");
        }

        if (ProgramTargets.Of(types.Target) != Program.Target || Program.Target != ProgramTarget.AArch64Linux)
        {
            throw new CompileException(
                Program.Target != ProgramTarget.AArch64Linux
                    ? "the types of C headers are for a library for Linux on AArch64"
                    : $"{types.Name} is for {types.Target}, and the program is for Linux on AArch64");
        }

        types.Check();
        if (Options.Untyped.FirstOrDefault(name =>
            !types.Functions.ContainsKey(name) && !types.Variables.ContainsKey(name) && !types.Skipped.ContainsKey(name) &&
            types.Types.GetValueOrDefault(name) is not (DescribedRecord or DescribedOpaque)) is { } unknown)
        {
            throw new CompileException($"{types.Name} has no function, variable, structure or union '{unknown}', which was to be left without types");
        }

        _description = types.WithoutFieldsOf(Options.Untyped);
    }

    // ---- The names ----

    /// <summary>
    /// The names of the types that the compiler adds to a library's namespace, or may add. Those of the classes that have the
    /// functions (<c>F0</c>) and of the types of frames (<c>Frame64</c>) end in a number, and are not known before the functions are
    /// compiled: <see cref="IsNameOfCompiler"/> knows them by their form.
    /// </summary>
    private static readonly HashSet<string> s_namesOfCompiler = new(StringComparer.Ordinal)
    {
        "Callbacks", "Constants", "Data", "DataImage", "DataRelocations", "Exports", "FunctionPointers", "Imports", "Module", "Program", "Start", "State",
        NameOfVariableArgument,
    };

    /// <summary>Whether a type of C cannot have a name in the assembly, because one of the compiler's own has it or may have it.</summary>
    internal static bool IsNameOfCompiler(string name)
    {
        return s_namesOfCompiler.Contains(name) || IsNumbered("F") || IsNumbered("Frame");

        bool IsNumbered(string prefix) =>
            name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal) && name.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>The names that types of the description have in the assembly: their own, and with <c>_</c> after it where that is taken.</summary>
    private readonly HashSet<string> _namesOfTypes = new(StringComparer.Ordinal);

    private string TakeNameOfType(string name)
    {
        while (IsNameOfCompiler(name) || !_namesOfTypes.Add(name))
        {
            name += "_";
        }

        return name;
    }

    // ---- The types ----

    /// <summary>
    /// Declares the structures, unions and enumerations of the description, in the namespace itself and under their names of C, and a class
    /// with its constants. The layout is the one that the C compiler gave: the runtime computes none.
    /// </summary>
    private void DefineDescribedTypes()
    {
        if (_description is not { } types)
        {
            return;
        }

        // (a type that has to have another name than its own takes none that is a type's own)
        foreach (var (name, type) in types.Types.OrderBy(static type => IsNameOfCompiler(type.Key)))
        {
            _describedTypes[name] = DefineDescribedType(TakeNameOfType(name), type);
        }

        // (a field can be of any of them, so that they all have to be there first)
        foreach (var (name, type) in types.Types)
        {
            if (type is DescribedRecord record)
            {
                _describedTypes[name].Fields.AddRange(record.Fields.Select(field => new FieldDef
                {
                    Name = field.Name,
                    Attributes = FieldAttributes.Public,
                    Signature = Signature.Field(Sig(field.Type)),
                    Offset = (int)field.Offset,
                }));
            }
        }

        if (types.Constants.Count > 0)
        {
            // (not in Exports: `using static` of this class brings the constants alone)
            Writer.DefineType(_namespace, "Constants", StaticClass, ObjectType).Fields.AddRange(
                types.Constants.Select(static constant => Literal(constant.Key, SigOfConstant(constant.Value.Value), constant.Value.Value)));
        }

        // What the types are of, for whoever compares two assemblies: only facts, and nothing of where the headers were or how they were read
        Writer.AddAssemblyMetadata(_systemRuntime, "Rilica.Types", $"sha256:{Convert.ToHexStringLower(SHA256.HashData((types with { Source = null }).ToJson()))}");
    }

    private static SigType SigOfConstant(object value) => value switch
    {
        int => SigType.Int32,
        uint => SigType.UInt32,
        long => SigType.Int64,
        ulong => SigType.UInt64,
        double => SigType.Double,
        string => SigType.String,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private TypeDef DefineDescribedType(string name, DescribedType type)
    {
        if (type is DescribedEnum enumeration)
        {
            const string NameOfValue = "value__";
            var defined = Writer.DefineType(
                _namespace, name, TypeAttributes.Public | TypeAttributes.Sealed, Writer.GetTypeReference(_systemRuntime, "System", "Enum"));
            defined.Fields.Add(new FieldDef
            {
                Name = NameOfValue,
                Attributes = FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName,
                Signature = Signature.Field(Sig(enumeration.Type)),
            });
            foreach (var (member, value) in enumeration.Members)
            {
                defined.Fields.Add(Literal(member == NameOfValue ? NameOfValue + "_" : member, SigType.ValueType(defined.Handle), ValueOf(enumeration.Type, value)));
            }

            return defined;
        }

        // (a type without fields is as large as one of C#, which has a size of 1 there. It is only pointed to)
        var valueType = Writer.GetTypeReference(_systemRuntime, "System", "ValueType");
        const TypeAttributes Attributes = TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit;
        if (type is DescribedFunctionType)
        {
            return Writer.DefineType(_namespace, name, Attributes | TypeAttributes.SequentialLayout, valueType);
        }

        return type is DescribedRecord { Size: > 0 } record
            ? Writer.DefineType(_namespace, name, Attributes | TypeAttributes.ExplicitLayout, valueType, (int)record.Size, (int)Math.Min(record.Align, 128))
            : Writer.DefineType(_namespace, name, Attributes | TypeAttributes.SequentialLayout, valueType, layoutSize: 1, layoutPack: 0);
    }

    /// <summary>
    /// The type that is an array in C#: <c>[InlineArray(64)] struct InlineArray64_byte</c>, whose elements C# reads by an index and as a span.
    /// A buffer of fixed size (<c>fixed byte message[64]</c>) can have numbers only as its elements.
    /// </summary>
    private TypeDef ArrayTypeOf(CType.Array array)
    {
        if (!_arrayTypes.TryGetValue(array, out var defined))
        {
            var element = Sig(array.Element);
            const TypeAttributes Attributes = TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit;
            _arrayTypes[array] = defined = Writer.DefineType(
                _namespace, TakeNameOfType($"InlineArray{array.Count}_{NameOf(array.Element)}"), Attributes, Writer.GetTypeReference(_systemRuntime, "System", "ValueType"));
            defined.Fields.Add(new FieldDef { Name = "Element", Attributes = FieldAttributes.Public, Signature = Signature.Field(element) });
            Writer.MakeInlineArray(_systemRuntime, defined, array.Count);
        }

        return defined;

        string NameOf(CType type) => type switch
        {
            CType.Basic { Type: var basic } => s_namesInCSharp[basic],
            CType.Named { Name: var name } => _describedTypes[name].Name,
            CType.Array inner => ArrayTypeOf(inner).Name,

            // (of a pointer to an array that has no type, as Sig has it)
            CType.Pointer { Element: CType.Array inner } when !HasType(inner) => "void_ptr",
            CType.Pointer { Element: var function } when CallbackTypeOf(type) is not null => NameOf(function),
            CType.Pointer pointer => $"{NameOf(pointer.Element)}_ptr",
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    private static readonly Dictionary<BasicType, string> s_namesInCSharp = new()
    {
        [BasicType.Void] = "void",
        [BasicType.Bool] = "bool",
        [BasicType.I8] = "sbyte",
        [BasicType.U8] = "byte",
        [BasicType.I16] = "short",
        [BasicType.U16] = "ushort",
        [BasicType.I32] = "int",
        [BasicType.U32] = "uint",
        [BasicType.I64] = "long",
        [BasicType.U64] = "ulong",
        [BasicType.F32] = "float",
        [BasicType.F64] = "double",
    };

    /// <summary>
    /// Whether there can be a type for an array that only a pointer points to: its elements have to have a size, and the runtime loads none
    /// that is larger than its fields can be. (The arrays of fields are looked at by <see cref="TypeDescription.Check"/>.)
    /// </summary>
    private bool HasType(CType.Array array) => _description!.SizeOf(array) is > 0 and <= TypeDescription.LargestField;

    /// <summary>A value of an integer as the type that the metadata has for a constant of it.</summary>
    private static object ValueOf(BasicType type, Int128 value) => type switch
    {
        BasicType.I8 => (sbyte)value,
        BasicType.U8 => (byte)value,
        BasicType.I16 => (short)value,
        BasicType.U16 => (ushort)value,
        BasicType.I32 => (int)value,
        BasicType.U32 => (uint)value,
        BasicType.I64 => (long)value,
        BasicType.U64 => (ulong)value,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    private static SigType Sig(BasicType type) => type switch
    {
        BasicType.Bool => SigType.Boolean,
        BasicType.I8 => SigType.Int8,
        BasicType.U8 => SigType.UInt8,
        BasicType.I16 => SigType.Int16,
        BasicType.U16 => SigType.UInt16,
        BasicType.I32 => SigType.Int32,
        BasicType.U32 => SigType.UInt32,
        BasicType.I64 => SigType.Int64,
        BasicType.U64 => SigType.UInt64,
        BasicType.F32 => SigType.Single,
        BasicType.F64 => SigType.Double,
        _ => SigType.Void,
    };

    /// <summary>A type of C in a signature.</summary>
    private SigType Sig(CType type) => type switch
    {
        CType.Basic basic => Sig(basic.Type),
        CType.Named named => SigType.ValueType(_describedTypes[named.Name].Handle),
        CType.Array array => SigType.ValueType(ArrayTypeOf(array).Handle),
        CType.Pointer { Element: CType.Array array } when !HasType(array) => s_pointer,
        CType.Pointer { Element: CType.Named named } when CallbackTypeOf(type) is not null => Sig(named),
        CType.Pointer pointer => SigType.Pointer(Sig(pointer.Element)),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    // ---- The exports ----

    /// <summary>
    /// Finds the exports that the description has, and looks at whether it says the same of each as the program. What the two
    /// can disagree about is the number of the arguments, the width of integers, what is a pointer, an integer or a floating-point
    /// number, and the size of a variable: the IR has no more of a type than that.
    /// </summary>
    private void FindTypedExports()
    {
        if (_description is not { } types)
        {
            return;
        }

        var exports = Program.FunctionExports.Where(export => !IsStart(export)).DistinctBy(static export => export.Name).ToList();
        if (exports.Count > 0 && !exports.Exists(export => types.Functions.ContainsKey(export.Name) || types.Skipped.ContainsKey(export.Name)))
        {
            string none = exports.Count == 1 ? $"the exported function '{exports[0].Name}' is not declared" : $"none of the {exports.Count} exported functions is declared";
            throw new CompileException(
                $"{none} in {types.Name}\n  note: the header may be another library's, or its declarations may need options of the C compiler (-D)")
            {
                TypesError = TypesError.NothingDeclared,
            };
        }

        var disagreements = new List<string>();
        var reasons = new Dictionary<string, string>(types.Skipped, StringComparer.Ordinal);
        foreach (var export in exports)
        {
            if (Options.Untyped.Contains(export.Name) || !types.Functions.TryGetValue(export.Name, out var function))
            {
                continue;
            }

            string? reason = ReasonForNoTypes(function, export.Target);
            if (StructureWithoutBytes(function) is null && DisagreementOf(function, export.Target) is { } disagreement)
            {
                disagreements.Add($"the header and the compiled code disagree about '{export.Name}':\n  {disagreement}");
            }
            else if (reason is not null)
            {
                reasons.Add(export.Name, reason);
            }
            else
            {
                _typedExports.Add(export.Name, function);
            }
        }

        foreach (var export in Program.AddressExports)
        {
            if (!Options.Untyped.Contains(export.Name) && types.Variables.TryGetValue(export.Name, out var type) && !HasSizeOf(export, type))
            {
                disagreements.Add(
                    $"the header and the compiled code disagree about '{export.Name}':\n  it is {type} ({types.SizeOf(type)} bytes) in {types.Name}, and has {export.Size} bytes in the program");
            }
        }

        disagreements.AddRange(DisagreementsOfRecords(types));
        if (disagreements.Count > 0)
        {
            const int Told = 10;
            var text = new StringBuilder().AppendJoin('\n', disagreements.Take(Told));
            if (disagreements.Count > Told)
            {
                text.Append($"\nand about {disagreements.Count - Told} more");
            }

            throw new CompileException(text.Append("\n  note: the header may have been read with other options than the program was compiled with (-D, -I)").ToString())
            {
                TypesError = TypesError.Disagreement,
            };
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var without = exports.Where(export => !_typedExports.ContainsKey(export.Name))
                .Select(export => (export.Name, Reason:
                    Options.Untyped.Contains(export.Name) ? "as was asked for" :
                    reasons.GetValueOrDefault(export.Name) ?? "it is not declared there"))
                .GroupBy(static export => export.Reason, static export => export.Name).ToList();
            _logger.LogInformation(
                "{Typed} of the {All} exported functions have the types of {Description}{Without}", _typedExports.Count, exports.Count, types.Name,
                string.Concat(without.Select(static group => $"; {string.Join(", ", group)}: {group.Key}")));
        }
    }

    /// <summary>Finds the structures and unions of the description that are others in the program, where that has debug information.</summary>
    private List<string> DisagreementsOfRecords(TypeDescription types)
    {
        var records = types.Types.Where(static type => type.Value is DescribedRecord).Select(static type => (Name: type.Key, Record: (DescribedRecord)type.Value)).ToList();
        if (!Program.Modules.Any(static module => module.Records is not null))
        {
            if (records.Count > 0)
            {
                _logger.LogInformation("The structures and unions of {Description} are not compared with the program, which has no debug information (-g)", types.Name);
            }

            return [];
        }

        var layouts = Program.Modules.SelectMany(static module => module.Records ?? []).ToLookup(static layout => (layout.Name, layout.IsTypedef));
        int found = 0;
        var disagreements = new List<string>();
        foreach (var (name, record) in records)
        {
            // (a type without either name can only be compared as a part of the one that has it)
            List<RecordLayout> named =
            [
                .. record.Tag is { } tag ? layouts[(tag, false)] : [],
                .. record.Typedef is { } typedef ? layouts[(typedef, true)] : [],
            ];
            if (named.Count == 0)
            {
                continue;
            }

            found++;
            if (RecordComparison.DifferenceOf(record, named, types) is { } difference)
            {
                string declared = record.Tag is null || record.Tag == name ? "" : $" ({(record.IsUnion ? "union" : "struct")} {record.Tag})";
                disagreements.Add($"the header and the compiled code disagree about '{name}'{declared}:{difference}");
            }
        }

        if (disagreements.Count == 0 && records.Count > 0)
        {
            _logger.LogInformation(
                "The program's debug information has {Found} of the {All} structures and unions of {Description}, with the same sizes and offsets", found, records.Count, types.Name);
        }

        return disagreements;
    }

    /// <summary>Whether a variable of the program has as many bytes as one of its type, which is all that the program says of it.</summary>
    private bool HasSizeOf(AddressExport export, CType type)
    {
        // (the header need not say how large it is: extern struct hidden instance; extern const char version[];)
        long size = _description!.SizeOf(type);
        return export.Size is not { } compiled || size == 0 || compiled == size ||

            // The array without a length at the end of a structure has its elements after the structure
            (compiled > size && type is CType.Named);
    }

    /// <summary>What the description says of a function that the function of the program is not, or null if they agree.</summary>
    private string? DisagreementOf(DescribedFunction function, FunctionTarget target)
    {
        string name = _description!.Name;
        var compiled = target.Type;
        if (function.IsVariadic != compiled.IsVarArg)
        {
            return function.IsVariadic
                ? $"it takes variable arguments in {name}, and none in the program"
                : $"it takes variable arguments in the program, and none in {name}";
        }

        // (the address for a large result is no parameter in C)
        var resultByAddress = ResultByAddress(target);
        var parameters = compiled.Params.AsSpan(resultByAddress is null ? 0 : 1);
        if (function.Parameters.Count != parameters.Length)
        {
            return $"it has {Count(function.Parameters.Count)} in {name}, and {parameters.Length} in the program";
        }

        if (IsStructure(function.Returns) ? FormOfResult(target, _description.SizeOf(function.Returns)) == StructureForm.Contradiction : resultByAddress is not null || !Agree(function.Returns, compiled.Return))
        {
            return $"the result is {Written(function.Returns)} in {name}, and {(resultByAddress is null ? compiled.Return : $"a structure of {resultByAddress.Size} bytes")} in the program";
        }

        for (int i = 0; i < parameters.Length; i++)
        {
            var parameter = function.Parameters[i];
            if (IsStructure(parameter.Type) ? FormOfArgument(parameters[i], parameter.Type) == StructureForm.Contradiction : !Agree(parameter.Type, parameters[i]))
            {
                string type = parameter.Declared is not { } declared ? Written(parameter.Type) :
                    IsStructure(parameter.Type) ? $"'{declared}' ({_description.SizeOf(parameter.Type)} bytes)" :
                    $"'{declared}' ({Written(parameter.Type)})";
                return $"parameter {i + 1} '{parameter.Name}' is {type} in {name}, and {parameters[i]} in the program";
            }
        }

        return null;

        static string Count(int parameters) => parameters == 1 ? "1 parameter" : $"{parameters} parameters";

        // (of an enumeration, what a value is, and of a structure, its size: the program knows nothing of the rest)
        string Written(CType type) =>
            IsStructure(type) ? $"{type} ({_description.SizeOf(type)} bytes)" :
            IntegerOf(type) is { } integer && type is CType.Named ? $"{type} ({new CType.Basic(integer)})" :
            $"{type}";
    }

    private BasicType? IntegerOf(CType type) => type switch
    {
        CType.Basic basic => basic.Type,
        CType.Named { Name: var name } when _description!.Types[name] is DescribedEnum enumeration => enumeration.Type,
        _ => null,
    };

    private bool Agree(CType type, IRType compiled) => type is CType.Pointer
        ? compiled is PointerType
        : IntegerOf(type) switch
        {
            BasicType.Void => compiled is VoidType,
            BasicType.Bool => compiled is IntType { Bits: 1 },
            BasicType.U8 when type is CType.Named && compiled is IntType { Bits: 1 } => true, // (enum truth : _Bool)
            BasicType.I8 or BasicType.U8 => compiled is IntType { Bits: 8 },
            BasicType.I16 or BasicType.U16 => compiled is IntType { Bits: 16 },
            BasicType.I32 or BasicType.U32 => compiled is IntType { Bits: 32 },
            BasicType.I64 or BasicType.U64 => compiled is IntType { Bits: 64 },
            BasicType.F32 => compiled is FloatType { Bits: 32 },
            BasicType.F64 => compiled is FloatType { Bits: 64 },
            _ => false,
        };

    /// <summary>
    /// What the method of an exported variable returns: a pointer to the variable, or to the first element of an array, as the name of an
    /// array is in C.
    /// </summary>
    private SigType PointerToVariable(string name) =>
        _description is { } types && !Options.Untyped.Contains(name) && types.Variables.TryGetValue(name, out var type)
            ? Sig(new CType.Pointer(type is CType.Array { Element: var element } ? element : type))
            : s_pointer;

    private byte[] SignatureOf(DescribedFunction function)
    {
        var parameters = function.Parameters.Select(parameter => Sig(parameter.Type)).ToList();
        if (function.IsVariadic)
        {
            parameters.Add(VariableArgumentsSig);
        }

        return Signature.Method(Sig(function.Returns), parameters);
    }

    /// <summary>The names of the parameters, and of the one for the variable arguments.</summary>
    private List<ParameterDef> ParametersOf(DescribedFunction function)
    {
        var parameters = function.Parameters.Select(static parameter => new ParameterDef(parameter.Name)).ToList();
        if (function.IsVariadic)
        {
            string name = "arguments";
            while (parameters.Exists(parameter => parameter.Name == name))
            {
                name += "_";
            }

            parameters.Add(VariableArgumentsParameter(name));
        }

        return parameters;
    }

    /// <summary>Makes of what the program's function returned, which is on the stack, a value of the type: the upper bits of a narrow integer are any.</summary>
    /// <param name="addLocal">Gives the method a local.</param>
    private void EmitResult(ILBuilder il, CType type, IRType compiled, Func<SigType, int> addLocal)
    {
        if (compiled is IntType { Bits: 1 })
        {
            // (of a bool, only this bit has a value inside of the program)
            il.LoadConstant(1);
            il.Emit(ILOpCode.And);
            return;
        }

        ILOpCode? conversion = type is CType.Pointer ? ILOpCode.Conv_u : IntegerOf(type) switch
        {
            BasicType.I8 => ILOpCode.Conv_i1,
            BasicType.U8 => ILOpCode.Conv_u1,
            BasicType.I16 => ILOpCode.Conv_i2,
            BasicType.U16 => ILOpCode.Conv_u2,
            _ => null,
        };
        if (conversion is { } narrow)
        {
            il.Emit(narrow);
        }

        if (CallbackTypeOf(type) is { } callback)
        {
            // (what the program returns is what it is: the structure is its pointer, and not one that its constructor looks at)
            int pointer = addLocal(s_pointer);
            il.StoreLocal(pointer);
            il.LoadLocalAddress(pointer);
            il.EmitToken(ILOpCode.Ldobj, MetadataTokens.GetToken(_describedTypes[callback].Handle), 1, 1);
        }
    }
}
