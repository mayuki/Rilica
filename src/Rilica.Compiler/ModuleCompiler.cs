using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>Compiles a linked program to an assembly.</summary>
public static class Compiler
{
    /// <summary>Writes the assembly of a program to a stream.</summary>
    public static void Compile(LinkedProgram program, CompilerOptions options, Stream output, ILogger? logger = null) =>
        Compile(program, options, output, symbols: null, logger);

    /// <summary>Writes the assembly of a program to a stream, and the lines of its source to another.</summary>
    /// <param name="symbols">
    /// Where the Portable PDB is written to with <see cref="DebugInformation.Portable"/>, which requires it; it is
    /// not written to otherwise.
    /// </param>
    public static void Compile(LinkedProgram program, CompilerOptions options, Stream output, Stream? symbols, ILogger? logger = null)
    {
        if (options.DebugInformation == DebugInformation.Portable && symbols is null)
        {
            throw new ArgumentNullException(nameof(symbols), "a Portable PDB beside the assembly is written to a stream of its own");
        }

        new ModuleCompiler(program, options, logger ?? NullLogger.Instance).Compile(output, symbols);
    }

    /// <summary>
    /// Whether the compiler knows a piece of inline assembly by its text. Of any other there is to be machine code when the
    /// program is linked, or it is an error.
    /// </summary>
    public static bool IsCompiled(InlineAsm assembly) => InlineAssembly.TryParse(assembly) is not null;
}

/// <summary>A variable of the program's state that is no part of its memory: the stack pointer, <c>current</c>.</summary>
internal sealed record RegisterGlobal(string Name, CilType Type, FieldDef Field);

/// <summary>
/// Plans the assembly of a program (which class has which method, which field holds what), has every function
/// compiled, and adds what the host starts the program by.
/// </summary>
/// <remarks>
/// The assembly's shape:
/// <list type="bullet">
/// <item><c>State</c>: the memory's address and mask, the function table, the register globals.</item>
/// <item><c>F0</c>, <c>F1</c>, ...: the program's functions as static methods named after their symbols.</item>
/// <item><c>Imports</c>: for each import that no type of the host is bound to, a pointer and a method that calls it.</item>
/// <item><c>Exports</c>: the functions and addresses the program makes known, under their exported names.</item>
/// <item><c>Callbacks</c>: gives methods of the caller's the numbers that the program calls them by, where there is room for some.</item>
/// <item><c>FunctionPointers</c>: the numbers of exported functions, for the caller to pass to the program.</item>
/// <item><c>Module</c>: <c>Initialize</c>, which the host calls with a memory before anything else.</item>
/// </list>
/// A program whose pointers are addresses of the host (<see cref="UsesHostAddresses"/>) is initialized without a memory
/// (<see cref="EmitCreateImage"/>), and its exports take and return its pointers as such.
/// </remarks>
internal sealed partial class ModuleCompiler
{
    private static readonly ActivitySource s_activity = new("Rilica.Compiler");

    private readonly ILogger _logger;
    private readonly string _namespace;
    private readonly PointerType _pointer;
    private readonly AssemblyReferenceHandle _systemRuntime;
    private readonly AssemblyReferenceHandle _runtime;
    private readonly Dictionary<Function, MethodDef> _methods = [];
    private readonly Dictionary<ImportedFunction, int> _importTokens = [];
    private readonly Dictionary<string, RegisterGlobal> _registerGlobals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _typeIds = new(StringComparer.Ordinal);
    private readonly List<FunctionSignature> _types = [];

    /// <summary>The number of the first type where pointers to functions are addresses, and the shift that gives how far the next is (<see cref="TypeId"/>).</summary>
    private const int FirstTypeOfEntry = 0x301 << 12, TypeOfEntryShift = 13;
    private readonly List<RegisterGlobal> _registerGlobalOrder = [];
    private readonly Lock _lock = new();
    private readonly List<CompileProblem> _problems = [];
    private readonly HashSet<(Function Function, string Message)> _reported = [];
    private readonly List<(TypeDef Class, List<(DefinedFunction Target, MethodDef Method)> Functions)> _classes = [];
    private TypeDef _state = null!;
    private TypeDef _imports = null!;
    private readonly List<(ImportedFunction Import, FieldDef? Slot, int HostMethod, MethodDef Thunk)> _importThunks = [];

    public ModuleCompiler(LinkedProgram program, CompilerOptions options, ILogger logger)
    {
        Program = program;
        Options = options;
        _logger = logger;
        _namespace = options.Host == HostKind.Rulidot ? RulidotNamespace : options.Hosted is not null ? InnerNamespaceOf(options) : options.Namespace ?? options.AssemblyName;
        Writer = new AssemblyWriter(options.AssemblyName, options.AssemblyVersion);
        _systemRuntime = Writer.AddAssemblyReference(
            "System.Runtime", new Version(10, 0, 0, 0), [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a]);
        _runtime = Writer.AddAssemblyReference(options.RuntimeAssemblyName, options.RuntimeAssemblyVersion);

        ObjectType = Writer.GetTypeReference(_systemRuntime, "System", "Object");
        ExceptionType = Writer.GetTypeReference(_systemRuntime, "System", "Exception");
        UInt128Type = Writer.GetTypeReference(_systemRuntime, "System", "UInt128");
        MathType = Writer.GetTypeReference(_systemRuntime, "System", "Math");
        OpsType = Writer.GetTypeReference(_runtime, "Rilica.Runtime", "Ops");
        MemoryType = Writer.GetTypeReference(_runtime, "Rilica.Runtime", "LinearMemory");
        TableType = Writer.GetTypeReference(_runtime, "Rilica.Runtime", "FunctionTable");

        if (UsesHostAddresses)
        {
            // What says something of a memory of the program's own, which it has not
            string? refused =
                options.Host == HostKind.Rulidot ? "is not one for Rulidot's host, which gives a program its memory" :
                options.UnusedLowMemory is not null ? "has no start of a memory that it leaves unused" :
                null;
            if (refused is not null)
            {
                throw new CompileException($"a program with addresses of the host {refused}");
            }
        }

        CheckMain();
        CheckStart();
        CheckHosted();
        CheckCarriedAssemblies();
        CheckCallbackSlots();
        CheckStaticLink();
        CheckTypes();
        Aggregates = options.WidestVector is 128 or 256 or 512
            ? new Aggregates(options.WidestVector)
            : throw new CompileException($"the widest vector has 128, 256 or 512 bits, and not {options.WidestVector}");

        UnusedLowMemory = options.UnusedLowMemory ?? UnusedLowMemoryOf(program);
        _pointer = new PointerType { Bits = program.PointerBits, Size = program.PointerBits / 8, StoreSize = program.PointerBits / 8, Align = program.PointerBits / 8 };
        PointerType = program.PointerBits switch
        {
            64 => CilType.I8,
            32 => CilType.I4,
            _ => throw new CompileException($"pointers of {program.PointerBits} bits are not supported"),
        };

        // What stops a program and what makes a thread wait are the host's: its other code catches the one and
        // wakes the other
        var exception = SigType.Class(ExceptionType);
        if (options.Host == HostKind.Rulidot)
        {
            var rulidot = options.Rulidot ?? throw new CompileException("an assembly for Rulidot's host is made with the runtime it is for (CompilerOptions.Rulidot)");
            _rulidotRuntime = Writer.AddAssemblyReference(rulidot.Runtime.AssemblyName, rulidot.Runtime.Version);
            var wasmOps = Writer.GetTypeReference(_rulidotRuntime, RulidotExecution, "WasmOps");
            var address = SigType.Pointer(SigType.UInt8);
            UnreachableToken = Writer.GetMemberReference(wasmOps, "Unreachable", Signature.Method(exception, []));
            IndirectCallTrapToken = Writer.GetMemberReference(
                wasmOps, "IndirectCallTrap64", Signature.Method(exception, [SigType.Int64, SigType.NativeInt, SigType.Int32]));
            AtomicWait32Token = Writer.GetMemberReference(
                wasmOps, "AtomicWait32", Signature.Method(SigType.Int32, [address, SigType.Int32, SigType.Int64]));
            AtomicNotifyToken = Writer.GetMemberReference(wasmOps, "AtomicNotify", Signature.Method(SigType.Int32, [address, SigType.Int32]));
        }
        else
        {
            UnreachableToken = Ops("Unreachable", exception);
            IndirectCallTrapToken = Ops(
                UsesHostAddresses ? "PointerCallTrap" : "IndirectCallTrap", exception, SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int32);
            IndirectCallTrapTakesType = true;
            AtomicWait32Token = Ops("AtomicWait32", SigType.Int32, SigType.NativeInt, SigType.Int32, SigType.Int64);
            AtomicNotifyToken = Ops("AtomicNotify", SigType.Int32, SigType.NativeInt, SigType.Int32);
        }
    }

