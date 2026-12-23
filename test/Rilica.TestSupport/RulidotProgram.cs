using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Rilica.Compiler;
using Rilica.Compiler.Rulidot;
using Rilica.Linker;
using Rilica.Runtime;
using Rulidot.Runtime.Execution;
using FunctionTable = Rulidot.Runtime.Execution.FunctionTable;

namespace Rilica.TestSupport;

/// <summary>
/// A program of C sources compiled for Rulidot's host and started as that host starts one: the assembly is taken
/// for what its literal fields say it is, its description is read from its resource, and an instance is made
/// through its binding, step by step as Rulidot's <c>WasmInstance.Instantiate</c> does. The runtime it runs on is
/// the stand-in of the tests (<c>Rulidot.Runtime.Double</c>).
/// </summary>
public sealed unsafe class RulidotProgram : IDisposable
{
    private readonly AssemblyLoadContext _context;
    private readonly List<LinearMemory> _memories = [];

    private RulidotProgram(AssemblyLoadContext context, Assembly assembly, LinkedProgram linked, byte[] image, RulidotRuntime runtime)
    {
        _context = context;
        Assembly = assembly;
        Linked = linked;
        Image = image;
        Runtime = runtime;
        StateType = assembly.GetType("Wasm.State") ?? throw new InvalidDataException("the assembly has no Wasm.State");

        // As the host takes an assembly: by what it says it was compiled from, and by whom
        if (Literal("__moduleLength") is not int length || Literal("__moduleDigests") is not string digests ||
            assembly.GetManifestResourceStream("Wasm.Module") is not { } resource)
        {
            throw new InvalidDataException("the assembly keeps no module");
        }

        using (resource)
        {
            Module = new byte[resource.Length];
            resource.ReadExactly(Module);
        }

        if (Module.Length != length)
        {
            throw new InvalidDataException($"the assembly says its module is {length} bytes, and keeps {Module.Length}");
        }

        string id = IdOf(runtime.CompilerSourceHash, length, Convert.FromHexString(digests));
        if (Literal("__compilation") as string != id)
        {
            throw new InvalidDataException("the assembly was not compiled from its module by the compiler of this runtime");
        }

        if (Literal("__moduleCompiler") as string != runtime.CompilerSourceHash)
        {
            throw new InvalidDataException("the assembly is of another runtime's compiler");
        }

        CompilationId = id;
        Description = RulidotDescription.Parse(Module);
        Binding = (WasmBinding)Activator.CreateInstance(assembly.GetType("Wasm.Binding") ?? throw new InvalidDataException("the assembly has no Wasm.Binding"))!;
        IsStateAnObject = !StateType.IsAbstract;
    }

    public Assembly Assembly { get; }
    public LinkedProgram Linked { get; }
    public RulidotRuntime Runtime { get; }

    /// <summary>The assembly's file as it was written.</summary>
    public byte[] Image { get; }

    /// <summary>The description the assembly keeps, as bytes and read.</summary>
    public byte[] Module { get; }

    public RulidotDescription Description { get; }
    public WasmBinding Binding { get; }
    public Type StateType { get; }
    public string CompilationId { get; }

    /// <summary>True when every instance has a state object, and the code takes it as its last argument.</summary>
    public bool IsStateAnObject { get; }

