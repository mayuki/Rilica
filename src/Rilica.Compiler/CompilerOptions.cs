using Rilica.Compiler.Types;

namespace Rilica.Compiler;

/// <summary>A type of the host whose static methods are the functions of an import module.</summary>
/// <param name="AssemblyName">The assembly the type is in.</param>
/// <param name="TypeName">The type's full name (<c>Namespace.Type</c>).</param>
public sealed record ImportBinding(string AssemblyName, string TypeName);

/// <summary>
/// The class by which an application runs a program inside of its own process (<see cref="CompilerOptions.Hosted"/>).
/// </summary>
/// <param name="FullName">The class's full name (<c>Namespace.Class</c>, or <c>Class</c> alone).</param>
/// <param name="HostAssembly">
/// The assembly that runs it, with the types <c>HostedProgram</c>, <c>ProgramInstance</c>, <c>ProgramOptions</c> and
/// <c>RunningProgram</c> in the namespace of its name.
/// </param>
public sealed record HostedClass(string FullName, string HostAssembly = "Rilica.LinuxSyscalls")
{
    public string Namespace => FullName.LastIndexOf('.') is >= 0 and var dot ? FullName[..dot] : "";
    public string Name => FullName[(FullName.LastIndexOf('.') + 1)..];

    /// <summary>
    /// The type for <see cref="CompilerOptions.ImportBindings"/> whose functions take one more argument than the import has,
    /// after all others: the run of the program that calls it.
    /// </summary>
    public ImportBinding Imports => new(HostAssembly, $"{HostAssembly}.HostedImports");
}

/// <summary>Where a compiled program keeps its state: the memory's address, the table, the register globals.</summary>
public enum StateMode
{
    /// <summary>In static fields. The assembly is one instance of the program each time it is loaded.</summary>
    Static,

    /// <summary>
    /// In an object that every function takes as its last argument. Several instances of the program can run on one
    /// memory, each with register globals of its own: the CPUs of a kernel for several.
    /// </summary>
    Instance,
}

/// <summary>The host that starts the assembly: what the compiler adds around the program's functions is what that host asks for.</summary>
public enum HostKind
{
    /// <summary>A host of Rilica's own runtime: <c>Module.Initialize</c>, <c>Imports</c>, <c>Exports</c>.</summary>
    Rilica,

    /// <summary>
    /// Rulidot's host, which starts an assembly of the shape that its own compiler of WebAssembly writes:
    /// <c>Wasm.State</c>, <c>Wasm.F0</c>..., <c>Wasm.Binding</c>, and the program's description as a resource
    /// (<see cref="Rulidot.RulidotOptions"/>).
    /// </summary>
    Rulidot,
}

/// <summary>
/// Whether the compiler writes which line of the source each method's code is from (a Portable PDB), and where: a
/// stack trace then names the C file and the line of each of the program's functions on it. The program has to
/// carry its debug information (<c>clang -g</c>); the code that is compiled is the same either way.
/// </summary>
public enum DebugInformation
{
    /// <summary>The lines are not written.</summary>
    None,

    /// <summary>To a file of its own beside the assembly, which the assembly names.</summary>
    Portable,

    /// <summary>Into the assembly's own file: wherever the assembly is taken, its lines go with it.</summary>
    Embedded,
}

/// <summary>Which line the code of a function that the C compiler put into another (inlined) is said to be from.</summary>
public enum InlinedLines
{
    /// <summary>
    /// The line of the call that the code stands in place of, in the function the code is in: a frame of a stack
    /// trace names a line of the function that it names, as the runtime has it for what its own JIT inlines.
    /// </summary>
    Caller,

    /// <summary>The line the code was written at, in the function that was inlined, as a line table of DWARF has it.</summary>
    Callee,
}

/// <summary>
/// What a call of a function is that its declaration says cannot be called: one that the program's header marked
/// (clang's attributes <c>warning</c> and <c>error</c>, the IR's <c>dontcall-warn</c> and <c>dontcall-error</c>). A call
/// that must be a tail call and passes the address of a variable of the caller is taken for one with a warning.
/// </summary>
public enum UnsupportedCalls
{
    /// <summary>What its mark says: a warning, or an error (<see cref="CompileException.Problems"/>).</summary>
    Warn,

    /// <summary>An error, also where the mark is of a warning.</summary>
    Error,