    public LinkedProgram Program { get; }
    public CompilerOptions Options { get; }
    public AssemblyWriter Writer { get; }

    public TypeReferenceHandle ObjectType { get; }
    public TypeReferenceHandle ExceptionType { get; }

    /// <summary>The exception of the runtime's that carries one of the program's language.</summary>
    public TypeReferenceHandle UnwindExceptionType => Writer.GetTypeReference(_runtime, "Rilica.Runtime", "UnwindException");
    public TypeReferenceHandle UInt128Type { get; }
    public TypeReferenceHandle MathType { get; }
    public TypeReferenceHandle OpsType { get; }
    public TypeReferenceHandle MemoryType { get; }
    public TypeReferenceHandle TableType { get; }

    /// <summary>How much of the memory's start no access of the program is in (<see cref="CompilerOptions.UnusedLowMemory"/>).</summary>
    public long UnusedLowMemory { get; }

    /// <summary>
    /// The type of the program's pointers: <see cref="CilType.I8"/>, or <see cref="CilType.I4"/> for a program of
    /// 32-bit pointers. The stack pointer, a frame's address and the address of variadic arguments are of it.
    /// </summary>
    public CilType PointerType { get; }

    /// <summary>What a pointer of 32 bits reaches, and what a guarded memory reserves whatever its size: 4 GiB.</summary>
    public const long ReachOf32Bits = 1L << 32;

    /// <summary>
    /// True for a program whose pointers are addresses of the host (<see cref="AddressModel.Host"/>): they are used as
    /// they are, and <see cref="MemoryField"/> has the place of the program's data, which is added to the constants
    /// that are addresses.
    /// </summary>
    public bool UsesHostAddresses => Program.AddressModel == AddressModel.Host;

    /// <summary>
    /// Whether machine code of the program calls functions of C with variable arguments, so that <c>va_start</c> has to see
    /// what it was given (<see cref="MachineCodeFunctions.List"/>).
    /// </summary>
    public bool HasListsOfMachineCode => _hasListsOfMachineCode ??=
        Program.Modules.Any(static module => module.Functions.Exists(static function => function.Name == MachineCodeFunctions.List));

    private bool? _hasListsOfMachineCode;

    /// <summary>The C library's function that looks for signals, and the variable that says whether there is one (<see cref="SignalLooks"/>).</summary>
    public (Function Look, GlobalVariable Number)? SignalLook { get; private set; }

    /// <summary>
    /// Whether atomic operations are compiled as such: where the options say that several threads run the program, and
    /// where nothing keeps them from it (<see cref="HoldsLock"/>).
    /// </summary>
    public bool HasAtomics => Options.Atomics || (UsesHostAddresses && !HoldsLock);

    /// <summary>Whether any thread may run the program at any time, as threads that it starts itself do.</summary>
    public bool RunsOnSeveralThreads => HasThreads && !HoldsLock;

    /// <summary>
    /// True for a program of 64-bit pointers whose memory may be more than 4 GiB: its addresses are masked before
    /// they are used. A pointer of 32 bits reaches nothing outside what a guarded memory reserves, and is used as
    /// it is.
    /// </summary>
    public bool MasksAddresses => PointerType == CilType.I8 && !CutsAddresses && !UsesHostAddresses;

    /// <summary>
    /// True for a program of 64-bit pointers whose memory is never more than 4 GiB (the link's
    /// <c>--max-memory</c>): the mask of such a memory is the low 32 bits, so the code takes those of a pointer
    /// and has no mask to load and to keep in a register. The memory it is given is checked instead
    /// (<see cref="EmitInitialize"/>, the binding's <c>SetMemory</c>), since on a larger one the same code would
    /// reach the wrong bytes.
    /// </summary>
    public bool CutsAddresses => PointerType == CilType.I8 && Program.MaxMemory is { } most && most <= ReachOf32Bits;

    /// <summary>
    /// What a link says of the memory's start: nothing is below the lowest address of the layout's sections (where
    /// the layout begins, whether or not the first of them has anything in it), nor below the stack that the default
    /// layout has before them. At most 64 KiB are taken for it, and nothing of a program that begins in its first page.
    /// </summary>
    private static long UnusedLowMemoryOf(LinkedProgram program)
    {
        long lowest = program.ScriptSymbols.GetValueOrDefault("__stack_low", long.MaxValue);
        foreach (var section in program.OutputSections)
        {
            lowest = Math.Min(lowest, section.Address);
        }

        foreach (var segment in program.DataSegments)
        {
            lowest = Math.Min(lowest, segment.Address);
        }

        return lowest is >= 4096 and < long.MaxValue ? Math.Min(lowest, 65536) : 0;
    }

    /// <summary>The method that makes the exception of code that is reached and should not be.</summary>
    public int UnreachableToken { get; }

    /// <summary>
    /// The method that makes the exception of a call through a pointer that names no function of the type called:
    /// of the pointer, the table's address (or the data's, before which it is: <see cref="PlaceOfTableField"/>) and its
    /// size, and of the type's number where <see cref="IndirectCallTrapTakesType"/>.
    /// </summary>
    public int IndirectCallTrapToken { get; }

    public bool IndirectCallTrapTakesType { get; }

    /// <summary>
    /// The method that makes a pointer to a function of the lower half of one, of that, the data's place and the function table's size.
    /// </summary>
    public int PointerOfLowerHalfToken =>
        Ops("PointerOfLowerHalf", SigType.Int64, SigType.Int64, SigType.NativeInt, SigType.Int32);

    /// <summary>The methods that wait on a word of the memory, and wake those that wait.</summary>
    public int AtomicWait32Token { get; }

    public int AtomicNotifyToken { get; }

    /// <summary>
    /// The address in the host that an address of the layout is from: the memory's, or the place of the program's data.
    /// </summary>
    public FieldDef MemoryField { get; private set; } = null!;
    public FieldDef MaskField { get; private set; } = null!;

    /// <summary>The memory's size as a number in the state, where the state has it so (Rulidot's host).</summary>
    public FieldDef? MemorySizeField { get; private set; }

    /// <summary>
    /// The memory itself, where the state has it: the program asks it how large it is and asks it for more, so
    /// that every instance on a memory sees it grow.
    /// </summary>
    public FieldDef? MemoryObjectField { get; private set; }

    /// <summary>What the values of the program that are no values of the runtime are taken apart as.</summary>
    public Aggregates Aggregates { get; }

    /// <summary>The method that says how many bytes a memory has.</summary>
    public int MemorySizeGetter => Writer.GetMemberReference(MemoryType, "get_Size", Signature.Method(SigType.Int64, [], hasThis: true));

    /// <summary>The address of the function table, or null where pointers to functions are the addresses of their entries.</summary>
    public FieldDef? TableField { get; private set; }

    /// <summary>The field by which the function table is found: its address, or that of the data, before which it is.</summary>
    public FieldDef PlaceOfTableField => TableField ?? MemoryField;
    public FieldDef FunctionsField { get; private set; } = null!;

    /// <summary>
    /// A word of the state that full barriers do their atomic operation on: an instance's own, so that the
    /// instances (the CPUs of a kernel) do not contend for it.
    /// </summary>
    public FieldDef BarrierField { get; private set; } = null!;

    /// <summary>
    /// The number of entries of the function table: entry 0, the program's functions, exported ones that only the caller has
    /// pointers to, and those for callbacks.
    /// </summary>
    public int TableSize => Program.Table.Count + _exportEntries.Count + _callbackSlots;

    // ---- What function compilers ask ----

