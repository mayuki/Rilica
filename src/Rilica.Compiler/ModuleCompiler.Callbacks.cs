using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

// The class Callbacks: how a method of the program's caller becomes a pointer to a function for the program.
internal sealed partial class ModuleCompiler
{
    private readonly List<(MethodDef Method, FunctionSignature Signature)> _creates = [];
    private MethodDef? _freeCallback;
    private int _callbackSlots;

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
    /// Declares <c>Callbacks</c> where the program calls something through a pointer: for each type of such calls a
    /// <c>Create</c> that takes a method of that type, so that whoever writes <c>Create(&amp;Method)</c> learns from the C#
    /// compiler whether the program can call the method at all.
    /// </summary>
    private void DefineCallbacks()
    {
        int slots = Options.CallbackSlots ?? (UsesHostAddresses ? CompilerOptions.DefaultCallbackSlots : 0);
        if (slots == 0 || CalledTypes() is not { Count: > 0 } types)
        {
            return;
        }

        _callbackSlots = slots;
        var callbacks = Writer.DefineType(_namespace, "Callbacks", StaticClass, ObjectType);
        var pointer = UsesHostAddresses ? s_pointer : Sig(PointerType);
        MethodDef Define(string name, SigType returns, SigType parameter)
        {
            var method = new MethodDef
            {
                Name = name,
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = Signature.Method(returns, HasStateArgument ? [parameter, StateSig] : [parameter]),
            };
            callbacks.Methods.Add(method);
            return method;
        }

        foreach (var (signature, method) in types)
        {
            _creates.Add((Define("Create", pointer, SigType.FunctionPointer(method)), signature));
        }

        _freeCallback = Define("Free", SigType.Void, pointer);
    }

    /// <summary>
    /// The types that the program calls through pointers, each once, with the signature that a method of the caller's has
    /// for it: that of an export, whose pointers are pointers where they are addresses of the host. The program's own
    /// call has numbers of 64 bits in their place, which are passed as pointers are on every machine of 64 bits.
    /// </summary>
    private List<(FunctionSignature Signature, byte[] Method)> CalledTypes()
    {
        var types = new List<(FunctionSignature, byte[])>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in DefinedFunctions())
        {
            foreach (var call in function.Function.Blocks.SelectMany(static block => block.Instructions).OfType<CallInst>())
            {
                // (the further arguments of a variadic function are in a buffer of the program's own shape. A type that
                // is not compiled is reported when the function is, and has no signature here)
                if (IsCallThroughPointer(call) && !call.FunctionType.IsVarArg && Lower(call.FunctionType) is var signature && !ReferenceEquals(signature, s_noSignature))
                {
                    byte[] method = UsesHostAddresses ? PointerSignature(call.FunctionType) : MethodSignature(signature);
                    if (seen.Add(Convert.ToHexString(method)))
                    {
                        types.Add((signature, method));
                    }
                }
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

    private void EmitCallbacks(MethodDef initialize)
    {
        foreach (var (method, signature) in _creates)
        {
            var il = BeginCallback(initialize);
            il.LoadArgument(0);
            il.LoadConstant(TypeId(signature));
            il.EmitToken(
                ILOpCode.Callvirt,
                Writer.GetMemberReference(TableType, "AddCallback", Signature.Method(SigType.Int32, [SigType.NativeInt, SigType.Int32], hasThis: true)),
                3,
                1);
            if (PointerType != CilType.I4)
            {
                il.Emit(UsesHostAddresses ? ILOpCode.Conv_u : ILOpCode.Conv_i8);
            }

            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }

        if (_freeCallback is not null)
        {
            var il = BeginCallback(initialize);
            il.LoadArgument(0);
            il.Emit(UsesHostAddresses ? ILOpCode.Conv_u8 : ILOpCode.Conv_i8);
            il.EmitToken(
                ILOpCode.Callvirt, Writer.GetMemberReference(TableType, "RemoveCallback", Signature.Method(SigType.Void, [SigType.Int64], hasThis: true)), 2, 0);
            il.Emit(ILOpCode.Ret);
            _freeCallback.Body = il.Assemble();
        }
    }

    /// <summary>
    /// Pushes the program's function table: of a program that initializes itself after it did, since a callback is
    /// often made before the first call of an export, to be an argument of that.
    /// </summary>
    private ILBuilder BeginCallback(MethodDef initialize)
    {
        var il = new ILBuilder();
        if (InitializesItself)
        {
            il.EmitToken(ILOpCode.Call, initialize.Token, 0, 0);
        }

        if (HasStateArgument)
        {
            il.LoadArgument(1);
            il.EmitToken(ILOpCode.Ldfld, FunctionsField.Token, 1, 1);
        }
        else
        {
            il.EmitToken(ILOpCode.Ldsfld, FunctionsField.Token, 0, 1);
        }

        return il;
    }
}
