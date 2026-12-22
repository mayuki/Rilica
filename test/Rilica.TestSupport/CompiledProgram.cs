using System.Reflection;
using System.Runtime.Loader;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Runtime;

namespace Rilica.TestSupport;

/// <summary>
/// A program of C sources taken all the way: compiled by clang to bitcode, linked, compiled to an assembly, loaded,
/// and given a memory. A test calls its exported functions.
/// </summary>
public sealed class CompiledProgram : IDisposable
{
    private readonly AssemblyLoadContext _context;
    private readonly Type _exports;

    private CompiledProgram(AssemblyLoadContext context, Assembly assembly, LinkedProgram linked, LinearMemory memory, byte[] image)
    {
        _context = context;
        Assembly = assembly;
        Linked = linked;
        Memory = memory;
        Image = image;
        string @namespace = assembly.GetName().Name!;
        _exports = assembly.GetType(@namespace + ".Exports", throwOnError: true)!;
    }

    public Assembly Assembly { get; }
    public LinkedProgram Linked { get; }
    public LinearMemory Memory { get; }

    /// <summary>The assembly's file as it was written.</summary>
    public byte[] Image { get; }

    public sealed class Options
    {
        public string[] ClangOptions { get; set; } = [];
        public Action<LinkOptions>? Link { get; set; }
        public Action<CompilerOptions>? Compile { get; set; }
        public long MemorySize { get; set; } = 8 << 20;
    }

    public static CompiledProgram Build(string source, Options? options = null) => Build([source], options);

    public static CompiledProgram Build(string[] sources, Options? options = null)
    {
        options ??= new Options();
        return Build(sources.Select(source => Clang.CompileToModule(source, options.ClangOptions)), options);
    }

    /// <summary>Links modules that were read already, compiles the program and loads it.</summary>
    public static CompiledProgram Build(IEnumerable<IR.Module> modules, Options? options = null)
    {
        options ??= new Options();
        var linkOptions = new LinkOptions { ExportAllFunctions = true };
        options.Link?.Invoke(linkOptions);
        var linker = new Linker.Linker(linkOptions);
        foreach (var module in modules)
        {
            linker.Add(module);
        }

        var linked = linker.Link();
        var compilerOptions = new CompilerOptions { AssemblyName = "Rilica.Test.Program" };
        options.Compile?.Invoke(compilerOptions);
        using var stream = new MemoryStream();
        Compiler.Compiler.Compile(linked, compilerOptions, stream);
        byte[] image = stream.ToArray();

        // What the generated assembly references (the runtime, a test's host type) is found in the default context
        var context = new AssemblyLoadContext("rilica-test", isCollectible: true);
        var assembly = context.LoadFromStream(new MemoryStream(image));
        var memory = LinearMemory.Allocate(Math.Max(options.MemorySize, linked.MemoryEnd + (1 << 20)));
        var program = new CompiledProgram(context, assembly, linked, memory, image);
        program.Type("Module").GetMethod("Initialize")!.Invoke(null, [memory]);
        return program;
    }

    /// <summary>A generated type by its name without the namespace: <c>State</c>, <c>Exports</c>, <c>F0</c>.</summary>
    public Type Type(string name) => Assembly.GetType($"{Assembly.GetName().Name}.{name}", throwOnError: true)!;

    /// <summary>Calls an exported function and returns its result (null for a function that returns nothing).</summary>
    public object? Call(string name, params object[] arguments)
    {
        var method = _exports.GetMethod(name) ?? throw new MissingMethodException($"the program exports no function '{name}'");
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    public T Call<T>(string name, params object[] arguments) => (T)Call(name, arguments)!;

    /// <summary>Binds an import that no type was bound to when the program was compiled to a static method.</summary>
    public void BindImport(string module, string name, MethodInfo method)
    {
        var slot = Type("Imports").GetField($"{module}.{name}") ?? throw new MissingFieldException($"the program has no unbound import {module}.{name}");
        slot.SetValue(null, method.MethodHandle.GetFunctionPointer());
    }

    /// <summary>The address of a data symbol of the program.</summary>
    public long AddressOf(string symbol) =>
        Linked.TryGetSymbolAddress(symbol, out long address) ? address : throw new ArgumentException($"no symbol '{symbol}'");

    public void Dispose()
    {
        Memory.Dispose();
        _context.Unload();
    }
}