    public SigType Sig(CilType type) => type switch
    {
        CilType.Void => SigType.Void,
        CilType.I4 => SigType.Int32,
        CilType.I8 => SigType.Int64,
        CilType.R4 => SigType.Single,
        CilType.R8 => SigType.Double,
        CilType.I128 => SigType.ValueType(UInt128Type),
        CilType.Ptr => SigType.NativeInt,
        CilType.Exception => SigType.Class(UnwindExceptionType),
        _ when CilTypes.IsVector(type) => VectorSig(CilTypes.WidthOf(type), LaneSig(CilTypes.LaneOf(type))),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    /// <summary>True when the state is an object that every function of the program takes as its last argument.</summary>
    public bool HasStateArgument => Options.StateMode == StateMode.Instance;

    /// <summary>The type of the state in a signature.</summary>
    public SigType StateSig => SigType.Class(_state.Handle);

    /// <summary>
    /// The signature of a method of the program: the function's own parameters, and the state after them where it
    /// is an argument.
    /// </summary>
    public byte[] MethodSignature(FunctionSignature signature) => MethodSignature(signature, HasStateArgument ? StateSig : null);

    /// <summary>The signature of a method of the host, which knows nothing of the program's state.</summary>
    public byte[] HostSignature(FunctionSignature signature) => MethodSignature(signature, last: null);

    private byte[] MethodSignature(FunctionSignature signature, SigType? last)
    {
        var parameters = new List<SigType>(signature.Parameters.Length + 1);
        foreach (var parameter in signature.Parameters)
        {
            parameters.Add(Sig(parameter));
        }

        if (last is not null)
        {
            parameters.Add(last);
        }

        return Signature.Method(Sig(signature.Return), parameters);
    }

    /// <summary>The number of arguments a call of a method of the program pushes.</summary>
    public int ArgumentCount(FunctionSignature signature) => signature.Parameters.Length + (HasStateArgument ? 1 : 0);

    /// <summary>The token of a method of <c>Rilica.Runtime.Ops</c>, for a call of it.</summary>
    public int Ops(string name, SigType returns, params SigType[] parameters)
    {
        return NoteHelperCall(
            Writer.GetMemberReference(OpsType, name, Signature.Method(returns, parameters)),
            hasVectors: returns.IsGenericValueType || Array.Exists(parameters, static parameter => parameter.IsGenericValueType));
    }

    /// <summary>The token of .NET's method that gives the product of two words as two, of type <paramref name="word"/>.</summary>
    public int ProductOfWords(SigType word)
    {
        int token = Writer.GetMemberReference(MathType, "BigMul", Signature.Method(word, [word, word, SigType.ByRef(word)]));
        HelperTemporaries[token] = 5;
        return token;
    }

    /// <summary>The token of a method of <c>Rilica.Runtime.MachineStack</c>, for a call of it.</summary>
    public int MachineStack(string name, SigType returns, params SigType[] parameters)
    {
        return NoteHelperCall(Writer.GetMemberReference(Writer.GetTypeReference(_runtime, "Rilica.Runtime", "MachineStack"), name, Signature.Method(returns, parameters)));
    }

    /// <summary>The token of a method of <c>Rilica.Runtime.VariableStack</c>, for a call of it.</summary>
    public int VariableStack(string name, SigType returns, params SigType[] parameters)
    {
        return NoteHelperCall(Writer.GetMemberReference(Writer.GetTypeReference(_runtime, "Rilica.Runtime", "VariableStack"), name, Signature.Method(returns, parameters)));
    }

    /// <summary>The token of a method of <c>Rilica.Runtime.MachineCpu</c>, for a call of it.</summary>
    public int MachineCpu(string name, SigType returns, params SigType[] parameters)
    {
        return NoteHelperCall(Writer.GetMemberReference(Writer.GetTypeReference(_runtime, "Rilica.Runtime", "MachineCpu"), name, Signature.Method(returns, parameters)));
    }

    /// <summary>The token of the method of the function table that gives what was noted of a function (<see cref="Function.CallShape"/>).</summary>
    public int ShapeOfTable => Writer.GetMemberReference(TableType, "GetShape", Signature.Method(SigType.Int32, [SigType.Int64], hasThis: true));

    /// <summary>
    /// The method that copies a block between two addresses of the host. A memory of the program's own has 4 GiB behind
    /// its last address, and the method that is for one refuses more.
    /// </summary>
    public int MemoryCopyToken =>
        Ops(UsesHostAddresses ? "CopyBlock" : "MemoryCopy", SigType.Void, SigType.NativeInt, SigType.NativeInt, SigType.Int64);

    /// <summary>The method that fills a block at an address of the host with a byte.</summary>
    public int MemoryFillToken =>
        Ops(UsesHostAddresses ? "FillBlock" : "MemoryFill", SigType.Void, SigType.NativeInt, SigType.Int32, SigType.Int64);

    /// <summary>The runtime's method for one of its functions of memory and strings (<see cref="Function.IsMemoryFunction"/>).</summary>
    public int MemoryFunctionToken(string function) => function switch
    {
        "rilica.memory.compare" => Ops(UsesHostAddresses ? "CompareBlocks" : "MemoryCompare", SigType.Int32, SigType.NativeInt, SigType.NativeInt, SigType.Int64),
        "rilica.memory.find" => Ops("MemoryFind", SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int64),
        "rilica.memory.find.last" => Ops("MemoryFindLast", SigType.Int64, SigType.NativeInt, SigType.Int32, SigType.Int64),
        "rilica.string.length" => Ops("StringLength", SigType.Int64, SigType.NativeInt),
        "rilica.string.find" => Ops("StringFind", SigType.Int64, SigType.NativeInt, SigType.Int32),
        "rilica.string.copy" => Ops("StringCopy", SigType.Int64, SigType.NativeInt, SigType.NativeInt),
        "rilica.string.compare" => Ops("StringCompare", SigType.Int32, SigType.NativeInt, SigType.NativeInt, SigType.Int64),
        _ => throw new ArgumentOutOfRangeException(nameof(function), function, null),
    };

    /// <summary>The token of the method a defined function is compiled to, for a call of it.</summary>
    public int MethodToken(DefinedFunction target)
    {
        NoteCall(target.Function);
        return _methods[target.Function].Token;
    }

    /// <summary>The token of the method a defined function is compiled to, for a tail call of it.</summary>
    public int TailCalledToken(DefinedFunction target)
    {
        NoteTailCall(target.Function);
        return _methods[target.Function].Token;
    }

    /// <summary>The token of the method a call of an import calls.</summary>
    public int ImportToken(ImportedFunction import)
    {
        return NoteHelperCall(_importTokens[import]);
    }

    /// <summary>The token of the signature of a call through a pointer.</summary>
    public int CalliToken(FunctionSignature signature) => Writer.GetStandaloneSignature(MethodSignature(signature));

    /// <summary>
    /// The number of a signature: what an entry of the function table has and a call through a pointer compares.
    /// Two functions have the same number exactly when their methods have the same signature.
    /// </summary>
    /// <remarks>
    /// Where a pointer to anything is looked at as one to an entry, the numbers are such as data seldom has 8 bytes behind the place that a
    /// wrong pointer is to: no small ones, and odd multiples of 4,096, which are no round sizes. Arm64 compares with one of them in one
    /// instruction, as with a small one, for more than 1,600 types.
    /// </remarks>
    public int TypeId(FunctionSignature signature)
    {
        lock (_lock)
        {
            if (!_typeIds.TryGetValue(signature.Key, out int id))
            {
                _typeIds[signature.Key] = id = UsesHostAddresses ? FirstTypeOfEntry + (_typeIds.Count << TypeOfEntryShift) : _typeIds.Count;
                _types.Add(signature);
            }

            return id;
        }
    }

    public RegisterGlobal GetRegisterGlobal(string name) =>
        _registerGlobals.TryGetValue(name, out var global)
            ? global
            : throw new CompileException($"the register global '{name}' was not found when the program was scanned");

    /// <summary>
    /// The stack pointer. A program with addresses of the host has one only where it names it itself
    /// (<see cref="KeepsStateOfThread"/>): no function is compiled to use it.
    /// </summary>
    public RegisterGlobal StackPointer => GetRegisterGlobal(StackPointerName);

    // ---- What is not compiled ----

    /// <summary>
    /// Notes something of a function that is not compiled. The program is looked at to its end all the same, and
    /// everything that was noted is what the compilation fails with (<see cref="CompileException.Problems"/>).
    /// </summary>
    /// <param name="place">Where it is in an object of machine code (<see cref="CompileProblem.Place"/>).</param>
    /// <param name="note">What there is to say of this one alone (<see cref="CompileProblem.Note"/>).</param>
    public void Report(Function function, string message, int line = 0, string? place = null, string? note = null)
    {
        lock (_lock)
        {
            if (_reported.Add((function, message)))
            {
                _problems.Add(new CompileProblem(function.SourceFile ?? function.Parent.Name, function.Name ?? "", message, line, place, note));
            }
        }
    }

    private static readonly FunctionSignature s_noSignature = new(CilType.Void, []);

    /// <summary>
    /// The signature a function is declared with. One that has a type that is not supported is declared as a
    /// function of nothing, so that the rest of the program can still be looked at: <see cref="CheckSignatures"/>
    /// has reported it, and no assembly is written.
    /// </summary>
    public FunctionSignature Lower(FunctionType type)
    {
        try
        {
            return LowerStrictly(type);
        }
        catch (CompileException)
        {
            return s_noSignature;
        }
    }

    /// <summary>The signature of a function type, for code that is compiled: a type that is not supported is an error.</summary>
    public FunctionSignature LowerStrictly(FunctionType type) => CilTypes.Lower(Lowered(type), PointerType);

    /// <summary>
    /// The type a function is compiled with: a parameter for each scalar of an aggregate, and what the target passes
    /// besides (<see cref="Aggregates.Lower"/>).
    /// </summary>
    public FunctionType Lowered(FunctionType type) => Aggregates.Lower(type, Program.Target, _pointer);

    /// <summary>Reports the functions and imports whose signatures have a type that is not supported.</summary>
    private void CheckSignatures()
    {
        void Check(Function function, FunctionType type)
        {
            try
            {
                LowerStrictly(type);
            }
            catch (CompileException e)
            {
                Report(function, e.Message);
            }
        }

        foreach (var function in DefinedFunctions())
        {
            Check(function.Function, function.Type);
        }

        foreach (var import in Program.Imports)
        {
            Check(import.Declaration, import.Type);
        }
    }

    /// <summary>Fails with everything that was reported, if anything was.</summary>
    private void ThrowIfProblems()
    {
        if (_problems.Count > 0 || _missingImports.Count > 0)
        {
            throw new CompileException([.. _problems], _missingImports) { UndefinedFunctions = _undefinedFunctions };
        }
    }

    public const string StackPointerName = "__stack_pointer";

    /// <summary>The prefixes of the functions that read and write a register global when they are called.</summary>
    public const string GlobalGetPrefix = "rilica.global.get.", GlobalSetPrefix = "rilica.global.set.";

    // ---- Compilation ----

    private const TypeAttributes StaticClass =
        TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit;

    /// <summary>A class that nobody needs who only calls the program: one of those that a program which is one file does not show.</summary>
    private TypeAttributes InnerClass => Options.StaticLink || IsHosted ? StaticClass & ~TypeAttributes.VisibilityMask : StaticClass;

    public void Compile(Stream output, Stream? symbols)
    {
        using var activity = s_activity.StartActivity("Compile");
        _symbols = Options.DebugInformation switch
        {
            DebugInformation.None => null,
            DebugInformation.Portable => new SymbolsOutput(SymbolsFileName, symbols),
            _ => new SymbolsOutput(SymbolsFileName, Output: null),
        };

        // Before anything goes from one instruction to another
        DefinedFunctions().ForEach(static target => UnreachedBlocks.Run(target.Function));
        if (Options.Host == HostKind.Rulidot)
        {
            CompileForRulidot(output);
        }
        else
        {
            CompileForRilica(output);
        }
    }

    private SymbolsOutput? _symbols;

    private string SymbolsFileName => Options.SymbolsFileName ?? Options.AssemblyName + ".pdb";

    /// <summary>True when the compiler writes which line of the source each method's code is from.</summary>
    public bool WritesLines => Options.DebugInformation != DebugInformation.None;

    /// <summary>Writes the assembly's file, with the lines of the source where they are asked for.</summary>
    private void WriteAssembly(Stream output)
    {
        if (LinkedAssemblies.Any())
        {
            WriteWithReferences(output);
        }
        else
        {
            Writer.Write(output, _symbols);
        }

        if (_symbols is not { } symbols)
        {
            return;
        }

        if (symbols.Points == 0)
        {
            _logger.LogWarning("The program carries no debug information (clang -g): no method's lines are written");
        }

        _logger.LogInformation(
            "Wrote the lines of {Methods} methods: {Points} sequence points in {Documents} files, a Portable PDB of {Bytes} bytes ({Where})",
            symbols.Methods, symbols.Points, symbols.Documents, symbols.Bytes, symbols.Output is null ? "in the assembly" : symbols.FileName);
    }

    /// <summary>Declares the class of the program's state, with its constructor where the state is an object.</summary>
    private MethodDef? DefineState()
    {
        _state = Writer.DefineType(
            _namespace,
            "State",
            !HasStateArgument ? InnerClass : (IsHosted ? TypeAttributes.NotPublic : TypeAttributes.Public) | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            IsHosted ? HostedType("ProgramInstance") : ObjectType);
        if (!HasStateArgument)
        {
            return null;
        }

        var constructor = new MethodDef
        {
            Name = ".ctor",
            Attributes = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            Signature = Signature.Method(SigType.Void, [], hasThis: true),
        };
        _state.Methods.Add(constructor);
        if (IsHosted)
        {
            DefineInstance();
        }

        return constructor;
    }

    private void EmitStateConstructor(MethodDef constructor)
    {
        var il = new ILBuilder();
        il.LoadArgument(0);
        il.EmitToken(ILOpCode.Call, Writer.GetMemberReference(_state.BaseType, ".ctor", Signature.Method(SigType.Void, [], hasThis: true)), 1, 0);
        il.Emit(ILOpCode.Ret);
        constructor.Body = il.Assemble();
    }

    /// <summary>The functions the program defines: every definition that its symbols resolve to, in the order of the link.</summary>
    private List<DefinedFunction> DefinedFunctions()
    {
        var functions = new List<DefinedFunction>();
        var seen = new HashSet<Function>();
        foreach (var source in Program.Modules)
        {
            foreach (var function in source.Functions)
            {
                if (!function.IsDeclaration && function.Resolved == function && Program.ResolveFunction(function) is DefinedFunction target && seen.Add(function))
                {
                    functions.Add(target);
                }
            }
        }

        return functions;
    }

    /// <summary>
    /// Has the program call by name what it calls through variables that hold no other function (<see cref="KnownPointers"/>).
    /// (Not for Rulidot's host: a kernel's modules, which are other programs, may store to its variables)
    /// </summary>
    private void CallKnownPointers()
    {
        (int calls, _twoCallees) = KnownPointers.Run(Program, DefinedFunctions(), (function, type) =>
            function.Type.IsVarArg == type.IsVarArg && Lower(function.Type).Equals(Lower(type)) && !function.Function.TakesRegisters);
        if (calls + _twoCallees.Count > 0)
        {
            _logger.LogInformation(
                "{Calls} calls through pointers that hold one function call it by its name, and {Others} call one of two", calls, _twoCallees.Count);
        }
    }

    /// <summary>Puts the instructions of short pieces of inline assembly where the program calls them (<see cref="AssemblyInPlace"/>).</summary>
    private void PutAssemblyInPlace()
    {
        if (Options.Inlining.Enabled && AssemblyInPlace.Run(Program, DefinedFunctions()) is > 0 and int calls)
        {
            _logger.LogInformation("{Calls} pieces of inline assembly are compiled as a part of the functions that they are in", calls);
        }
    }

    /// <summary>Has functions that give two integers or pointers return them in registers (<see cref="ResultsInRegisters"/>).</summary>
    private void ReturnInRegisters()
    {
        if (UsesHostAddresses && ResultsInRegisters.Run(Program, Aggregates, DefinedFunctions()) is > 0 and int functions)
        {
            _logger.LogInformation("{Functions} functions return two values in registers", functions);
        }
    }

    private Dictionary<CallInst, DefinedFunction[]>? _twoCallees;

    /// <summary>The two functions of which a call through a pointer calls one, where that is known.</summary>
    public DefinedFunction[]? CalleesOf(CallInst call) => _twoCallees?.GetValueOrDefault(call);

    private ComparedValues? _compared;

    /// <summary>The arguments and results of the program's functions that may be made of comparisons.</summary>
    public ComparedValues Compared => _compared!;

    /// <summary>
    /// Declares a method for every function, so many to a class. Two modules may each have a function of one name
    /// that is local to them: the first has the name, and one after it the name with its number.
    /// </summary>
    /// <param name="names">The names that are taken already.</param>
    /// <param name="firstNumber">The number of the first function: after those of whatever is numbered before them.</param>
    private void DeclareFunctions(List<DefinedFunction> functions, HashSet<string> names, int firstNumber)
    {
        for (int i = 0; i < functions.Count; i++)
        {
            var target = functions[i];
            var signature = Lower(target.Type);
            var method = DeclareFunction(i, UniqueName(names, target.Name, firstNumber + i), signature);
            _classes[^1].Functions.Add((target, method));
            _methods[target.Function] = method;
            DeclareForInlining(target.Function, method, ArgumentCount(signature));
        }
    }

    private static string UniqueName(HashSet<string> names, string name, int number)
    {
        if (!names.Add(name))
        {
            name = $"{name}#{number}";
            names.Add(name);
        }

        return name;
    }

    /// <summary>Declares the method of the function at a position among the program's, in the class that position is in.</summary>
    private MethodDef DeclareFunction(int position, string name, FunctionSignature signature)
    {
        if (position % Options.FunctionsPerClass == 0)
        {
            _classes.Add((Writer.DefineType(_namespace, "F" + _classes.Count, InnerClass, ObjectType), []));
        }

        var method = new MethodDef
        {
            Name = name,
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = MethodSignature(signature),
        };
        _classes[^1].Class.Methods.Add(method);
        return method;
    }

    /// <summary>
    /// Compiles every function's body, and returns how many there were and how many bytes of CIL they are. A
    /// function that has something that is not compiled is reported and left without code.
    /// </summary>
    private (int Functions, long CodeBytes) CompileBodies()
    {
        int compiled = 0;
        long codeBytes = 0;
        CountCallSites();
        _compared = ComparedValues.Of(Program, _methods.Keys, CalleesOf);
        var constants = new ConstantsInPlace(Program);
        foreach (var (_, classFunctions) in _classes)
        {
            foreach (var (target, method) in classFunctions)
            {
                try
                {
                    _compiling = _inlining[_inliningPositions[target.Function]].Facts;
                    var waysToPads = WaysToPads.Divide(target.Function);
                    BitsOfVectors.Run(target.Function);
                    ShortComparisons.Run(target.Function);
                    BytesAsNumbers.Run(target.Function);
                    BitsOfFoundBytes.Run(target.Function);
                    ExtremesOfVectors.Run(target.Function);
                    VectorNarrowing.Run(target.Function);
                    NarrowComputations.Run(target.Function);
                    Widenings.Run(target.Function);
                    ElementSums.Run(target.Function);
                    AdjacentDifferences.Run(target.Function);
                    PointLanes.Run(target.Function);
                    if (UsesHostAddresses)
                    {
                        ConstantsOfAddresses.Run(Program, target.Function);
                    }

                    VectorGroups.Run(target.Function);
                    VectorExpansions.Run(target.Function);
                    FunctionLowering.Lower(this, target.Function);
                    constants.Run(target.Function);
                    IntegersOfTwoWords.Run(target.Function);
                    VectorDivisions.Run(target.Function);
                    VectorIdioms.Run(target.Function);
                    if (UsesHostAddresses)
                    {
                        JoinedStores.Run(target.Function);
                    }

                    ShuffleCombining.Run(target.Function);
                    FusedOperations.Run(target.Function);
                    CipherRounds.Run(target.Function);
                    SubtractionPacking.Run(this, target.Function);
                    ChecksumSums.Run(target.Function);
                    ChecksumLoops.Run(this, target.Function);
                    CountsOfShifts.Run(target.Function);
                    ShiftsByOneCount.Run(target.Function);
                    BlockTables.Run(target.Function);
                    LowestBits.Run(target.Function, withTables: UsesHostAddresses);
                    var flow = new FunctionControlFlow(target.Function);
                    if (UsesHostAddresses)
                    {
                        EntriesOfLoops.Run(flow, Options.MethodLimits);
                    }

                    WaysToSwitches.Run(target.Function);
                    PhisApart.Run(target.Function);
                    ValuesKnownOnWays.Run(target.Function);
                    SteppedProducts.Run(this, flow);
                    LateNumbersLast.Run(flow);
                    DigitsWithoutJumps.Run(this, flow);
                    ChoicesWithoutJumps.Run(this, flow);
                    if (UsesHostAddresses)
                    {
                        EndsOfLoops.Run(flow);
                        NumbersHeldWide.Run(flow);
                        WideComputations.Run(flow);
                        WidenedWhereMade.Run(target.Function);
                    }

                    ValuesAtUses.Run(this, flow);
                    CutProducts.Run(flow);
                    TablesBeforeLoops.Run(this, flow);
                    ValuesInBranches.Run(this, flow);
                    StepsAfterUses.Run(target.Function);
                    waysToPads?.Join();
                    JumpTargets.Run(this, target.Function);

                    // Again where the method has more locals than are good for it, and where it is past what the JIT
                    // optimizes: as several methods then
                    bool sharesLocals = !UsesHostAddresses || _compiling.CallsItself, isToBeInlined = false;
                    var writtenOnce = sharesLocals ? null : ValuesWrittenOnce.Run(flow);
                    for (MethodPlan? plan = null; ;)
                    {
                        _compiling.Calls.Clear();
                        _compiling.Helpers = 0;
                        var compiler = new FunctionCompiler(this, target.Function, plan, sharesLocals);
                        compiler.Compile(method);
                        if (plan is null && !sharesLocals && !isToBeInlined)
                        {
                            bool hasTooMany = HasTooManyLocals(method);
                            isToBeInlined = !hasTooMany && IsInlinedWithFewLocals(method, compiler.LocalsNotShared);
                            if (hasTooMany || isToBeInlined)
                            {
                                sharesLocals = true;
                                writtenOnce?.TakeBack();
                                continue;
                            }
                        }
                        else if (plan is null && sharesLocals && isToBeInlined && !IsOfInlinedSize(method.Body))
                        {
                            sharesLocals = false;
                            writtenOnce = ValuesWrittenOnce.Run(flow);
                            continue;
                        }

                        _compiling.HasLocalsNotShared = !sharesLocals;
                        plan = compiler.NextPlan;
                        if (plan is null)
                        {
                            if (compiler.Methods > 1)
                            {
                                _logger.LogInformation(
                                    "'{Name}' is compiled as {Methods} methods: as one it is more than the JIT optimizes, or has more helpers than it inlines",
                                    method.Name, compiler.Methods);
                            }

                            break;
                        }
                    }
                }
                catch (CompileException e)
                {
                    Report(target.Function, e.Message);
                }
                finally
                {
                    _compiling = null;
                }

                compiled++;
                codeBytes += method.Body?.Code.Length ?? 0;
            }
        }

        // Every function was looked at: what any of them has that is not compiled is said at once
        ThrowIfProblems();
        PlanInlining();
        return (compiled, codeBytes);
    }

    private void CompileForRilica(Stream output)
    {
        var timer = Stopwatch.StartNew();
        CheckSignatures();
        CheckCalls();
        CheckImports();
        CallKnownPointers();
        PutAssemblyInPlace();

        // (after that: what a piece of assembly gives is taken from it as it is)
        ReturnInRegisters();
        SignalLook = SignalLooks.Run(DefinedFunctions());
        var stateConstructor = DefineState();

        MemoryField = AddStateField("Memory", SigType.NativeInt);
        if (!UsesHostAddresses)
        {
            MaskField = AddStateField("MemoryMask", SigType.Int64);
            MemoryObjectField = AddStateField("LinearMemory", SigType.Class(MemoryType));
        }

        if (!UsesHostAddresses)
        {
            TableField = AddStateField("Table", SigType.NativeInt);
        }

        FunctionsField = AddStateField("Functions", SigType.Class(TableType));
        BarrierField = AddStateField("Barrier", SigType.Int32);
        ScanRegisterGlobals();
        FindThreadPointer();
        DefineThreadLocals();

        DeclareFunctions(DefinedFunctions(), new HashSet<string>(StringComparer.Ordinal) { "__fill" }, firstNumber: 0);

        var fills = new List<MethodDef>();
        foreach (var (type, _) in _classes)
        {
            var fill = new MethodDef
            {
                Name = "__fill",
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = Signature.Method(SigType.Void, [SigType.Class(TableType)]),
            };
            type.Methods.Add(fill);
            fills.Add(fill);
        }

        _imports = Writer.DefineType(_namespace, "Imports", HasUnboundImports ? StaticClass : InnerClass, ObjectType);
        DeclareImports();
        var importsFill = new MethodDef
        {
            Name = "__fill",
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(SigType.Void, [SigType.Class(TableType)]),
        };
        _imports.Methods.Add(importsFill);

        DefineDescribedTypes();
        FindTypedExports();
        DefineVariableArgument();

        // (without BeforeFieldInit, a first call of an export is what runs the type's initializer, and nothing before it)
        var exports = Writer.DefineType(_namespace, "Exports", InitializesItself ? StaticClass & ~TypeAttributes.BeforeFieldInit : IsHosted ? InnerClass : StaticClass, ObjectType);
        _exportMethods = DeclareExports(exports);
        if (InitializesItself)
        {
            DefineExportsInitializer(exports);
        }

        DefineFunctionPointers();
        byte[] image = SerializeImage(), relocations = SerializeRelocations();
        var imageType = DefineDataType("DataImage", image);
        var relocationsType = UsesHostAddresses ? DefineDataType("DataRelocations", relocations) : null;
        var data = Writer.DefineType(_namespace, "Data", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, ObjectType);
        var imageField = AddData(data, "Image", imageType, image);
        var relocationsField = relocationsType is null ? null : AddData(data, "Relocations", relocationsType, relocations);
        var once = InitializesItself ? DefineOnce() : default;
        DefineMain();
        DefineHostedClass();

        var module = Writer.DefineType(_namespace, "Module", InitializesItself || _main is not null || IsHosted ? InnerClass : StaticClass, ObjectType);
        module.Fields.Add(Literal(UsesHostAddresses ? "ImageSize" : "MemoryMinimum", SigType.Int64, Program.MemoryEnd));
        module.Fields.Add(Literal("TableSize", SigType.Int32, TableSize));
        // With the state as an object, Initialize returns the instance it made, and Attach makes a further one on a
        // memory that an instance has initialized already. (With addresses of the host that is the data of an instance,
        // so Attach takes the instance)
        var initialize = new MethodDef
        {
            Name = "Initialize",
            Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            Signature = Signature.Method(HasStateArgument ? StateSig : SigType.Void, UsesHostAddresses ? [] : [SigType.Class(MemoryType)]),
        };
        module.Methods.Add(initialize);
        MethodDef? attach = null;
        if (HasStateArgument)
        {
            attach = new MethodDef
            {
                Name = "Attach",
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = Signature.Method(StateSig, [UsesHostAddresses ? StateSig : SigType.Class(MemoryType)]),
            };
            module.Methods.Add(attach);
        }

        var @base = once.Run is null ? null : AddBaseProperty(module);
        DefineCallsByRegisters(module);

        Writer.AssignHandles();
        PrepareImportTokens();

        var (compiled, codeBytes) = CompileBodies();
        for (int i = 0; i < _classes.Count; i++)
        {
            EmitFill(fills[i], _classes[i].Functions.Select(f => ((FunctionTarget)f.Target, f.Method.Token)));
        }

        EmitImportThunks();
        EmitFill(importsFill, Program.Imports.Select(import => ((FunctionTarget)import, ImportToken(import))));
        EmitExports(_exportMethods);
        EmitConversions();
        EmitFunctionPointers(initialize);
        EmitCallbackTypes(initialize);
        EmitCallsByRegisters();
        if (stateConstructor is not null)
        {
            EmitStateConstructor(stateConstructor);
        }

        EmitThreadLocals();
        if (once.Run is not null)
        {
            EmitOnce(once.Run, initialize, @base!);
            EmitExportsInitializer(initialize);
        }

        EmitInitialize(once.Initializer ?? initialize, fills, importsFill, imageField, image.Length, relocationsField, stateConstructor, loadImage: true);
        if (attach is not null)
        {
            EmitInitialize(attach, fills, importsFill, imageField, image.Length, relocationsField, stateConstructor, loadImage: false);
        }

        EmitMain(initialize);
        EmitHosted(initialize);
        WriteAssembly(output);
        _logger.LogInformation(
            "Compiled {Functions} functions to {Bytes} bytes of CIL in {Classes} classes, {Types} types of function, {Inlined} to inline and {Never} not to, in {Elapsed} ms",
            compiled, codeBytes, _classes.Count, _typeIds.Count, _inliningSummary.Inlined, _inliningSummary.Never, timer.ElapsedMilliseconds);
    }

    /// <summary>A type as large as bytes that the assembly's file has: that of the field they are the content of.</summary>
    private TypeDef DefineDataType(string name, byte[] content) => Writer.DefineType(
        _namespace,
        name,
        TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.ExplicitLayout | TypeAttributes.BeforeFieldInit,
        Writer.GetTypeReference(_systemRuntime, "System", "ValueType"),
        layoutSize: Math.Max(content.Length, 1));

    private static FieldDef AddData(TypeDef data, string name, TypeDef type, byte[] content)
    {
        var field = new FieldDef
        {
            Name = name,
            Attributes = FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly | FieldAttributes.HasFieldRVA,
            Signature = Signature.Field(SigType.ValueType(type.Handle)),
            Data = content.Length > 0 ? content : [0],
        };
        data.Fields.Add(field);
        return field;
    }

    private FieldDef AddStateField(string name, SigType type)
    {
        var field = new FieldDef
        {
            Name = name,
            Attributes = HasStateArgument ? FieldAttributes.Public : FieldAttributes.Public | FieldAttributes.Static,
            Signature = Signature.Field(type),
        };
        _state.Fields.Add(field);
        return field;
    }

    private static FieldDef Literal(string name, SigType type, object? value) => new()
    {
        Name = name,
        Attributes = FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
        Signature = Signature.Field(type),
        Constant = value,
    };

    /// <summary>
    /// Finds the register globals the program names: in inline assembly (<c>global.get current</c>), by the functions
    /// that stand for them, and in the declarations of module-level assembly (<c>.globaltype current, i64</c>).
    /// </summary>
    private void ScanRegisterGlobals()
    {
        void Add(string name, CilType type)
        {
            if (_registerGlobals.TryGetValue(name, out var existing))
            {
                if (existing.Type != type)
                {
                    throw new CompileException($"the register global '{name}' is used as {existing.Type} and as {type}");
                }

                return;
            }

            // (Rulidot's host knows a global by its number)
            string field = Options.Host == HostKind.Rulidot ? $"G{_registerGlobalOrder.Count}" : name;
            var global = new RegisterGlobal(name, type, AddStateField(field, Sig(type)));
            _registerGlobals[name] = global;
            _registerGlobalOrder.Add(global);
        }

        // The stack pointer is the compiler's own: every frame is made with it, where frames are in the memory
        if (!UsesHostAddresses)
        {
            Add(StackPointerName, PointerType);
        }

        foreach (var module in Program.Modules)
        {
            foreach (string line in module.ModuleAsm.Split('\n'))
            {
                var words = line.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 3 && words[0] == ".globaltype")
                {
                    Add(words[1], words[2] == "i32" ? CilType.I4 : CilType.I8);
                }
            }

            foreach (var function in module.Functions)
            {
                if (function.Name!.StartsWith(GlobalGetPrefix, StringComparison.Ordinal))
                {
                    Add(function.Name[GlobalGetPrefix.Length..], CilTypes.Of(function.FunctionType.Return));
                }
                else if (function.Name.StartsWith(GlobalSetPrefix, StringComparison.Ordinal) && function.FunctionType.Params.Length == 1)
                {
                    Add(function.Name[GlobalSetPrefix.Length..], CilTypes.Of(function.FunctionType.Params[0]));
                }

                foreach (var block in function.Blocks)
                {
                    foreach (var instruction in block.Instructions)
                    {
                        // (assembly that is not supported is reported when its function is compiled)
                        if (instruction is CallInst { Callee: InlineAsm asm } call && InlineAssembly.TryParse(asm) is { Global: { } name } parsed)
                        {
                            Add(name, CilTypes.Of(parsed.IsGet ? call.Type : call.Operands[0].Type));
                        }
                    }
                }
            }
        }
    }

