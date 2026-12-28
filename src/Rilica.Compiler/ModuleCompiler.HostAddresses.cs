using System.Buffers.Binary;
using System.Reflection;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;
using ILOpCode = System.Reflection.Metadata.ILOpCode;
using TypeDefinitionHandle = System.Reflection.Metadata.TypeDefinitionHandle;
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
                il.EmitToken(ILOpCode.Ldfld, (export.IsThreadLocal && ThreadLocals is not null ? ThreadLocalsField : MemoryField).Token, 1, 1);
            }
            else if (export.IsThreadLocal)
            {
                il.EmitToken(ILOpCode.Call, ThreadLocalsGetter, 0, 1);
            }
            else
            {
                il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
            }

            il.LoadConstant(export.IsThreadLocal && ThreadLocals is not null ? export.Address - ThreadLocals.Address : export.Address);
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

    /// <summary>
    /// Whether several threads may be in the program, each of which has some things for itself: in fields of the thread's, where any
    /// thread may call the program, and where an application runs it, in the state, of which each thread has one.
    /// </summary>
    private bool HasThreads => InitializesItself || IsHosted;

    /// <summary>
    /// Whether what keeps the C compiler from moving loads and is no instruction (<c>__asm__("" ::: "memory")</c>, a hint)
    /// keeps the JIT from it too. A loop that waits for another thread with nothing else reads what it waits for again in
    /// each turn, and the JIT would read it once, before the loop. It is so where several threads may be in the program. In
    /// others it would be for nothing: a kernel has thousands of these, and reads what others write by volatile loads.
    /// </summary>
    public bool KeepsCompilerBarriers => HasThreads;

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
        if (HoldsLock)
        {
            _lockType = Writer.GetTypeReference(_runtime, "Rilica.Runtime", "ProgramLock");
            _exportsLock = new FieldDef
            {
                Name = "s_lock",
                Attributes = FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly,
                Signature = Signature.Field(SigType.Class(_lockType)),
            };
            exports.Fields.Add(_exportsLock);
        }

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
        if (_exportsLock is not null)
        {
            il.EmitToken(ILOpCode.Newobj, Writer.GetMemberReference(_lockType, ".ctor", Signature.Method(SigType.Void, [], hasThis: true)), 0, 1);
            il.EmitToken(ILOpCode.Stsfld, _exportsLock.Token, 1, 0);
        }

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

    // ---- The frames ----

    private readonly Dictionary<long, TypeDef> _frameTypes = [];

    /// <summary>
    /// The type of the local that is a function's frame (<see cref="FunctionCompiler"/>): nothing but a size. One is
    /// made for each size there is.
    /// </summary>
    public TypeDefinitionHandle FrameType(long size)
    {
        if (!_frameTypes.TryGetValue(size, out var type))
        {
            if (size > int.MaxValue)
            {
                throw new CompileException($"a frame of {size} bytes is more than a local variable may have");
            }

            _frameTypes[size] = type = Writer.AddLateType(
                _namespace,
                $"Frame{size}",
                TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.SequentialLayout | TypeAttributes.BeforeFieldInit,
                Writer.GetTypeReference(_systemRuntime, "System", "ValueType"),
                (int)size);
        }

        return type.Handle;
    }

    // ---- The threads ----

    /// <summary>
    /// The variable of musl (<c>eng/musl</c>) that has the address of what the thread has for itself: its register for
    /// that, on a processor.
    /// </summary>
    private const string ThreadPointerName = "__rilica_thread_pointer";

    private GlobalValue? _threadPointer;

    /// <summary>
    /// The field that is the thread pointer of the program's C library, of which each thread has its own; null where
    /// the thread pointer is a variable in the data like any other (<see cref="IsThreadPointer"/>).
    /// </summary>
    public FieldDef? ThreadPointerField { get; private set; }

    /// <summary>
    /// Whether an address is that of the thread pointer, and what is loaded from it and stored there is
    /// <see cref="ThreadPointerField"/>. The C library does nothing else with the variable.
    /// </summary>
    public bool IsThreadPointer(Value address) => _threadPointer is not null && address is GlobalValue variable && variable.Resolved == _threadPointer;

    /// <summary>
    /// Finds the thread pointer of a program that has threads. (Any other with its state in an object has it in its data: one
    /// thread runs an instance.)
    /// </summary>
    private void FindThreadPointer()
    {
        if (HasThreads && Program.Definitions.TryGetValue(ThreadPointerName, out _threadPointer))
        {
            ThreadPointerField = AddThreadField("ThreadPointer", SigType.Int64);
        }
    }

    /// <summary>Adds a field of which each thread has its own.</summary>
    private FieldDef AddThreadField(string name, SigType type)
    {
        var field = AddStateField(name, type);
        if (!HasStateArgument)
        {
            Writer.MakeThreadStatic(_systemRuntime, field);
        }

        return field;
    }

    /// <summary>
    /// What the thread-local variables of a program begin as, where each thread has a copy (<see cref="ThreadLocalsGetter"/>);
    /// null where the program has none, and where there is one of each for all threads, in the data like any other.
    /// </summary>
    public ThreadLocalTemplate? ThreadLocals { get; private set; }

    /// <summary>
    /// The method that gives the calling thread the address of its copy, which it makes at the first call. (With the state in an
    /// object, <see cref="ThreadLocalsField"/> has it from the thread's beginning.)
    /// </summary>
    public int ThreadLocalsGetter => _threadLocalsGetter.Token;

    /// <summary>What has the address of the thread's copy, once that is made.</summary>
    public FieldDef ThreadLocalsField { get; private set; } = null!;

    private MethodDef _threadLocalsGetter = null!, _threadLocalsMaker = null!;

    /// <summary>
    /// Declares what has the thread-local variables of a program that has threads. (Any other with its state in an object
    /// has them in its data, for the one thread that is to run it.)
    /// </summary>
    private void DefineThreadLocals()
    {
        if (!HasThreads || Program.ThreadLocals is null)
        {
            return;
        }

        ThreadLocals = Program.ThreadLocals;
        ThreadLocalsField = AddThreadField("ThreadLocals", SigType.NativeInt);
        if (HasStateArgument)
        {
            return;
        }

        _threadLocalsGetter = Define("GetThreadLocals", MethodImplAttributes.AggressiveInlining);
        _threadLocalsMaker = Define("MakeThreadLocals", MethodImplAttributes.NoInlining);

        MethodDef Define(string name, MethodImplAttributes inlining)
        {
            var method = new MethodDef
            {
                Name = name,
                Attributes = MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed | inlining,
                Signature = Signature.Method(SigType.NativeInt, []),
            };
            _state.Methods.Add(method);
            return method;
        }
    }

    private void EmitThreadLocals()
    {
        if (ThreadLocals is not { } template || HasStateArgument)
        {
            return;
        }

        // What every use goes through: a load and a branch that is not taken
        var il = new ILBuilder();
        var made = il.DefineLabel();
        il.EmitToken(ILOpCode.Ldsfld, ThreadLocalsField.Token, 0, 1);
        il.Emit(ILOpCode.Dup);
        il.Branch(ILOpCode.Brtrue, made);
        il.Emit(ILOpCode.Pop);
        il.EmitToken(ILOpCode.Call, _threadLocalsMaker.Token, 0, 1);
        il.MarkLabel(made);
        il.Emit(ILOpCode.Ret);
        _threadLocalsGetter.Body = il.Assemble();

        // (whoever runs code of the program finds its data made, and nothing of the program writes to the template)
        il = new ILBuilder();
        il.EmitToken(ILOpCode.Ldsfld, MemoryField.Token, 0, 1);
        EmitMakeThreadLocals(il, template);
        il.Emit(ILOpCode.Dup);
        il.EmitToken(ILOpCode.Stsfld, ThreadLocalsField.Token, 1, 0);
        il.Emit(ILOpCode.Ret);
        _threadLocalsMaker.Body = il.Assemble();
    }

    /// <summary>Makes the calling thread's copy of the variables, of the place of the program's data, which is on the stack.</summary>
    private void EmitMakeThreadLocals(ILBuilder il, ThreadLocalTemplate template)
    {
        il.LoadConstant(template.Address);
        il.Emit(ILOpCode.Conv_i);
        il.Emit(ILOpCode.Add);
        il.LoadConstant(template.InitializedSize);
        il.LoadConstant(template.Size);
        il.LoadConstant((long)template.Align);
        il.EmitToken(ILOpCode.Call, Ops("CreateThreadLocals", SigType.NativeInt, SigType.NativeInt, SigType.Int64, SigType.Int64, SigType.Int64), 4, 1);
    }

    /// <summary>
    /// Whether an export holds a lock while it runs, so that one thread at a time is in the program: where the program
    /// keeps something that is one thread's in a place that all of them share. That is a register global, which is a
    /// static field (a stack pointer of its own is one, in code that LLVM compiled to WebAssembly). What the compiler
    /// makes itself is on the stack of the thread, a thread-local variable is the thread's own, and what a C library keeps
    /// for one is behind its thread pointer. Other programs are run by whichever threads call them at once, as a native
    /// library is.
    /// </summary>
    private bool HoldsLock => InitializesItself && _registerGlobals.Count > 0;

    /// <summary>
    /// Begins an export that one thread at a time runs. A program with a stack pointer of its own gets that back as it
    /// was, whichever way the call ends: an exception passes the functions that would see to it.
    /// </summary>
    /// <returns>Where the export goes on when it has ended (<see cref="EndHeld"/>), and the locals it has.</returns>
    private (ILLabel End, int Result, int Stack) BeginHeld(ILBuilder il, FunctionType type, MethodDef method)
    {
        var returns = Lower(type).Return;
        var locals = new List<SigType>();
        int result = -1, stack = -1;
        if (returns != CilType.Void)
        {
            result = locals.Count;
            locals.Add(ReturnsPointer(type) ? s_pointer : Sig(returns));
        }

        if (_registerGlobals.ContainsKey(StackPointerName))
        {
            stack = locals.Count;
            locals.Add(Sig(PointerType));
        }

        method.LocalsSignature = locals.Count > 0 ? Signature.Locals(locals) : null;
        method.LocalCount = locals.Count;

        il.EmitToken(ILOpCode.Ldsfld, _exportsLock!.Token, 0, 1);
        il.EmitToken(ILOpCode.Callvirt, LockMethod("Enter"), 1, 0);
        if (stack >= 0)
        {
            il.EmitToken(ILOpCode.Ldsfld, StackPointer.Field.Token, 0, 1);
            il.StoreLocal(stack);
        }

        il.BeginTry();
        return (il.DefineLabel(), result, stack);
    }

    private void EndHeld(ILBuilder il, (ILLabel End, int Result, int Stack) held)
    {
        if (held.Result >= 0)
        {
            il.StoreLocal(held.Result);
        }

        il.Branch(ILOpCode.Leave, held.End);
        il.BeginFinally();
        if (held.Stack >= 0)
        {
            il.LoadLocal(held.Stack);
            il.EmitToken(ILOpCode.Stsfld, StackPointer.Field.Token, 1, 0);
        }

        il.EmitToken(ILOpCode.Ldsfld, _exportsLock!.Token, 0, 1);
        il.EmitToken(ILOpCode.Callvirt, LockMethod("Exit"), 1, 0);
        il.EndFinally();
        il.MarkLabel(held.End);
        if (held.Result >= 0)
        {
            il.LoadLocal(held.Result);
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
        il.EmitToken(ILOpCode.Ldsflda, image.Token, 0, 1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant((long)imageLength);
        il.EmitToken(ILOpCode.Ldsflda, relocations.Token, 0, 1);
        il.Emit(ILOpCode.Conv_u);
        il.LoadConstant(Program.Relocations.Count);
        il.LoadConstant(Program.MemoryEnd);
        il.LoadConstant(AlignOfImage);
        il.LoadConstant(RoomForTable);
        il.EmitToken(
            ILOpCode.Call,
            Ops("CreateImage", SigType.NativeInt, SigType.NativeInt, SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int64, SigType.Int64, SigType.Int64),
            7,
            1);
    }

    /// <summary>What the address of the program's data is a multiple of: as its pieces ask for, and at least that of the function table's entries.</summary>
    private long AlignOfImage => Program.Chunks.Aggregate((long)LinkedProgram.TableEntrySize, static (align, chunk) => Math.Max(align, chunk.Align));

    /// <summary>The size of what is before the program's data, whose end the function table is at.</summary>
    private long RoomForTable => (((long)TableSize * LinkedProgram.TableEntrySize) + AlignOfImage - 1) / AlignOfImage * AlignOfImage;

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
