using System.Reflection;
using System.Reflection.Metadata;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

// Calls of a function whose type is not known (rilica.call.by.registers).
//
// A call through a pointer of a function of another type is a trap, as in WebAssembly. A machine knows no types: the
// caller puts the arguments into registers, and the callee takes what it has parameters for. There is a place where
// nearly every program relies on that, the function of a thread, which often returns nothing or takes nothing, and a
// C library that calls it has no way to ask. So for it there is a method for each type of such a call, with a case for
// each type of function in the table. An ordinary call is not made like this: a second way out of its check that is no
// trap costs all of them some time (measured with qsort: 10%), since the JIT takes both ways for as likely.
internal sealed partial class ModuleCompiler
{
    /// <summary>How many arguments of a kind the registers have room for: integers, and numbers of floating point and vectors.</summary>
    private const int RegistersOfAKind = 8;

    /// <summary>The methods of such calls, by the types of the calls: the pointer is the first parameter of each.</summary>
    private readonly Dictionary<string, (FunctionSignature Signature, MethodDef Method)> _callsByRegisters = new(StringComparer.Ordinal);

    /// <summary>The types that the functions of the table have, by their numbers.</summary>
    private readonly SortedDictionary<int, FunctionSignature> _tableTypes = [];

    /// <summary>The number of the type of a function that is put into the table.</summary>
    private int TypeIdInTable(FunctionSignature signature)
    {
        int id = TypeId(signature);
        if (!signature.TakesRegisters)
        {
            _tableTypes[id] = signature;
        }

        return id;
    }

    public int CallByRegistersToken(FunctionSignature signature)
    {
        NoteHelperCall();
        return _callsByRegisters[signature.Key].Method.Token;
    }

    private void DefineCallsByRegisters(TypeDef module)
    {
        foreach (var call in DefinedFunctions().SelectMany(static f => f.Function.Blocks).SelectMany(static block => block.Instructions).OfType<CallInst>())
        {
            if (call.Callee is not Function { IsCallByRegisters: true })
            {
                continue;
            }

            var signature = Lower(call.FunctionType);
            if (call.FunctionType.IsVarArg || signature.Parameters.Length == 0 || signature.Parameters[0] != PointerType)
            {
                throw new CompileException($"'{call.Callee.Name}' takes a pointer to a function and the arguments for it");
            }

            if (_callsByRegisters.ContainsKey(signature.Key))
            {
                continue;
            }

            var method = new MethodDef
            {
                Name = _callsByRegisters.Count == 0 ? "CallByRegisters" : $"CallByRegisters{_callsByRegisters.Count}",
                Attributes = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = MethodSignature(signature),
            };
            module.Methods.Add(method);
            _callsByRegisters.Add(signature.Key, (signature, method));
        }
    }

    /// <summary>Emits the methods, once it is known which types the functions of the table have.</summary>
    private void EmitCallsByRegisters()
    {
        foreach (var (signature, method) in _callsByRegisters.Values)
        {
            EmitCallByRegisters(signature, method);
        }
    }