    // ---- Imports ----

    private readonly Dictionary<string, AssemblyReferenceHandle> _hostAssemblies = new(StringComparer.Ordinal);

    /// <summary>The reference to a type of the host's.</summary>
    private TypeReferenceHandle HostType(ImportBinding binding)
    {
        if (!_hostAssemblies.TryGetValue(binding.AssemblyName, out var assembly))
        {
            _hostAssemblies[binding.AssemblyName] = assembly = binding.AssemblyName == Options.RuntimeAssemblyName
                ? _runtime
                : Writer.AddAssemblyReference(binding.AssemblyName, new Version(0, 0, 0, 0));
        }

        int split = binding.TypeName.LastIndexOf('.');
        return Writer.GetTypeReference(assembly, split < 0 ? "" : binding.TypeName[..split], binding.TypeName[(split + 1)..]);
    }

    private void DeclareImports()
    {
        foreach (var import in Program.Imports)
        {
            var signature = Lower(import.Type);
            int hostMethod = 0;
            if (Options.ImportBindings.TryGetValue(import.ImportModule, out var binding))
            {
                // A static method of the host's type, named as the import
                hostMethod = Writer.GetMemberReference(HostType(binding), import.ImportName, TakesInstance(binding) ? MethodSignature(signature, InstanceSig) : HostSignature(signature));
                if (!HasStateArgument)
                {
                    _importTokens[import] = hostMethod;
                    continue;
                }
            }

            // A method of the program's own that calls the host: through the pointer the host stored where no type is
            // bound, and for every import where the program's methods take the state, which the host's do not
            FieldDef? slot = null;
            if (hostMethod == 0)
            {
                slot = new FieldDef
                {
                    Name = $"{import.ImportModule}.{import.ImportName}",
                    Attributes = FieldAttributes.Public | FieldAttributes.Static,
                    Signature = Signature.Field(SigType.NativeInt),
                };
                _imports.Fields.Add(slot);
            }

            var thunk = new MethodDef
            {
                Name = import.Name,
                Attributes = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed | MethodImplAttributes.AggressiveInlining,
                Signature = MethodSignature(signature),
            };
            _imports.Methods.Add(thunk);
            _importThunks.Add((import, slot, hostMethod, thunk));
        }
    }

