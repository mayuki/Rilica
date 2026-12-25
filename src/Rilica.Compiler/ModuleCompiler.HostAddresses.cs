using System.Buffers.Binary;
using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;
using TypeReferenceHandle = System.Reflection.Metadata.TypeReferenceHandle;

namespace Rilica.Compiler;

// What the assembly of a program has around its functions where the program's pointers are addresses of the host.
internal sealed partial class ModuleCompiler
{
    // ---- Exports ----

    /// <summary>
    /// The signature of an export: its pointers are pointers, so that a caller passes one of its own as it is. The
    /// methods of the program itself have numbers of 64 bits, which the code computes with.
    /// </summary>
    private byte[] PointerSignature(FunctionType type)
    {
        var signature = Lower(type);
        var parameters = new List<SigType>(signature.Parameters.Length + 1);
        for (int i = 0; i < signature.Parameters.Length; i++)
        {
            parameters.Add(IsPointerParameter(type, i) ? s_pointer : Sig(signature.Parameters[i]));
        }

        if (HasStateArgument)
        {
            parameters.Add(StateSig);
        }

        return Signature.Method(ReturnsPointer(type) ? s_pointer : Sig(signature.Return), parameters);
    }

    private static readonly SigType s_pointer = SigType.Pointer(SigType.Void);

    /// <summary>Whether an argument of an export is a pointer (the address of a variadic function's further arguments is one).</summary>
    private bool IsPointerParameter(FunctionType type, int index)
    {
        var lowered = Lowered(type);
        return index < lowered.Params.Length ? lowered.Params[index] is PointerType : index == lowered.Params.Length && lowered.IsVarArg;
    }

    private bool ReturnsPointer(FunctionType type) => Lowered(type).Return is PointerType;

    /// <summary>
    /// An address that is made known to the host is one of the host only once the program's data has its place, so it
    /// is no constant and is asked for: of the state, where that is an object, as every export is.
    /// </summary>
    private MethodDef DefineAddressExport(AddressExport export)
    {
        var method = new MethodDef
        {
            Name = export.Name,
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(s_pointer, HasStateArgument ? [StateSig] : []),
        };
        _addressExports.Add((export, method));
        return method;
    }

    private readonly List<(AddressExport Export, MethodDef Method)> _addressExports = [];