    /// <summary>The value of a literal field of <c>Wasm.State</c>, or null.</summary>
    public object? Literal(string name) => StateType.GetField(name, BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue();

    /// <summary>The import modules that types answer, as the assembly names them (<c>StaticImports</c>).</summary>
    public IReadOnlyDictionary<string, string> StaticImports =>
        Literal("StaticImports") is string { Length: > 0 } bound
            ? bound.Split(';').ToDictionary(pair => pair[..pair.IndexOf('=')], pair => pair[(pair.IndexOf('=') + 1)..], StringComparer.Ordinal)
            : new Dictionary<string, string>();

    public sealed class Options
    {
        public string[] ClangOptions { get; set; } = [];

        /// <summary>The triple the sources are compiled for; Rulidot's host takes programs of <see cref="Clang.Triple"/>.</summary>
        public string Triple { get; set; } = Clang.Triple;

        public Action<LinkOptions>? Link { get; set; }
        public Action<CompilerOptions>? Compile { get; set; }

        /// <summary>The types that answer import modules, by the assemblies that name them in their metadata.</summary>
        public List<Assembly> Providers { get; } = [];

        /// <summary>
        /// The same, by the files of assemblies that were made for the test (the providers that are made of libraries
        /// of hooks): each is loaded for the program as well.
        /// </summary>
        public List<byte[]> ProviderImages { get; } = [];

        /// <summary>The files of further assemblies that those refer to (the libraries), loaded for the program.</summary>
        public List<byte[]> Libraries { get; } = [];

        public List<CustomSection> CustomSections { get; } = [];
    }

    /// <summary>The runtime the tests' programs are compiled for: the stand-in, read as the tool reads Rulidot's own.</summary>
    public static RulidotRuntime StandInRuntime { get; } = RulidotRuntime.Read(File.ReadAllBytes(typeof(WasmBinding).Assembly.Location));

    public static RulidotProgram Build(string source, Options? options = null) => Build([source], options);

    public static RulidotProgram Build(string[] sources, Options? options = null)
    {
        options ??= new Options();
        var linkOptions = new LinkOptions { ExportAllFunctions = true };
        options.Link?.Invoke(linkOptions);
        var linker = new Linker.Linker(linkOptions);
        foreach (string source in sources)
        {
            linker.Add(Clang.CompileToModule(source, options.Triple, options.ClangOptions));
        }

        var linked = linker.Link();
        var rulidot = new RulidotOptions { Runtime = StandInRuntime };
        foreach (var provider in options.Providers)
        {
            rulidot.Providers.AddRange(ImportProvider.ReadAll(File.ReadAllBytes(provider.Location), provider.GetName().Name!, FileOfLoaded));
        }

        foreach (byte[] provider in options.ProviderImages)
        {
            rulidot.Providers.AddRange(ImportProvider.ReadAll(provider, "a provider made for the test", FileOfLoaded));
        }

        rulidot.CustomSections.AddRange(options.CustomSections);
        var compilerOptions = new CompilerOptions { AssemblyName = "Rilica.Test.Kernel", Host = HostKind.Rulidot, Rulidot = rulidot, Atomics = linkOptions.SharedMemory };
        options.Compile?.Invoke(compilerOptions);
        using var stream = new MemoryStream();
        Compiler.Compiler.Compile(linked, compilerOptions, stream);
        byte[] image = stream.ToArray();

        // The runtime's stand-in, the helpers and a test's providers are found in the default context. (Rulidot's
        // host has the providers merged into the assembly; here they are beside it.)
        var context = new AssemblyLoadContext("rilica-rulidot-test", isCollectible: true);
        foreach (byte[] beside in options.Libraries.Concat(options.ProviderImages))
        {
            context.LoadFromStream(new MemoryStream(beside));
        }

        return new RulidotProgram(context, context.LoadFromStream(new MemoryStream(image)), linked, image, rulidot.Runtime);
    }

    /// <summary>
    /// The file of an assembly of the tests' own process, by the assembly's name: where a provider opens an object of
    /// a class of another assembly (the stand-in for Rulidot.Kernel.Modules), that assembly is read from here.
    /// </summary>
    public static byte[]? FileOfLoaded(string assemblyName) =>
        AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => !a.IsDynamic && a.Location.Length > 0 && a.GetName().Name == assemblyName) is { } loaded
            ? File.ReadAllBytes(loaded.Location)
            : null;