    private void EmitImportThunks()
    {
        foreach (var (import, slot, hostMethod, thunk) in _importThunks)
        {
            var signature = Lower(import.Type);
            var il = new ILBuilder();
            if (slot is not null)
            {
                var bound = il.DefineLabel();
                il.EmitToken(ILOpCode.Ldsfld, slot.Token, 0, 1);
                il.Branch(ILOpCode.Brtrue, bound);
                il.EmitToken(ILOpCode.Ldstr, Writer.GetUserString($"{import.ImportModule}.{import.ImportName}"), 0, 1);
                il.EmitToken(ILOpCode.Call, Ops("UnboundImport", SigType.Class(ExceptionType), SigType.String), 1, 1);
                il.Emit(ILOpCode.Throw);
                il.MarkLabel(bound);
            }

            // The host's function takes the function's own arguments: the state, if it is one, is passed on only where the host
            // knows a run of the program by it
            int arguments = signature.Parameters.Length +
                (slot is null && Options.ImportBindings.TryGetValue(import.ImportModule, out var binding) && TakesInstance(binding) ? 1 : 0);
            for (int i = 0; i < arguments; i++)
            {
                il.LoadArgument(i);
            }

            int results = signature.Return == CilType.Void ? 0 : 1;
            if (slot is not null)
            {
                il.EmitToken(ILOpCode.Ldsfld, slot.Token, 0, 1);
                il.EmitToken(ILOpCode.Calli, Writer.GetStandaloneSignature(HostSignature(signature)), signature.Parameters.Length + 1, results);
            }
            else
            {
                il.EmitToken(ILOpCode.Call, hostMethod, arguments, results);
            }

            il.Emit(ILOpCode.Ret);
            thunk.Body = il.Assemble();
        }
    }

