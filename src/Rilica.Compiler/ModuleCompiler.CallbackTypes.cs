using System.Reflection;
using Microsoft.Extensions.Logging;
using Rilica.Compiler.Emit;
using Rilica.Compiler.Types;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

// What a pointer to a function is in C#, where the description names its type: a structure with the pointer, which C# makes of a method
// of the same type (`sqlite3_exec(db, sql, new(&OnRow), user, null)`). It is no function pointer of C#, which could be called: the
// address is that of an entry of the function table, and not that of code.
internal sealed partial class ModuleCompiler
{
    /// <summary>The constructors that take a method, with the field that they write and the type that the program calls the method by.</summary>
    private readonly List<(MethodDef Constructor, FieldDef Pointer, FunctionSignature Signature)> _methodConstructors = [];

    /// <summary>The other members of the types, whose code is made when all of them have their tokens.</summary>
    private readonly List<(MethodDef Method, Action<ILBuilder> Emit)> _membersOfCallbackTypes = [];

    /// <summary>The constructors that take a pointer, by the names of the types in the description.</summary>
    private readonly Dictionary<string, MethodDef> _pointerConstructors = new(StringComparer.Ordinal);

    /// <summary>The name of the type of functions that a type is a pointer to, or null.</summary>
    private string? CallbackTypeOf(CType type) =>
        type is CType.Pointer { Element: CType.Named { Name: var name } } && _description!.Types[name] is DescribedFunctionType ? name : null;

    /// <summary>Declares the members of the types that pointers to functions have.</summary>
    /// <param name="slots">How many callbacks the program has room for.</param>
    /// <param name="called">What the program calls through pointers.</param>
    /// <returns>Whether a method can be given to any.</returns>
    private bool DefineCallbackTypes(int slots, HashSet<FunctionSignature> called)
    {
        if (_description is not { } types)
        {
            return false;
        }

        var functions = types.Types.Where(static type => type.Value is DescribedFunctionType).Select(static type => (Name: type.Key, Type: (DescribedFunctionType)type.Value)).ToList();
        var reasons = new List<(string Name, string Reason)>();
        var notCalled = new List<string>();
        foreach (var (name, function) in functions)
        {
            string? reason = slots == 0 ? "the program has no room for callbacks" : ReasonForNoMethod(function);
            var signature = reason is null ? SignatureInProgram(function) : null;
            DefineCallbackType(name, function, signature);
            if (reason is not null)
            {
                reasons.Add((name, reason));
            }
            else if (!called.Contains(signature!))
            {
                notCalled.Add(name);
            }
        }

        if (functions.Count > 0 && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "C# can give its methods to {Given} of the {All} types of functions of {Description}{Without}", functions.Count - reasons.Count, functions.Count, types.Name,
                string.Concat(reasons.GroupBy(static type => type.Reason, static type => type.Name).Select(static group => $"; {string.Join(", ", group)}: {group.Key}")));
            if (notCalled.Count > 0)
            {
                _logger.LogInformation("The program calls no function of the types {Types}", string.Join(", ", notCalled));
            }
        }

