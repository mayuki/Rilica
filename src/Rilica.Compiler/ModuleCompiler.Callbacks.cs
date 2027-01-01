using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

// The classes Callbacks and FunctionPointers: what the program's caller passes to it for a pointer to a function, a method
// of its own or a function that the program exports.
internal sealed partial class ModuleCompiler
{
    private readonly List<(MethodDef Method, FunctionSignature Signature)> _creates = [];
    private MethodDef? _freeCallback;
    private int _callbackSlots;

    // The exported functions that have a pointer, and the entries of the table for those whose address the C code does not take
    private readonly List<(FunctionTarget Target, MethodDef Method)> _functionPointers = [];
    private readonly Dictionary<FunctionTarget, int> _exportEntries = [];

    private void CheckCallbackSlots()
    {
        if (Options.CallbackSlots is < 0)
        {
            throw new CompileException($"a program cannot have {Options.CallbackSlots} callbacks");
        }

        if (Options.CallbackSlots is > 0 && Options.Host == HostKind.Rulidot)
        {
            throw new CompileException("an assembly for Rulidot's host has no callbacks: its function table is the host's");
        }
    }

    /// <summary>
    /// Declares what gives the program's caller pointers to functions, where the program calls something through one: by
    /// default if its pointers are addresses of the host, and otherwise if callbacks are asked for.
    /// </summary>
    private void DefineFunctionPointers()
    {
        if (IsHosted)
        {
            // (its caller is its host alone, which calls nothing but its start)
            return;
        }

        int slots = Options.CallbackSlots ?? (UsesHostAddresses && Options.Main is null ? CompilerOptions.DefaultCallbackSlots : 0);
        if (slots == 0 && !UsesHostAddresses)
        {
            return;
        }

        var calls = CallsThroughPointers();
        if (DefineCallbackTypes(slots, [.. calls.Where(static call => !call.Type.IsVarArg).Select(static call => call.Signature)]))
        {
            _callbackSlots = slots;
        }

        DefineCallbacks(slots, calls);
        DefineExportPointers(calls);
    }

    /// <summary>
    /// Declares <c>Callbacks</c>: for each type of the program's calls through pointers a <c>Create</c> that takes a
    /// method of that type, so that whoever writes <c>Create(&amp;Method)</c> learns from the C# compiler whether the
    /// program can call the method at all.
    /// </summary>
    private void DefineCallbacks(int slots, List<(FunctionType Type, FunctionSignature Signature)> calls)
    {
        if (slots == 0 || CreatedTypes(calls) is not { Count: > 0 } types)
        {
            return;
        }

        _callbackSlots = slots;
        var callbacks = Writer.DefineType(_namespace, "Callbacks", StaticClass, ObjectType);
        MethodDef Define(string name, SigType returns, SigType parameter)
        {
            var method = DefinePublic(name, returns, parameter);
            callbacks.Methods.Add(method);
            return method;
        }

        foreach (var (signature, method) in types)
        {
            _creates.Add((Define("Create", PassedPointer, SigType.FunctionPointer(method)), signature));
        }

        _freeCallback = Define("Free", SigType.Void, PassedPointer);
    }

    /// <summary>
    /// Declares <c>FunctionPointers</c>: for each exported function a method of its name that returns the pointer the
    /// program calls it by. It is the one the function has where the C code takes its address, and otherwise that of an
    /// entry of the table which is only for it. A function of a type that the program calls nothing by has none: what it
    /// is passed for could not call it.
    /// </summary>
    private void DefineExportPointers(List<(FunctionType Type, FunctionSignature Signature)> calls)
    {
        var called = calls.Select(static call => call.Signature).ToHashSet();
        foreach (var (export, _) in _exportMethods)
        {
            var (target, signature) = (export.Function, Lower(export.Function.Type));
            if (IsStart(export) || IsMain(export) || ReferenceEquals(signature, s_noSignature) || !called.Contains(signature))
            {
                continue;
            }

            _functionPointers.Add((target, DefinePublic(export.Name, PassedPointer)));
            if (target.TableIndex == 0)
            {
                _exportEntries.TryAdd(target, Program.Table.Count + _exportEntries.Count);
            }
        }

        if (_functionPointers.Count > 0)
        {
            var pointers = Writer.DefineType(_namespace, "FunctionPointers", StaticClass, ObjectType);
            pointers.Methods.AddRange(_functionPointers.Select(static pointer => pointer.Method));
        }
    }

    /// <summary>What a pointer to a function is to the program's caller.</summary>
    private SigType PassedPointer => UsesHostAddresses ? s_pointer : Sig(PointerType);

    private MethodDef DefinePublic(string name, SigType returns, params SigType[] parameters) => new()
    {
        Name = name,
        Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
        Signature = Signature.Method(returns, HasStateArgument ? [.. parameters, StateSig] : parameters),
    };