    /// <summary>
    /// The tokens of imports are known before the functions are compiled: those of thunks once handles are assigned.
    /// </summary>
    private void PrepareImportTokens()
    {
        foreach (var (import, _, _, thunk) in _importThunks)
        {
            _importTokens[import] = thunk.Token;
        }
    }

    // ---- Exports ----

    private List<(FunctionExport Export, MethodDef Method)> _exportMethods = [];

    private List<(FunctionExport Export, MethodDef Method)> DeclareExports(TypeDef exports)
    {
        var methods = new List<(FunctionExport, MethodDef)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var export in Program.FunctionExports)
        {
            if (!names.Add(export.Name))
            {
                continue;
            }

            var typed = _typedExports.GetValueOrDefault(export.Name);
            var method = new MethodDef
            {
                Name = export.Name,
                Attributes = (IsStart(export) || IsMain(export) ? MethodAttributes.Assembly : MethodAttributes.Public) | MethodAttributes.Static | MethodAttributes.HideBySig,
                Signature = typed is not null ? SignatureOf(typed) : UsesHostAddresses ? PointerSignature(export.Target.Type) : MethodSignature(Lower(export.Target.Type)),
                Parameters = typed is not null ? ParametersOf(typed) : [],
            };
            exports.Methods.Add(method);
            methods.Add((export, method));
        }