    /// <summary>The compilation ID that Rulidot's host makes of a module's length and digests.</summary>
    public static string IdOf(string compilerSourceHash, int length, byte[] digests)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(compilerSourceHash));
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
        hash.AppendData(bytes);
        hash.AppendData(digests);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>What a host gives an instance for an import it does not bind to a function.</summary>
    public sealed record Stub(long Value, bool Returns, string Message = "an import that the host does not serve was called");

    /// <summary>
    /// Makes an instance: on a new memory, or on the memory of another instance (a further CPU of a kernel, whose
    /// start must then find the memory initialized).
    /// </summary>
    /// <param name="imports">The functions of the host, by the import's module and name.</param>
    /// <param name="stubs">What stands in for the imports that have no function.</param>
    public Instance Instantiate(
        IReadOnlyDictionary<(string Module, string Name), Delegate>? imports = null,
        IReadOnlyDictionary<(string Module, string Name), Stub>? stubs = null,
        LinearMemory? memory = null)
    {
        var description = Description;
        if (memory is null)
        {
            long size = Math.Max(description.Memory.Minimum * 65536, 8 << 20);
            memory = LinearMemory.TryAllocateGuarded(size) ?? throw new PlatformNotSupportedException("no address space for a guarded memory");
            _memories.Add(memory);
        }

        if (Literal("__guardedMemory") is not true)
        {
            throw new InvalidDataException("the assembly is not for a guarded memory");
        }

        var binding = Binding;
        object? state = binding.NewState();
        ulong bytes = (ulong)memory.Size;
        ulong Limit(ulong n) => bytes >= n ? bytes - n : 0;
        binding.SetMemory(state, (byte*)memory.Pointer, bytes, Limit(1), Limit(2), Limit(4), Limit(8), (ulong)memory.AddressMask);

        // The imports: those of a module that a type answers are the code's own to call
        var staticImports = StaticImports;
        for (int i = 0; i < description.Imports.Count; i++)
        {
            var import = description.Imports[i];
            if (staticImports.ContainsKey(import.Module))
            {
                continue;
            }

            if (imports is not null && imports.TryGetValue((import.Module, import.Name), out var function))
            {
                if (!binding.SetImport(state, i, function))
                {
                    // A delegate of another type of the same signature: one of the type the code calls it as
                    var expected = binding.ImportType(i)!;
                    if (!binding.SetImport(state, i, Delegate.CreateDelegate(expected, function.Target, function.Method)))
                    {
                        throw new InvalidOperationException($"import {import.Module}.{import.Name}: the binding does not take a delegate of {expected}");
                    }
                }
            }
            else if (stubs is not null && stubs.TryGetValue((import.Module, import.Name), out var stub))
            {
                if (!binding.SetImportStub(state, i, stub.Message, stub.Value, stub.Returns))
                {
                    throw new NotSupportedException($"import {import.Module}.{import.Name}: no stub");
                }
            }
            else
            {
                throw new InvalidOperationException($"unresolved import {import.Module}.{import.Name}");
            }
        }

        var opened = new Dictionary<string, object>(StringComparer.Ordinal);
        if (staticImports.Count > 0)
        {
            binding.OpenStaticImports(state, opened);
        }

        // The globals, from what the description says each begins as
        for (int g = 0; g < description.Globals.Count; g++)
        {
            var global = description.Globals[g];
            binding.SetGlobal(state, g, global.Type == RulidotDescription.I32 ? (int)global.Initial : global.Initial);
        }

        // The table: the entry points at the functions' numbers, then the entries with the numbers of the types
        var table = new FunctionTable(description.TableSize);
        var entryPoints = new nint[description.FunctionCount];
        binding.Fill(entryPoints);
        var typeIds = TypeIds(description);
        for (int j = 0; j < description.Elements.Count; j++)
        {
            int function = description.Elements[j];
            int type = function < description.Imports.Count ? description.Imports[function].Type : description.Functions[function - description.Imports.Count];
            table.Set(checked((int)description.ElementOffset) + j, entryPoints[function], typeIds[type]);
        }

        binding.SetTable(state, table, table.Address);

        // The data: written here, or kept for the start function to write once
        var passive = new byte[]?[description.Data.Count];
        for (int i = 0; i < description.Data.Count; i++)
        {
            var segment = description.Data[i];
            if (segment.IsPassive)
            {
                passive[i] = [.. segment.Bytes];
            }
            else
            {
                segment.Bytes.CopyTo(new Span<byte>((byte*)memory.Pointer + segment.Address, segment.Bytes.Length));
            }
        }

        binding.SetPassiveData(state, passive);
        if (description.Start is not null)
        {
            binding.Start(state);
        }

        return new Instance(this, state, memory, table, opened);
    }

    /// <summary>The numbers of the types as the host has them: each structure of a type once, in the order they first come.</summary>
    private static int[] TypeIds(RulidotDescription description)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new int[description.Types.Count];
        for (int i = 0; i < result.Length; i++)
        {
            string key = Convert.ToHexString(description.Types[i].Parameters) + ">" + Convert.ToHexString(description.Types[i].Results);
            if (!ids.TryGetValue(key, out int id))
            {
                ids[key] = id = ids.Count;
            }

            result[i] = id;
        }

        return result;
    }

    /// <summary>An instance of the program.</summary>
    public sealed class Instance
    {
        private readonly RulidotProgram _program;

        internal Instance(RulidotProgram program, object? state, LinearMemory memory, FunctionTable table, Dictionary<string, object> opened)
        {
            _program = program;
            State = state;
            Memory = memory;
            Table = table;
            Opened = opened;
        }

        /// <summary>The instance's state object; null where the state is static.</summary>
        public object? State { get; }

        public LinearMemory Memory { get; }
        public FunctionTable Table { get; }

        /// <summary>The objects that the providers opened for this instance, by their import modules.</summary>
        public IReadOnlyDictionary<string, object> Opened { get; }

        private int ExportPosition(string name, byte kind)
        {
            var exports = _program.Description.Exports;
            for (int i = 0; i < exports.Count; i++)
            {
                if (exports[i].Kind == kind && exports[i].Name == name)
                {
                    return i;
                }
            }

            throw new KeyNotFoundException($"the program exports no {(kind == RulidotDescription.FunctionKind ? "function" : "global")} '{name}'");
        }

        /// <summary>An exported function as the delegate the binding makes of it.</summary>
        public Delegate Function(string name) =>
            _program.Binding.Export(State, ExportPosition(name, RulidotDescription.FunctionKind))
                ?? throw new InvalidOperationException($"the binding has no delegate for the export '{name}'");

        public TDelegate Function<TDelegate>(string name)
            where TDelegate : Delegate
            => (TDelegate)Function(name);

        /// <summary>Calls an exported function.</summary>
        public object? Call(string name, params object[] arguments)
        {
            try
            {
                return Function(name).DynamicInvoke(arguments);
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        public T Call<T>(string name, params object[] arguments) => (T)Call(name, arguments)!;

        /// <summary>The value of an exported global (an address the program makes known).</summary>
        public long Global(string name) =>
            Convert.ToInt64(_program.Binding.GetGlobal(State, _program.Description.Exports[ExportPosition(name, RulidotDescription.GlobalKind)].Index));

        public object GetGlobal(int index) => _program.Binding.GetGlobal(State, index);

        public void SetGlobal(int index, object value) => _program.Binding.SetGlobal(State, index, value);

        public int ReadInt32(long address) => *(int*)((byte*)Memory.Pointer + address);

        public void WriteInt32(long address, int value) => *(int*)((byte*)Memory.Pointer + address) = value;
    }

    /// <summary>The address of a data symbol of the program.</summary>
    public long AddressOf(string symbol) =>
        Linked.TryGetSymbolAddress(symbol, out long address) ? address : throw new ArgumentException($"no symbol '{symbol}'");

    public void Dispose()
    {
        // (static state is cleared as a host clears it, so that what it reaches can be collected)
        Binding.Clear(null);
        foreach (var memory in _memories)
        {
            memory.Dispose();
        }

        _context.Unload();
    }
}