    /// <summary>A call like any other: it does at run time what it does.</summary>
    Ignore,
}

/// <summary>
/// How large a method may be. The JIT compiles a method that is past one of its limits without optimizing it, at
/// every tier (<c>DEFAULT_MIN_OPTS_*</c> in its <c>compiler.h</c>; it has none where code is compiled ahead), so a
/// function whose method would be past one is compiled as several methods (<see cref="Split"/>). So is one that has more
/// helpers than the JIT inlines into one method (<see cref="Locals"/>).
/// </summary>
public sealed class MethodLimits
{
    /// <summary>
    /// Whether a function whose method would be past a limit is compiled as several: the blocks that one block
    /// leads to and no other does become a method of their own, which the function's method calls.
    /// </summary>
    public bool Split { get; set; } = true;

    /// <summary>The bytes of CIL.</summary>
    public int CodeSize { get; set; } = 60_000;

    /// <summary>The instructions.</summary>
    public int Instructions { get; set; } = 20_000;

    /// <summary>The instructions that name a local or an argument.</summary>
    public int LocalReferences { get; set; } = 8_000;

    /// <summary>The blocks: the places that a branch goes to or that follow one.</summary>
    public int Blocks { get; set; } = 2_000;

    /// <summary>
    /// The locals of a method in the JIT: its own, its parameters, and those that the JIT makes for the runtime's helpers
    /// that it inlines into it. The JIT optimizes a method with more, but inlines nothing further into it from nine tenths
    /// of the 1,024 that it tracks (<c>lvaHaveManyLocals</c>): what a helper does with a vector is a call then, over which
    /// no register holds a vector. The number is an estimate, with 4 for a helper that takes or gives a vector and 2 for
    /// another (<see cref="ModuleCompiler.HelperTemporaries"/>): 2 to 5 were seen, more on x64 than on Arm64.
    /// </summary>
    public int Locals { get; set; } = 1_000;

    /// <summary>
    /// How many of them may be those for the helpers. A function that has so many of its own that no room is left for these
    /// is not taken apart for a few helpers.
    /// </summary>
    /// <param name="locals">How many locals and parameters the method has.</param>
    /// <param name="room">How much of the limit the method may take.</param>
    internal double TemporariesBeside(int locals, double room = 1) => Math.Max((Locals * room) - locals, Locals * 0.4);

    /// <summary>
    /// The instructions of the smallest part that is made a method of its own: what is smaller stays in the
    /// function's method, where it costs no call.
    /// </summary>
    public int SmallestPart { get; set; } = 96;

    /// <summary>
    /// How many times these limits a function may be with the parts that the JIT is told to inline into its method again. With 0 it is told so of
    /// none, and with 1 of those that the method has room for within the limits. The JIT looks at its limits before it inlines, so what comes of it is one optimized method. That takes it as long as
    /// the method is large, which is what it has the limits for.
    /// </summary>
    public double InlinedParts { get; set; } = 3;
}

public sealed class CompilerOptions
{
    /// <summary>The host the assembly is for.</summary>
    public HostKind Host { get; set; }

    /// <summary>Whether, and where, the lines of the source are written.</summary>
    public DebugInformation DebugInformation { get; set; }

    /// <summary>
    /// The name of the file of a Portable PDB that the assembly names, which a runtime looks for beside the assembly;
    /// the assembly's name with <c>.pdb</c> when null.
    /// </summary>
    public string? SymbolsFileName { get; set; }

    /// <summary>Which line the code of an inlined function is said to be from, where the lines are written.</summary>
    public InlinedLines InlinedLines { get; set; }

    /// <summary>What an assembly for Rulidot's host is made with; required for <see cref="HostKind.Rulidot"/>.</summary>
    public Rulidot.RulidotOptions? Rulidot { get; set; }

    /// <summary>The name of the assembly that is written.</summary>
    public string AssemblyName { get; set; } = "Rilica.Generated";

    public Version AssemblyVersion { get; set; } = new(1, 0, 0, 0);

    /// <summary>
    /// The namespace of the generated types; the assembly's name when null, and with <see cref="Hosted"/>, where nobody sees
    /// them, <c>Rilica.Hosted</c> with the assembly's name.
    /// </summary>
    public string? Namespace { get; set; }

    public StateMode StateMode { get; set; }

    /// <summary>Which functions the JIT is told to inline, and which not to.</summary>
    public InliningOptions Inlining { get; } = new();