        foreach (var export in Program.AddressExports)
        {
            if (!names.Add(export.Name))
            {
                continue;
            }

            if (UsesHostAddresses)
            {
                exports.Methods.Add(DefineAddressExport(export));
            }
            else
            {
                exports.Fields.Add(Literal(export.Name, SigType.Int64, export.Address));
            }
        }

        return methods;
    }

    private void EmitExports(List<(FunctionExport Export, MethodDef Method)> exports)
    {
        foreach (var (export, method) in exports)
        {
            if (_typedExports.TryGetValue(export.Name, out var typed))
            {
                EmitTypedExport(export, typed, method);
                continue;
            }

            var signature = Lower(export.Target.Type);
            var il = new ILBuilder();
            var locals = new List<SigType>();
            int arguments = ArgumentCount(signature);
            var guard = BeginGuard(il, export.Target, locals);
            for (int i = 0; i < arguments; i++)
            {
                il.LoadArgument(i);
                if (UsesHostAddresses && IsPointerParameter(export.Target.Type, i))
                {
                    il.Emit(ILOpCode.Conv_u8);
                }
            }

            int token = export.Target is DefinedFunction defined ? MethodToken(defined) : ImportToken((ImportedFunction)export.Target);
            il.EmitToken(ILOpCode.Call, token, arguments, signature.Return == CilType.Void ? 0 : 1);
            if (UsesHostAddresses && ReturnsPointer(export.Target.Type))
            {
                il.Emit(ILOpCode.Conv_u);
            }
            else if (Lowered(export.Target.Type).Return is IntType { Bits: 1 })
            {
                // (of a bool, only this bit has a value inside of the program. Compilers for the target clear the others too)
                il.LoadConstant(1);
                il.Emit(ILOpCode.And);
            }

            if (guard is { } begun)
            {
                EndGuard(il, begun);
            }

            il.Emit(ILOpCode.Ret);
            method.LocalsSignature = locals.Count > 0 ? Signature.Locals(locals) : null;
            method.LocalCount = locals.Count;
            method.Body = il.Assemble();
        }

        EmitAddressExports();
    }

    /// <summary>What an export has around the call of the program's function (<see cref="BeginGuard"/>).</summary>
    /// <param name="End">Where it goes on when the call has returned.</param>
    /// <param name="Result">The local of what the function returned, or -1.</param>
    /// <param name="Stack">The local of the stack pointer that the program is left with, or -1.</param>
    /// <param name="State">The argument that is the program's state, or -1 where that is in static fields.</param>
    private readonly record struct Guard(ILLabel End, int Result, int Stack, int State);

    /// <summary>
    /// Begins what is to be put right however the call of an export ends. A program with a stack pointer of its own gets that
    /// back as it was when an exception leaves it: that passes the functions that would see to it, and who catches it may call
    /// the program again. And a program that one thread at a time runs has a lock to give back. Null where there is neither.
    /// </summary>
    /// <param name="locals">The locals of the method, to which the guard's are added.</param>
    private Guard? BeginGuard(ILBuilder il, FunctionTarget target, List<SigType> locals)
    {
        var type = target.Type;
        bool hasStack = _registerGlobals.ContainsKey(StackPointerName) && target is DefinedFunction defined && MayLeaveStack(defined.Function);
        if (!hasStack && !HoldsLock)
        {
            return null;
        }

        var signature = Lower(type);
        int result = -1, stack = -1;
        if (signature.Return != CilType.Void)
        {
            result = locals.Count;
            locals.Add(UsesHostAddresses && ReturnsPointer(type) ? s_pointer : Sig(signature.Return));
        }

        if (hasStack)
        {
            stack = locals.Count;
            locals.Add(Sig(PointerType));
        }

        if (HoldsLock)
        {
            il.EmitToken(ILOpCode.Ldsfld, _exportsLock!.Token, 0, 1);
            il.EmitToken(ILOpCode.Callvirt, LockMethod("Enter"), 1, 0);
        }

        var guard = new Guard(il.DefineLabel(), result, stack, HasStateArgument ? ArgumentCount(signature) - 1 : -1);
        EmitNoteStack(il, guard);
        il.BeginTry();
        return guard;
    }

    /// <summary>
    /// Whether an exception may leave the stack pointer of the program elsewhere than it was when the function was called: one
    /// that calls nothing and has no variable of a size known only at run time does not move it, and its export stays what the
    /// JIT inlines.
    /// </summary>
    private static bool MayLeaveStack(Function function) =>
        function.Blocks.Any(static block => block.Instructions.Any(static instruction => instruction is CallInst or AllocaInst));

    private void EndGuard(ILBuilder il, Guard guard)
    {
        if (guard.Result >= 0)
        {
            il.StoreLocal(guard.Result);
        }

        // (a function that has returned may have moved the stack pointer for its caller, who wants room for something)
        EmitNoteStack(il, guard);
        il.Branch(ILOpCode.Leave, guard.End);
        il.BeginFinally();
        if (guard.Stack >= 0)
        {
            if (guard.State >= 0)
            {
                il.LoadArgument(guard.State);
                il.LoadLocal(guard.Stack);
                il.EmitToken(ILOpCode.Stfld, StackPointer.Field.Token, 2, 0);
            }
            else
            {
                il.LoadLocal(guard.Stack);
                il.EmitToken(ILOpCode.Stsfld, StackPointer.Field.Token, 1, 0);
            }
        }

        if (HoldsLock)
        {
            il.EmitToken(ILOpCode.Ldsfld, _exportsLock!.Token, 0, 1);
            il.EmitToken(ILOpCode.Callvirt, LockMethod("Exit"), 1, 0);
        }

        il.EndFinally();
        il.MarkLabel(guard.End);
        if (guard.Result >= 0)
        {
            il.LoadLocal(guard.Result);
        }
    }

    /// <summary>Notes the stack pointer as what the program is left with.</summary>
    private void EmitNoteStack(ILBuilder il, Guard guard)
    {
        if (guard.Stack < 0)
        {
            return;
        }

        if (guard.State >= 0)
        {
            il.LoadArgument(guard.State);
            il.EmitToken(ILOpCode.Ldfld, StackPointer.Field.Token, 1, 1);
        }
        else
        {
            il.EmitToken(ILOpCode.Ldsfld, StackPointer.Field.Token, 0, 1);
        }

        il.StoreLocal(guard.Stack);
    }

    // ---- The table, the image, the start ----

    private void EmitFill(MethodDef fill, IEnumerable<(FunctionTarget Target, int Token)> functions)
    {
        int set = SetOfTable();
        var il = new ILBuilder();
        foreach (var (target, token) in functions)
        {
            if (target.TableIndex == 0)
            {
                continue;
            }

            il.LoadArgument(0);
            EmitSetEntry(il, set, target.TableIndex, target, token);
        }

        il.Emit(ILOpCode.Ret);
        fill.Body = il.Assemble();
    }

    private int SetOfTable() =>
        Writer.GetMemberReference(TableType, "Set", Signature.Method(SigType.Void, [SigType.Int32, SigType.NativeInt, SigType.Int32], hasThis: true));

    /// <summary>Has the function table, which is on the stack, take a function for an entry.</summary>
    private void EmitSetEntry(ILBuilder il, int set, int index, FunctionTarget target, int token)
    {
        il.LoadConstant(index);
        il.EmitToken(ILOpCode.Ldftn, token, 0, 1);
        var function = target is DefinedFunction defined ? defined.Function : ((ImportedFunction)target).Declaration;
        il.LoadConstant(TypeIdInTable(function.TakesRegisters ? RegistersSignature : Lower(target.Type)));
        if (function.CallShape == 0)
        {
            il.EmitToken(ILOpCode.Callvirt, set, 4, 0);
            return;
        }

        il.LoadConstant(function.CallShape);
        il.EmitToken(
            ILOpCode.Callvirt,
            Writer.GetMemberReference(TableType, "Set", Signature.Method(SigType.Void, [SigType.Int32, SigType.NativeInt, SigType.Int32, SigType.Int32], hasThis: true)), 5, 0);
    }

    /// <summary>The signature of functions that take the registers of a machine, which no other has (<see cref="Function.TakesRegisters"/>).</summary>
    public FunctionSignature RegistersSignature => new(CilType.Void, [PointerType], TakesRegisters: true);

    /// <summary>The image of the initial memory: each segment as its address, its length and its bytes.</summary>
    private byte[] SerializeImage()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var segment in Program.DataSegments)
        {
            writer.Write(segment.Address);
            writer.Write((long)segment.Bytes.Length);
            writer.Write(segment.Bytes);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private void EmitInitialize(
        MethodDef initialize, List<MethodDef> fills, MethodDef importsFill, FieldDef image, int imageLength, FieldDef? relocations, MethodDef? stateConstructor, bool loadImage)
    {
        int Getter(TypeReferenceHandle type, string name, SigType returns) =>
            Writer.GetMemberReference(type, name, Signature.Method(returns, [], hasThis: true));

        var il = new ILBuilder();
        if (CutsAddresses)
        {
            // Before anything is made of it: a memory with bytes that the pointers are cut short of is not taken
            il.LoadArgument(0);
            il.LoadConstant(ReachOf32Bits);
            il.EmitToken(ILOpCode.Call, Ops("CheckMemoryReach", SigType.Void, SigType.Class(MemoryType), SigType.Int64), 2, 0);
        }

        // The state: the static fields, or a new object, which is on the stack while its fields are set
        bool isObject = stateConstructor is not null;
        if (isObject)
        {
            il.EmitToken(ILOpCode.Newobj, stateConstructor!.Token, 0, 1);
        }

        void Store(FieldDef field, Action value)
        {
            if (isObject)
            {
                il.Emit(ILOpCode.Dup);
                value();
                il.EmitToken(ILOpCode.Stfld, field.Token, 2, 0);
            }
            else
            {
                value();
                il.EmitToken(ILOpCode.Stsfld, field.Token, 1, 0);
            }
        }

        void Load(FieldDef field)
        {
            if (isObject)
            {
                il.Emit(ILOpCode.Dup);
                il.EmitToken(ILOpCode.Ldfld, field.Token, 1, 1);
            }
            else
            {
                il.EmitToken(ILOpCode.Ldsfld, field.Token, 0, 1);
            }
        }

        void FromMemory(FieldDef field, string getter, SigType type) => Store(field, () =>
        {
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Callvirt, Getter(MemoryType, getter, type), 1, 1);
        });

        if (UsesHostAddresses)
        {
            Store(MemoryField, () =>
            {
                if (loadImage)
                {
                    EmitCreateImage(il, image, imageLength, relocations!);
                }
                else
                {
                    il.LoadArgument(0);
                    il.EmitToken(ILOpCode.Ldfld, MemoryField.Token, 1, 1);
                }
            });
        }
        else
        {
            FromMemory(MemoryField, "get_Pointer", SigType.NativeInt);
            FromMemory(MaskField, "get_AddressMask", SigType.Int64);
            Store(MemoryObjectField!, () => il.LoadArgument(0));
        }

        if (UsesHostAddresses && !loadImage)
        {
            // The table is a part of the data: each state that has these has the functions in it as well
            Store(FunctionsField, () =>
            {
                il.LoadArgument(0);
                il.EmitToken(ILOpCode.Ldfld, FunctionsField.Token, 1, 1);
            });
        }
        else
        {
            Store(FunctionsField, () =>
            {
                List<SigType> parameters = [];
                if (UsesHostAddresses)
                {
                    // (the place first: with an object, that is loaded from what is on top of the stack)
                    Load(MemoryField);
                    parameters.Add(SigType.NativeInt);
                }

                il.LoadConstant(TableSize - _callbackSlots);
                parameters.Add(SigType.Int32);
                if (UsesHostAddresses || _callbackSlots > 0)
                {
                    il.LoadConstant(_callbackSlots);
                    parameters.Add(SigType.Int32);
                }

                il.EmitToken(
                    ILOpCode.Newobj, Writer.GetMemberReference(TableType, ".ctor", Signature.Method(SigType.Void, [.. parameters], hasThis: true)), parameters.Count, 1);
            });
            if (TableField is not null)
            {
                Store(TableField, () =>
                {
                    Load(FunctionsField);
                    il.EmitToken(ILOpCode.Callvirt, Getter(TableType, "get_Address", SigType.NativeInt), 1, 1);
                });
            }

            foreach (var fill in fills.Append(importsFill))
            {
                Load(FunctionsField);
                il.EmitToken(ILOpCode.Call, fill.Token, 1, 0);
            }
        }

        if (imageLength > 0 && loadImage && !UsesHostAddresses)
        {
            il.EmitToken(ILOpCode.Ldsflda, image.Token, 0, 1);
            il.Emit(ILOpCode.Conv_u);
            il.LoadConstant((long)imageLength);
            il.LoadArgument(0);
            il.EmitToken(ILOpCode.Call, Ops("LoadImage", SigType.Void, SigType.NativeInt, SigType.Int64, SigType.Class(MemoryType)), 3, 0);
        }

        // Where the script (or the default layout) says the stack begins; a kernel sets its own
        if (_registerGlobals.ContainsKey(StackPointerName) && Program.ScriptSymbols.TryGetValue(StackPointerName, out long stack))
        {
            Store(StackPointer.Field, () =>
            {
                if (UsesHostAddresses)
                {
                    // (the place first: with an object, that is loaded from what is on top of the stack)
                    Load(MemoryField);
                    il.Emit(ILOpCode.Conv_u8);
                    il.LoadConstant(stack);
                    il.Emit(ILOpCode.Add);
                }
                else if (PointerType == CilType.I4)
                {
                    il.LoadConstant(unchecked((int)stack));
                }
                else
                {
                    il.LoadConstant(stack);
                }
            });
        }

        il.Emit(ILOpCode.Ret);
        initialize.Body = il.Assemble();
    }
}