    /// <summary>The types that the program calls through pointers, as they come.</summary>
    private List<(FunctionType Type, FunctionSignature Signature)> CallsThroughPointers()
    {
        var calls = new List<(FunctionType, FunctionSignature)>();
        foreach (var function in DefinedFunctions())
        {
            foreach (var call in function.Function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                // (a type that is not compiled is reported when the function is, and has no signature here)
                if (IsCallThroughPointer(call) && Lower(call.FunctionType) is var signature && !ReferenceEquals(signature, s_noSignature))
                {
                    calls.Add((call.FunctionType, signature));
                }
            }
        }

        return calls;
    }

    /// <summary>
    /// The types of the calls, each once, with the signature that a method of the caller's has for it: that of an
    /// export, whose pointers are pointers where they are addresses of the host. The program's own call has numbers of 64
    /// bits in their place, which are passed as pointers are on every machine of 64 bits.
    /// </summary>
    private List<(FunctionSignature Signature, byte[] Method)> CreatedTypes(List<(FunctionType Type, FunctionSignature Signature)> calls)
    {
        var types = new List<(FunctionSignature, byte[])>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (type, signature) in calls)
        {
            // (the further arguments of a variadic function are in a buffer of the program's own shape)
            byte[] method = UsesHostAddresses ? PointerSignature(type) : MethodSignature(signature);
            if (!type.IsVarArg && seen.Add(Convert.ToHexString(method)))
            {
                types.Add((signature, method));
            }
        }

        return types;
    }

    /// <summary>Whether a call is of whatever function a value points to, and not of one that is known by its name.</summary>
    private bool IsCallThroughPointer(CallInst call) => call.Callee switch
    {
        InlineAsm or Function => false,
        GlobalAlias alias => Program.ResolveFunction(alias) is null,
        _ => true,
    };

    private void EmitFunctionPointers(MethodDef initialize)
    {
        foreach (var (method, signature) in _creates)
        {
            var il = BeginInitialized(initialize);
            LoadState(il, FunctionsField, arguments: 1);
            il.LoadArgument(0);
            il.LoadConstant(TypeIdInTable(signature));
            il.EmitToken(
                ILOpCode.Callvirt,
                Writer.GetMemberReference(TableType, "CreateCallback", Signature.Method(SigType.Int64, [SigType.NativeInt, SigType.Int32], hasThis: true)),
                3,
                1);
            if (UsesHostAddresses || PointerType == CilType.I4)
            {
                il.Emit(UsesHostAddresses ? ILOpCode.Conv_u : ILOpCode.Conv_i4);
            }

            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }

        if (_freeCallback is not null)
        {
            var il = BeginInitialized(initialize);
            LoadState(il, FunctionsField, arguments: 1);
            il.LoadArgument(0);
            il.Emit(UsesHostAddresses ? ILOpCode.Conv_u8 : ILOpCode.Conv_i8);
            il.EmitToken(
                ILOpCode.Callvirt, Writer.GetMemberReference(TableType, "RemoveCallback", Signature.Method(SigType.Void, [SigType.Int64], hasThis: true)), 2, 0);
            il.Emit(ILOpCode.Ret);
            _freeCallback.Body = il.Assemble();
        }

        foreach (var (target, method) in _functionPointers)
        {
            // An entry that is only for the caller is written when it asks, and by each time it does: what nobody asks
            // for is no reason to keep a function, for whoever trims the assembly, nor work at the start
            var il = BeginInitialized(initialize);
            int index = target.TableIndex;
            if (_exportEntries.TryGetValue(target, out int entry))
            {
                index = entry;
                LoadState(il, FunctionsField, arguments: 0);
                EmitSetEntry(il, SetOfTable(), index, target, target is DefinedFunction defined ? MethodToken(defined) : ImportToken((ImportedFunction)target));
            }

            if (UsesHostAddresses)
            {
                LoadState(il, MemoryField, arguments: 0);
                il.LoadConstant(Program.PointerToEntry(index));
                il.Emit(ILOpCode.Conv_i);
                il.Emit(ILOpCode.Add);
            }
            else
            {
                il.LoadConstant(index);
                if (PointerType != CilType.I4)
                {
                    il.Emit(ILOpCode.Conv_i8);
                }
            }

            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }
    }

    /// <summary>
    /// Begins a method for the program's caller: that of a program that initializes itself does so first, since a callback is
    /// often made before the first call of an export, to be an argument of that.
    /// </summary>
    private ILBuilder BeginInitialized(MethodDef initialize)
    {
        var il = new ILBuilder();
        if (InitializesItself)
        {
            il.EmitToken(ILOpCode.Call, initialize.Token, 0, 0);
        }

        return il;
    }

    /// <summary>Pushes a field of the state in a method for the program's caller.</summary>
    /// <param name="arguments">The number of the method's arguments, after which the state is where that is an object.</param>
    private void LoadState(ILBuilder il, FieldDef field, int arguments)
    {
        if (HasStateArgument)
        {
            il.LoadArgument(arguments);
            il.EmitToken(ILOpCode.Ldfld, field.Token, 1, 1);
        }
        else
        {
            il.EmitToken(ILOpCode.Ldsfld, field.Token, 0, 1);
        }
    }
}