    /// <summary>
    /// Whether several threads run the program's code at once. When they do not (a kernel for one CPU, whose tasks
    /// take turns), an atomic operation is compiled as the plain one and a fence as nothing.
    /// </summary>
    public bool Atomics { get; set; }

    /// <summary>
    /// Import modules whose functions are static methods of a type of the host: a call of such an import is a call
    /// of the method named as the import. The functions of other modules are called through pointers that the host
    /// stores before it starts the program.
    /// </summary>
    public Dictionary<string, ImportBinding> ImportBindings { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The type of the host that starts the program before the first call of any of its exports, or null: then the
    /// program's data is made at that time, and nothing of the program is run. The type has a method
    /// <c>static void Start(void* data, long size, delegate*&lt;void*, void&gt; initialize)</c>, which is given where the
    /// data is, how large it is, and the program's <c>_initialize</c>. Only for a program whose pointers are addresses
    /// of the host (<see cref="Linker.AddressModel.Host"/>) and whose state is static, and which exports
    /// <c>_initialize</c>; that is not public then.
    /// </summary>
    public ImportBinding? Start { get; set; }

    /// <summary>
    /// The type of the host that runs the program as a process, or null for an assembly without an entry point. The
    /// assembly has a <c>Main</c> then, which calls the type's <c>static int Run</c> with the arguments of the process and
    /// the program's start (<see cref="ProgramTargets.StartOf"/>, which the program exports; it is not public then), and
    /// ends with what that returns. The type's method is, for a program whose pointers are addresses of the host,
    /// <c>Run(string[] arguments, delegate*&lt;void*, void&gt; start)</c>. For one with a memory of its own it is
    /// <c>Run(string[] arguments, long minimum, delegate*&lt;LinearMemory, void&gt; initialize, delegate*&lt;long, void&gt;
    /// start)</c>, whose memory has at least the size <c>minimum</c> and is given to <c>initialize</c> first. The start of a
    /// program of WebAssembly takes nothing (<c>delegate*&lt;void&gt;</c>). With <see cref="Hosted"/> it is
    /// <c>Run(string[] arguments, delegate*&lt;ProgramInstance&gt; create)</c>, of the same assembly as the types of that.
    /// </summary>
    public ImportBinding? Main { get; set; }

    /// <summary>
    /// The class by which an application runs the program inside of its own process, several times and also at once, or null.
    /// It has the static methods <c>RunAsync</c> and <c>Start</c>, and is all that the assembly shows. The program is one that
    /// has <c>main</c>, whose pointers are addresses of the host (<see cref="Linker.AddressModel.Host"/>), and which exports its
    /// start (<see cref="ProgramTargets.StartOf"/>); its state is an object, one for each run (<see cref="StateMode.Instance"/>). What it
    /// uses of <see cref="RuntimeAssemblyName"/>, which has to be one of the <see cref="References"/>, is put into the assembly.
    /// What runs it stays an assembly of its own, since its types are the application's too, and those of all programs that it runs.
    /// With <see cref="Main"/> the program is a process by itself as well. The assembly then has with it what runs it, which has to be one
    /// of the <see cref="References"/>, and those of these that its imports are bound to or that these refer to: compressed, as resources,
    /// for where they are not beside it.
    /// </summary>
    public HostedClass? Hosted { get; set; }

    /// <summary>
    /// How many methods of its caller's the program can call through a pointer at a time (<c>Callbacks.Create</c>), for
    /// each of which the function table has an entry of 16 bytes. Null (the default):
    /// <see cref="DefaultCallbackSlots"/> where the program's pointers are addresses of the host and it has no
    /// <see cref="Main"/>, and none otherwise. A program that calls nothing through a pointer has none. Where the
    /// pointers are not addresses of the host, some also ask for the pointers to exported functions
    /// (<c>FunctionPointers</c>), which take none of these entries.
    /// </summary>
    public int? CallbackSlots { get; set; }

    /// <summary>What <see cref="CallbackSlots"/> is for a library whose pointers are addresses of the host.</summary>
    public const int DefaultCallbackSlots = 256;

    /// <summary>
    /// Assemblies to look into for the methods that <see cref="ImportBindings"/> binds imports to: an import that the
    /// type of its module does not have is an error of the compilation. Of an assembly that is not here nothing is
    /// known, and such an import is an exception of the runtime when the function that calls it is first run.
    /// </summary>
    public List<ReferenceAssembly> References { get; } = [];

    /// <summary>
    /// Whether the assembly has in itself what the program uses of the <see cref="References"/>, and refers to none of them:
    /// the types, with those of their members that anything comes to, which are internal there. So the program is one file,
    /// that shows what the program exports and nothing else. <see cref="RuntimeAssemblyName"/> has to be one of the
    /// references then, and so has the assembly of each type that is named here.
    /// </summary>
    public bool StaticLink { get; set; }

    /// <summary>
    /// Types of the <see cref="References"/> (<c>Namespace.Type</c>) that stay public with <see cref="StaticLink"/>, with all
    /// of their public members and the types that these name: those by which whoever uses the program says something to its
    /// host (<c>Rilica.LinuxSyscalls.LinuxSyscallHost</c>), and those that are found by name when the program runs.
    /// </summary>
    public List<string> PublicTypes { get; } = [];

    /// <summary>
    /// What the headers of a library say of the functions that it exports, or null. The methods of the described functions have the types of C
    /// then, and the types themselves are in the assembly. For a library for Linux on AArch64 whose pointers are addresses of the host
    /// (<see cref="Linker.AddressModel.Host"/>) and whose state is static. A description that does not fit the program is an error.
    /// </summary>
    public TypeDescription? Types { get; set; }

    /// <summary>
    /// The exported functions and variables whose methods have no types of <see cref="Types"/>, whatever that says of them, and the
    /// structures and unions that have no fields. None of them is compared with the program. A name that <see cref="Types"/> does not
    /// have is an error.
    /// </summary>
    public HashSet<string> Untyped { get; } = new(StringComparer.Ordinal);

    /// <summary>What a call of a function that its header marks as one that cannot work is.</summary>
    public UnsupportedCalls UnsupportedCalls { get; set; }

    /// <summary>
    /// The bits of the widest vector that is a value of the runtime (<c>Vector128</c>, <c>Vector256</c> or
    /// <c>Vector512</c>): one of the program that has more is several. The runtime has operations of a width that the
    /// processor has not as calls of methods, which are several times slower than narrower vectors, and Native AOT takes
    /// x64 to have vectors of 128 bits unless it is told of more. So 128 is for an assembly that is compiled ahead or runs
    /// on Arm64, 256 (the default) for the JIT on x64, and 512 where that has AVX-512 and the program's own loops are
    /// that wide.
    /// </summary>
    public int WidestVector { get; set; } = 256;

    /// <summary>
    /// Whether a value that is used once is computed where it is used and kept on the evaluation stack. Off, every
    /// value has a local: for looking into the compiler, not for use.
    /// </summary>
    public bool KeepValuesOnStack { get; set; } = true;

    /// <summary>
    /// Whether locals are given out by the lifetimes of the values: a phi has one with the values it takes, and values whose
    /// lifetimes do not overlap may share one. Off, every value has its own, and each edge copies: for looking into the compiler.
    /// </summary>
    public bool ShareLocals { get; set; } = true;

    /// <summary>
    /// How much of its memory's start the program never accesses, in bytes; null (the default): what the link
    /// says, the lowest address it placed anything at, and 64 KiB at most. A program keeps the start of its memory
    /// free so that a null pointer with a small offset points at nothing, and the compiler may then take a constant
    /// below this that is added to a pointer for the offset of the access the sum is the address of:
    /// <c>(p + 8) &amp; mask</c> becomes <c>(p &amp; mask) + 8</c>, one masking for every field of what <c>p</c>
    /// points at. The two differ only where the sum wraps around the memory's span: then the access was one below
    /// the constant, where the program has nothing, and is now one past the span, in the memory's guard. 0: nothing
    /// is taken for granted, and every address is masked as it was computed.
    /// </summary>
    public long? UnusedLowMemory { get; set; }

    /// <summary>How large a method may be before its function is compiled as several methods.</summary>
    public MethodLimits MethodLimits { get; } = new();

    /// <summary>The number of functions a generated class holds.</summary>
    public int FunctionsPerClass { get; set; } = 2048;

    /// <summary>The name and version of the assembly that has the runtime (<c>Rilica.Runtime</c>).</summary>
    public string RuntimeAssemblyName { get; set; } = "Rilica.Runtime";

    public Version RuntimeAssemblyVersion { get; set; } = new(0, 1, 0, 0);
}