    private void EmitAddressExports()
    {
        foreach (var (export, method) in _addressExports)
        {
            var il = new ILBuilder();
            if (HasStateArgument)
            {
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Ldfld, MemoryField.Token, 1, 1);
            }
            else
            {
                il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
            }

            il.LoadConstant(export.Address);
            il.Emit(ILOpCode.Conv_u);
            il.Emit(ILOpCode.Add);
            il.Emit(ILOpCode.Ret);
            method.Body = il.Assemble();
        }
    }

    // ---- The start ----

    /// <summary>
    /// Whether the assembly initializes the program by itself, when the first of its exports is called: a program with
    /// addresses of the host needs nothing of its host for that. (With its state in objects, the host makes them.)
    /// </summary>
    private bool InitializesItself => UsesHostAddresses && !HasStateArgument;

    /// <summary>What a program is started by: what <c>crt1-reactor.o</c> has, and the start of the host's calls.</summary>
    private const string InitializeName = "_initialize", StartName = "Start";

    private bool IsStart(FunctionExport export) => Options.Start is not null && export.Name == InitializeName;

    /// <summary>Whether what is to start the program can: it is called with a function that this program has.</summary>
    private void CheckStart()
    {
        if (Options.Start is not { } start)
        {
            return;
        }

        if (!UsesHostAddresses)
        {
            throw new CompileException("a program with a memory of its own is not started by a type: its host gives it the memory, and starts it then");
        }

        if (HasStateArgument)
        {
            throw new CompileException("a program whose state is an object is not started by a type: its host makes the objects, and starts each");
        }

        if (Program.FunctionExports.FirstOrDefault(IsStart) is not { } export)
        {
            throw new CompileException(
                $"the program exports no function '{InitializeName}', which {start.TypeName} is to start it by: a library with a C library is linked with its crt1-reactor.o");
        }

        var type = export.Target.Type;
        if (type.IsVarArg || type.Return is not VoidType || type.Params is not [IR.PointerType])
        {
            throw new CompileException($"'{InitializeName}' is not a function that {start.TypeName} can start the program by: it takes one pointer and returns nothing");
        }

        if (ReferenceTo(start) is { } reference && reference.FunctionsOf(start.TypeName)?.Contains(StartName) != true)
        {
            throw new CompileException($"{reference.Path} has no public type {start.TypeName} with a public static method '{StartName}', which is to start the program");
        }
    }

    private MethodDef? _exportsInitializer;
    private FieldDef? _exportsLock;
    private TypeReferenceHandle _lockType;

    /// <summary>
    /// Declares what initializes the program at the first call of an export: the initializer of the exports' type, which
    /// the runtime runs once, before the call goes on, and which another thread's call waits for.
    /// </summary>
    private void DefineExportsInitializer(TypeDef exports)
    {
        _lockType = Writer.GetTypeReference(_runtime, "Rilica.Runtime", "ProgramLock");
        _exportsLock = new FieldDef
        {
            Name = "s_lock",
            Attributes = FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly,
            Signature = Signature.Field(SigType.Class(_lockType)),
        };
        exports.Fields.Add(_exportsLock);
        exports.Methods.Add(_exportsInitializer = DefineTypeInitializer());
    }

    private static MethodDef DefineTypeInitializer() => new()
    {
        Name = ".cctor",
        Attributes = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
        Signature = Signature.Method(SigType.Void, []),
    };

    private void EmitExportsInitializer(MethodDef initialize)
    {
        var il = new ILBuilder();
        il.EmitToken(ILOpCode.Newobj, Writer.GetMemberReference(_lockType, ".ctor", Signature.Method(SigType.Void, [], hasThis: true)), 0, 1);
        il.EmitToken(ILOpCode.Stsfld, _exportsLock!.Token, 1, 0);
        il.EmitToken(ILOpCode.Call, initialize.Token, 0, 0);
        if (Options.Start is { } start)
        {
            // (what the start calls is an export, and this thread is the one that may call it before this has ended)
            var export = _exportMethods.First(e => IsStart(e.Export)).Method;
            il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
            il.LoadConstant(Program.MemoryEnd);
            il.EmitToken(ILOpCode.Ldftn, export.Token, 0, 1);
            byte[] signature = Signature.Method(SigType.Void, [s_pointer, SigType.Int64, SigType.FunctionPointer(export.Signature)]);
            il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(HostType(start), StartName, signature), 3, 0);
        }

        il.Emit(ILOpCode.Ret);
        _exportsInitializer!.Body = il.Assemble();
    }

    // ---- One thread at a time ----

    /// <summary>The locals of an export: the stack pointer before the call, and what the call returns.</summary>
    private const int StackLocal = 0, ResultLocal = 1;

    /// <summary>
    /// Begins an export: the program has one stack, and one thread at a time has it. The stack pointer is put back to
    /// where it was whichever way the call ends, since an exception passes the functions that would do it.
    /// </summary>
    /// <returns>Where the export goes on when it has ended (<see cref="EndHeld"/>).</returns>
    private ILLabel BeginHeld(ILBuilder il, FunctionType type, MethodDef method)
    {
        var returns = Lower(type).Return;
        List<SigType> locals = [Sig(PointerType)];
        if (returns != CilType.Void)
        {
            locals.Add(ReturnsPointer(type) ? s_pointer : Sig(returns));
        }

        method.LocalsSignature = Signature.Locals(locals);
        method.LocalCount = locals.Count;

        il.EmitToken(ILOpCode.Ldsfld, _exportsLock!.Token, 0, 1);
        il.EmitToken(ILOpCode.Callvirt, LockMethod("Enter"), 1, 0);
        il.EmitToken(ILOpCode.Ldsfld, StackPointer.Field.Token, 0, 1);
        il.StoreLocal(StackLocal);
        il.BeginTry();
        return il.DefineLabel();
    }

    private void EndHeld(ILBuilder il, FunctionType type, ILLabel end)
    {
        bool returns = Lower(type).Return != CilType.Void;
        if (returns)
        {
            il.StoreLocal(ResultLocal);
        }

        il.Branch(ILOpCode.Leave, end);
        il.BeginFinally();
        il.LoadLocal(StackLocal);
        il.EmitToken(ILOpCode.Stsfld, StackPointer.Field.Token, 1, 0);
        il.EmitToken(ILOpCode.Ldsfld, _exportsLock!.Token, 0, 1);
        il.EmitToken(ILOpCode.Callvirt, LockMethod("Exit"), 1, 0);
        il.EndFinally();
        il.MarkLabel(end);
        if (returns)
        {
            il.LoadLocal(ResultLocal);
        }
    }

    private int LockMethod(string name) => Writer.GetMemberReference(_lockType, name, Signature.Method(SigType.Void, [], hasThis: true));

    /// <summary>
    /// The class that initializes a program whose state is in static fields: by its type initializer, which the runtime
    /// runs once, whichever thread is the first to call the class's one method, and which every other then waits for.
    /// </summary>
    private (MethodDef? Run, MethodDef? Initializer) DefineOnce()
    {
        // (without BeforeFieldInit: the initializer is run by the call, and not at any time before it)
        var type = Writer.DefineType(
            _namespace, "Start", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed, ObjectType);
        var initializer = DefineTypeInitializer();
        var run = new MethodDef
        {
            Name = "Run",
            Attributes = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(SigType.Void, []),
        };
        type.Methods.Add(initializer);
        type.Methods.Add(run);
        return (run, initializer);
    }

    /// <summary><c>Module.Base</c>: where the program's data is, and null before the program is initialized.</summary>
    private MethodDef AddBaseProperty(TypeDef module)
    {
        var getter = new MethodDef
        {
            Name = "get_Base",
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
            Signature = Signature.Method(s_pointer, []),
        };
        module.Methods.Add(getter);
        module.Properties.Add(new PropertyDef { Name = "Base", Signature = Signature.Property(s_pointer), Getter = getter });
        return getter;
    }

    private void EmitOnce(MethodDef run, MethodDef initialize, MethodDef baseGetter)
    {
        var il = new ILBuilder();
        il.Emit(ILOpCode.Ret);
        run.Body = il.Assemble();

        il = new ILBuilder();
        il.EmitToken(ILOpCode.Call, run.Token, 0, 0);
        il.Emit(ILOpCode.Ret);
        initialize.Body = il.Assemble();

        il = new ILBuilder();
        il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
        il.Emit(ILOpCode.Ret);
        baseGetter.Body = il.Assemble();
    }

    /// <summary>Pushes the address of the program's data, which is made: the image, with its addresses relocated.</summary>
    private void EmitCreateImage(ILBuilder il, FieldDef image, int imageLength, FieldDef relocations)
    {
        long align = 1;
        foreach (var chunk in Program.Chunks)
        {
            align = Math.Max(align, chunk.Align);
        }

        il.EmitToken(ILOpCode.Ldsflda, image.Token, 0, 1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant((long)imageLength);
        il.EmitToken(ILOpCode.Ldsflda, relocations.Token, 0, 1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant(Program.Relocations.Count);
        il.LoadConstant(Program.MemoryEnd);
        il.LoadConstant(align);
        il.EmitToken(
            ILOpCode.Call,
            Ops("CreateImage", SigType.NativeInt, SigType.NativeInt, SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int64, SigType.Int64),
            6,
            1);
    }

    /// <summary>The addresses of the words to relocate, 64 bits each, as the image has the addresses of its segments.</summary>
    private byte[] SerializeRelocations()
    {
        var bytes = new byte[8 * Program.Relocations.Count];
        for (int i = 0; i < Program.Relocations.Count; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8 * i), Program.Relocations[i]);
        }

        return bytes;
    }
}