    private void EmitCallByRegisters(FunctionSignature call, MethodDef method)
    {
        var il = new ILBuilder();
        var fail = il.DefineLabel();
        var types = new SortedDictionary<int, (FunctionSignature Signature, int?[] Arguments, ILLabel Label)>();
        foreach (var (id, signature) in _tableTypes)
        {
            if (ArgumentsFor(call, signature) is { } arguments)
            {
                types.Add(id, (signature, arguments, il.DefineLabel()));
            }
        }

        // (local 0 is the function's entry of the table)
        if (UsesHostAddresses)
        {
            // (whoever calls so has no type to go by, and may be told what is wrong: it is no call that has to be fast)
            LoadTable();
            il.Emit(ILOpCode.Conv_u8);
            LoadNumber();
            il.Emit(ILOpCode.Sub);
            il.LoadConstant((long)LinkedProgram.TableEntrySize);
            il.Emit(ILOpCode.Sub);
            il.LoadConstant((long)TableSize * LinkedProgram.TableEntrySize);
            il.Branch(ILOpCode.Bge_un, fail);
            LoadNumber();
            il.LoadConstant(LinkedProgram.TableEntrySize - 1L);
            il.Emit(ILOpCode.And);
            il.Branch(ILOpCode.Brtrue, fail);
            LoadNumber();
            il.Emit(ILOpCode.Conv_u);
        }
        else
        {
            LoadNumber();
            il.LoadConstant((long)TableSize);
            il.Branch(ILOpCode.Bge_un, fail);
            LoadTable();
            LoadNumber();
            il.Emit(ILOpCode.Conv_u);
            il.LoadConstant(4);
            il.Emit(ILOpCode.Shl);
            il.Emit(ILOpCode.Add);
        }

        il.StoreLocal(0);
        il.LoadLocal(0);
        il.LoadConstant(8);
        il.Emit(ILOpCode.Add);
        il.Emit(ILOpCode.Ldind_i4);
        if (UsesHostAddresses)
        {
            // (which of the types it is: what is below the shift is above all of them after it, for a number that is of none)
            il.LoadConstant(FirstTypeOfEntry);
            il.Emit(ILOpCode.Sub);
            il.StoreLocal(1);
            il.LoadLocal(1);
            il.LoadConstant(TypeOfEntryShift);
            il.Emit(ILOpCode.Shr_un);
            il.LoadLocal(1);
            il.LoadConstant(32 - TypeOfEntryShift);
            il.Emit(ILOpCode.Shl);
            il.Emit(ILOpCode.Or);
        }

        var labels = types.ToDictionary(type => UsesHostAddresses ? (type.Key - FirstTypeOfEntry) >> TypeOfEntryShift : type.Key, static type => type.Value.Label);
        il.Switch([.. Enumerable.Range(0, labels.Keys.DefaultIfEmpty(0).Max() + 1).Select(id => labels.GetValueOrDefault(id, fail))]);

        il.MarkLabel(fail);
        LoadNumber();
        LoadTable();
        il.LoadConstant(TableSize);
        il.LoadConstant(TypeId(new FunctionSignature(call.Return, call.Parameters[1..])));
        il.EmitToken(ILOpCode.Call, IndirectCallTrapToken, 4, 1);
        il.Emit(ILOpCode.Throw);

        foreach (var (signature, arguments, label) in types.Values)
        {
            il.MarkLabel(label);
            for (int i = 0; i < arguments.Length; i++)
            {
                var type = signature.Parameters[i];
                if (arguments[i] is { } argument)
                {
                    il.LoadArgument(argument);
                    ConvertInteger(il, call.Parameters[argument], type);
                }
                else
                {
                    LoadZero(il, type);
                }
            }

            if (HasStateArgument)
            {
                il.LoadArgument(call.Parameters.Length);
            }

            il.LoadLocal(0);
            il.Emit(ILOpCode.Ldind_i);
            il.EmitToken(ILOpCode.Calli, CalliToken(signature), ArgumentCount(signature) + 1, signature.Return == CilType.Void ? 0 : 1);
            if (signature.Return != CilType.Void && RegisterOf(signature.Return) != RegisterOf(call.Return))
            {
                // (it is in a register where the caller does not look)
                il.Emit(ILOpCode.Pop);
            }

            if (call.Return != CilType.Void)
            {
                if (signature.Return != CilType.Void && RegisterOf(signature.Return) == RegisterOf(call.Return))
                {
                    ConvertInteger(il, signature.Return, call.Return);
                }
                else
                {
                    LoadZero(il, call.Return);
                }
            }

            il.Emit(ILOpCode.Ret);
        }

        method.Body = il.Assemble();
        method.LocalsSignature = Signature.Locals(UsesHostAddresses ? [SigType.NativeInt, SigType.Int32] : [SigType.NativeInt]);
        method.LocalCount = UsesHostAddresses ? 2 : 1;

        void LoadNumber()
        {
            il.LoadArgument(0);
            if (PointerType != CilType.I8)
            {
                il.Emit(ILOpCode.Conv_u8);
            }
        }

        void LoadTable()
        {
            if (HasStateArgument)
            {
                il.LoadArgument(call.Parameters.Length);
                il.EmitToken(ILOpCode.Ldfld, PlaceOfTableField.Token, 1, 1);
            }
            else
            {
                il.EmitToken(ILOpCode.Ldsfld, PlaceOfTableField.Token, 0, 1);
            }
        }
    }

    /// <summary>
    /// Which argument of the call each parameter of a function takes, or null for one that has none; and null for a
    /// function that is not called like this: one that has more parameters than registers, or one that is in two of them, or
    /// that takes a number of floating point as one of another size.
    /// </summary>
    private static int?[]? ArgumentsFor(FunctionSignature call, FunctionSignature function)
    {
        if (function.Return != CilType.Void && RegisterOf(function.Return) is null)
        {
            return null;
        }

        var arguments = new int?[function.Parameters.Length];
        foreach (bool isInteger in (bool[])[true, false])
        {
            // (argument 0 of the call is the pointer)
            var passed = Enumerable.Range(1, call.Parameters.Length - 1).Where(i => RegisterOf(call.Parameters[i]) == isInteger).ToList();
            int number = 0;
            for (int i = 0; i < arguments.Length; i++)
            {
                if (RegisterOf(function.Parameters[i]) is not { } kind || number > RegistersOfAKind)
                {
                    return null;
                }

                if (kind == isInteger)
                {
                    arguments[i] = number < passed.Count ? passed[number] : null;
                    number++;
                    if (number > RegistersOfAKind || (!isInteger && arguments[i] is { } argument && call.Parameters[argument] != function.Parameters[i]))
                    {
                        return null;
                    }
                }
            }
        }

        return arguments;
    }

    /// <summary>Which register an argument is in: true for one of integers, false for one of the others, and null for one that needs two.</summary>
    private static bool? RegisterOf(CilType type) => type switch
    {
        CilType.I4 or CilType.I8 => true,
        CilType.R4 or CilType.R8 => false,
        _ => null,
    };

    /// <summary>Makes an integer one of another width, with zeros above it; another number is what it is.</summary>
    private static void ConvertInteger(ILBuilder il, CilType from, CilType to)
    {
        if (from != to)
        {
            il.Emit(to == CilType.I8 ? ILOpCode.Conv_u8 : ILOpCode.Conv_i4);
        }
    }

    private static void LoadZero(ILBuilder il, CilType type)
    {
        switch (type)
        {
            case CilType.I4:
                il.LoadConstant(0);
                break;
            case CilType.I8:
                il.LoadConstant(0L);
                break;
            case CilType.R4:
                il.LoadConstant(0f);
                break;
            default:
                il.LoadConstant(0d);
                break;
        }
    }
}