        return reasons.Count < functions.Count;
    }

    private void DefineCallbackType(string name, DescribedFunctionType function, FunctionSignature? signature)
    {
        var type = _describedTypes[name];
        var self = SigType.ValueType(type.Handle);

        // (the exports read it, in C# nobody does)
        var pointer = new FieldDef { Name = "_pointer", Attributes = FieldAttributes.Assembly | FieldAttributes.InitOnly, Signature = Signature.Field(s_pointer) };
        type.Fields.Add(pointer);
        Writer.MakeReadOnly(_systemRuntime, type);

        if (signature is not null)
        {
            var method = SigType.FunctionPointer(Signature.Method(Sig(function.Returns!), [.. function.Parameters.Select(Sig)]));
            var fromMethod = Constructor(method, "method");
            _methodConstructors.Add((fromMethod, pointer, signature));

            // (`null` is a function pointer of C# as well as a pointer, and converts by this one, which is the more specific)
            Operator("op_Implicit", self, [(method, "method")], il =>
            {
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Newobj, fromMethod.Token, 1, 1);
            });
        }

        var fromPointer = _pointerConstructors[name] = Constructor(s_pointer, "pointer");
        _membersOfCallbackTypes.Add((fromPointer, il =>
        {
            il.LoadArgument(0);
            il.LoadArgument(1);
            il.EmitToken(ILOpCode.Stfld, pointer.Token, 2, 0);
        }));
        Operator("op_Implicit", s_pointer, [(self, "callback")], il => LoadPointer(il, 0));
        if (_variableArgument is not null)
        {
            // (C# converts a value once, and not first to a pointer and then to this)
            var fromAny = _conversions.Find(static conversion => conversion.From == BasicType.U64).Method;
            Operator("op_Implicit", VariableArgumentSig, [(self, "callback")], il =>
            {
                LoadPointer(il, 0);
                il.EmitToken(ILOpCode.Call, fromAny.Token, 1, 1);
            });
        }

        Operator("op_Equality", SigType.Boolean, [(self, "left"), (self, "right")], LoadEquality);
        Operator("op_Inequality", SigType.Boolean, [(self, "left"), (self, "right")], il =>
        {
            LoadEquality(il);
            il.LoadConstant(0);
            il.Emit(ILOpCode.Ceq);
        });

        void LoadPointer(ILBuilder il, int argument)
        {
            il.LoadArgumentAddress(argument);
            il.EmitToken(ILOpCode.Ldfld, pointer.Token, 1, 1);
        }

        void LoadEquality(ILBuilder il)
        {
            LoadPointer(il, 0);
            LoadPointer(il, 1);
            il.Emit(ILOpCode.Ceq);
        }

        MethodDef Constructor(SigType from, string parameter)
        {
            var constructor = new MethodDef
            {
                Name = ".ctor",
                Attributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                Signature = Signature.Method(SigType.Void, [from], hasThis: true),
                Parameters = [new ParameterDef(parameter)],
            };
            type.Methods.Add(constructor);
            return constructor;
        }

        void Operator(string operation, SigType returns, (SigType Type, string Name)[] parameters, Action<ILBuilder> emit)
        {
            var method = new MethodDef
            {
                Name = operation,
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                Signature = Signature.Method(returns, [.. parameters.Select(static parameter => parameter.Type)]),
                Parameters = [.. parameters.Select(static parameter => new ParameterDef(parameter.Name))],
            };
            type.Methods.Add(method);
            _membersOfCallbackTypes.Add((method, emit));
        }
    }

    /// <summary>Why a method of C# cannot be called as a function of the type, or null if it can.</summary>
    private string? ReasonForNoMethod(DescribedFunctionType function)
    {
        if (function.Returns is null)
        {
            return function.Problem ?? "nothing is known of it";
        }

        if (function.IsVariadic)
        {
            return "it takes variable arguments";
        }

        // The program passes the words that the calling convention of its target makes of a structure, and .NET passes structures as that
        // of its host does, which is another on Windows
        if (function.Parameters.Prepend(function.Returns).Any(IsStructure))
        {
            return "it takes or returns a structure by value";
        }

        // The program passes 32 bits where a method takes 8 or 16. In a register that is no difference to the method, which reads its part,
        // and in memory there is one on macOS for Arm64, where each argument has only as many bytes as its type
        const int InRegisters = 8;
        int integers = 0;
        for (int i = 0; i < function.Parameters.Count; i++)
        {
            bool isFloatingPoint = function.Parameters[i] is CType.Basic { Type: BasicType.F32 or BasicType.F64 };
            if (!isFloatingPoint && ++integers > InRegisters && _description!.SizeOf(function.Parameters[i]) < 4)
            {
                return $"parameter {i + 1} has less than 32 bits and is passed in memory";
            }
        }

        return null;
    }

    /// <summary>The signature by which the program calls a function of a type: that of a call which the C compiler makes.</summary>
    private FunctionSignature SignatureInProgram(DescribedFunctionType function)
    {
        return Lower(new FunctionType { Return = TypeInProgram(function.Returns!), Params = [.. function.Parameters.Select(TypeInProgram)] });

        IRType TypeInProgram(CType type) => type is CType.Pointer
            ? _pointer
            : IntegerOf(type) switch
            {
                BasicType.Void => new VoidType(),
                BasicType.Bool => new IntType { Bits = 1 },
                BasicType.I8 or BasicType.U8 => new IntType { Bits = 8 },
                BasicType.I16 or BasicType.U16 => new IntType { Bits = 16 },
                BasicType.I32 or BasicType.U32 => new IntType { Bits = 32 },
                BasicType.I64 or BasicType.U64 => new IntType { Bits = 64 },
                BasicType.F32 => new FloatType { Bits = 32 },
                BasicType.F64 => new FloatType { Bits = 64 },
                _ => throw new ArgumentOutOfRangeException(nameof(type)),
            };
    }

    private void EmitCallbackTypes(MethodDef initialize)
    {
        foreach (var (method, emit) in _membersOfCallbackTypes)
        {
            var il = new ILBuilder();
            emit(il);
            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }

        foreach (var (constructor, pointer, signature) in _methodConstructors)
        {
            // (a null pointer needs neither the program nor its table)
            var il = new ILBuilder();
            var end = il.DefineLabel();
            il.LoadArgument(0);
            il.LoadArgument(1);
            il.Emit(ILOpCode.Dup);
            il.Branch(ILOpCode.Brfalse, end);
            il.Emit(ILOpCode.Pop);
            if (InitializesItself)
            {
                il.EmitToken(ILOpCode.Call, initialize.Token, 0, 0);
            }

            LoadState(il, FunctionsField, arguments: 0);
            il.LoadArgument(1);
            il.LoadConstant(TypeIdInTable(signature));
            il.EmitToken(
                ILOpCode.Callvirt,
                Writer.GetMemberReference(TableType, "ShareCallback", Signature.Method(SigType.Int64, [SigType.NativeInt, SigType.Int32], hasThis: true)),
                3,
                1);
            il.Emit(ILOpCode.Conv_u);
            il.MarkLabel(end);
            il.EmitToken(ILOpCode.Stfld, pointer.Token, 2, 0);
            il.Emit(ILOpCode.Ret);
            constructor.Body = il.Assemble();
        }
    }
}
