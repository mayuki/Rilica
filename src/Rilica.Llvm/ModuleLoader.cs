using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LLVMSharp.Interop;
using Rilica.IR;

namespace Rilica.Llvm;

/// <summary>Thrown when LLVM cannot read a module.</summary>
public sealed class ModuleLoadException(string message) : Exception(message);

/// <summary>A module as its file: the name it is known by in diagnostics, and the file's content.</summary>
public readonly record struct ModuleSource(string Name, ReadOnlyMemory<byte> Data);

/// <summary>
/// Reads an LLVM module (bitcode, or IR as text) into the toolkit's own model. libLLVM parses; nothing of LLVM is
/// kept once a module is read, and every call uses an LLVM context of its own, so modules can be read on several
/// threads at once.
/// </summary>
public static class ModuleLoader
{
    /// <summary>
    /// The passes that are run over modules linked into one unless others are asked for: what a compiler runs over a
    /// module at -O2, which the modules have been through one by one, and which now sees all of them.
    /// </summary>
    public const string DefaultPasses = "default<O2>";

    private static readonly Lock s_targetsLock = new();
    private static bool s_targetsInitialized;

    static ModuleLoader() => LlvmLibrary.Register();

    /// <summary>True when the data begins with the magic of LLVM bitcode (raw, or in its wrapper).</summary>
    public static bool IsBitcode(ReadOnlySpan<byte> data) =>
        data.Length >= 4 &&
        ((data[0] == (byte)'B' && data[1] == (byte)'C' && data[2] == 0xC0 && data[3] == 0xDE) ||
         (data[0] == 0xDE && data[1] == 0xC0 && data[2] == 0x17 && data[3] == 0x0B));

    /// <summary>The version of the LLVM that reads the modules, as "major.minor.patch".</summary>
    public static unsafe string LlvmVersion
    {
        get
        {
            uint major, minor, patch;
            LLVM.GetVersion(&major, &minor, &patch);
            return $"{major}.{minor}.{patch}";
        }
    }

    public static Module Load(string path) => Load(File.ReadAllBytes(path), path);

    /// <summary>Reads a module from bitcode or from IR as text.</summary>
    /// <param name="data">The file's content.</param>
    /// <param name="name">The name the module is known by in diagnostics.</param>
    public static unsafe Module Load(ReadOnlySpan<byte> data, string name)
    {
        var context = LLVMContextRef.Create();
        try
        {
            // The names of instructions and blocks are not read, and dropping them makes the parse cheaper. Not for
            // IR as text, which refers to its values by their names: its parser refuses such a context
            LLVM.ContextSetDiscardValueNames(context, IsBitcode(data) ? 1 : 0);

            var module = Parse(context, data, name);
            try
            {
                return new ModuleConverter(module, name).Convert();
            }
            finally
            {
                module.Dispose();
            }
        }
        finally
        {
            context.Dispose();
        }
    }

    /// <summary>The attributes by which a header says that a function is not to be called (clang's <c>warning</c> and <c>error</c>).</summary>
    private static readonly string[] s_marks = ["dontcall-warn", "dontcall-error"];

    /// <summary>The functions that a module declares with such a mark.</summary>
    private static List<(string Function, LLVMAttributeRef Mark)> MarksOf(LLVMModuleRef module)
    {
        var marks = new List<(string, LLVMAttributeRef)>();
        for (var function = module.FirstFunction; function.Handle != 0; function = function.NextFunction)
        {
            if (function.IsDeclaration)
            {
                marks.AddRange(function.GetAttributesAtIndex(LLVMAttributeIndex.LLVMAttributeFunctionIndex)
                    .Where(static attribute => attribute.IsStringAttribute && s_marks.Contains(attribute.KindAsString))
                    .Select(attribute => (function.Name, attribute)));
            }
        }

        return marks;
    }

    /// <summary>
    /// Gives the marks of a module that was linked to the declarations of the whole: of two declarations LLVM keeps
    /// the first with its attributes, and the calls that were compiled against the other would have lost the mark.
    /// </summary>
    private static unsafe void KeepMarks(LLVMModuleRef whole, List<(string Function, LLVMAttributeRef Mark)> marks)
    {
        foreach (var (name, mark) in marks)
        {
            if (whole.GetNamedFunction(name) is { Handle: not 0, IsDeclaration: true } function)
            {
                LLVM.AddAttributeAtIndex(function, LLVMAttributeIndex.LLVMAttributeFunctionIndex, mark);
            }
        }
    }

    /// <summary>
    /// Reads modules as one: LLVM links them in the order given, as its own linker does for a link-time
    /// optimization, and runs passes over the result, which see every function with all of its callers.
    /// </summary>
    /// <param name="sources">The modules, all of which are part of the program: nothing is left out of the link.</param>
    /// <param name="name">The name the one module is known by in diagnostics.</param>
    /// <param name="passes">The passes, as LLVM's <c>opt -passes=</c> takes them; null to link only.</param>
    /// <exception cref="ModuleLoadException">
    /// A module cannot be read, LLVM does not link one with those before it (two define the same symbol, or they
    /// were compiled in ways that do not go together), or it does not know the passes.
    /// </exception>
    public static unsafe Module LoadLinked(IReadOnlyList<ModuleSource> sources, string name, string? passes)
    {
        if (sources.Count == 0)
        {
            throw new ArgumentException("there is no module to link", nameof(sources));
        }

        bool allBitcode = true;
        foreach (var source in sources)
        {
            allBitcode &= IsBitcode(source.Data.Span);
        }

        var errors = new List<string>();
        var errorsHandle = GCHandle.Alloc(errors);
        var context = LLVMContextRef.Create();
        try
        {
            // Without a handler of its own, LLVM prints an error of a link and ends the process
            LLVM.ContextSetDiagnosticHandler(context, &OnDiagnostic, (void*)GCHandle.ToIntPtr(errorsHandle));
            LLVM.ContextSetDiscardValueNames(context, allBitcode ? 1 : 0);

            LLVMModuleRef whole = default;
            try
            {
                foreach (var source in sources)
                {
                    var module = Parse(context, source.Data.Span, source.Name);
                    if (whole.Handle == 0)
                    {
                        whole = module;
                        continue;
                    }

                    var marks = MarksOf(module);

                    // (the module that is linked in is LLVM's to dispose of, whether the link succeeds or not)
                    errors.Clear();
                    if (LLVM.LinkModules2(whole, module) != 0)
                    {
                        string why = errors.Count > 0 ? string.Join("; ", errors) : "it gives no reason";
                        throw new ModuleLoadException($"{source.Name}: LLVM does not link the module with those before it: {why}");
                    }

                    KeepMarks(whole, marks);
                }

                if (passes is not null)
                {
                    RunPasses(whole, passes);
                }

                return new ModuleConverter(whole, name).Convert();
            }
            finally
            {
                if (whole.Handle != 0)
                {
                    whole.Dispose();
                }
            }
        }
        finally
        {
            context.Dispose();
            errorsHandle.Free();
        }
    }

    private static unsafe LLVMModuleRef Parse(LLVMContextRef context, ReadOnlySpan<byte> data, string name)
    {
        LLVMModuleRef module;
        string message;
        bool ok;
        var buffer = LLVMMemoryBufferRef.CreateWithMemoryRangeCopy(data, name);
        if (IsBitcode(data))
        {
            ok = context.TryParseBitcode(buffer, out module, out message);

            // The bitcode parser leaves the buffer to its caller; the parser of text takes it
            LLVM.DisposeMemoryBuffer(buffer);
        }
        else
        {
            ok = context.TryParseIR(buffer, out module, out message);
        }

        if (!ok)
        {
            throw new ModuleLoadException($"{name}: {message}");
        }

        return module;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnDiagnostic(LLVMOpaqueDiagnosticInfo* diagnostic, void* context)
    {
        // (warnings and remarks are of no consequence here: a link that goes on is a link that is right)
        if (LLVM.GetDiagInfoSeverity(diagnostic) != LLVMDiagnosticSeverity.LLVMDSError)
        {
            return;
        }

        sbyte* description = LLVM.GetDiagInfoDescription(diagnostic);
        var errors = (List<string>)GCHandle.FromIntPtr((nint)context).Target!;
        errors.Add(Marshal.PtrToStringUTF8((nint)description) ?? "");
        LLVM.DisposeMessage(description);
    }

    /// <summary>
    /// Runs passes over a module, with what LLVM knows of the module's target where it knows the target: the passes
    /// ask it what an operation costs and which the target has (no vectors where the target has none), as they did
    /// when the module's parts were compiled.
    /// </summary>
    private static unsafe void RunPasses(LLVMModuleRef module, string passes)
    {
        LLVMTargetMachineRef machine = default;
        sbyte* triple = LLVM.GetTarget(module);
        if (triple is not null && *triple != 0)
        {
            InitializeTargets();
            LLVMTarget* target;
            sbyte* unknown;
            if (LLVM.GetTargetFromTriple(triple, &target, &unknown) == 0)
            {
                using var cpu = new MarshaledString("");
                machine = LLVM.CreateTargetMachine(
                    target, triple, cpu, cpu, LLVMCodeGenOptLevel.LLVMCodeGenLevelDefault, LLVMRelocMode.LLVMRelocDefault, LLVMCodeModel.LLVMCodeModelDefault);
            }
            else
            {
                LLVM.DisposeMessage(unknown);
            }
        }

        var options = LLVM.CreatePassBuilderOptions();
        try
        {
            using var text = new MarshaledString(passes);
            LLVMOpaqueError* error = LLVM.RunPasses(module, text, machine, options);
            if (error is not null)
            {
                sbyte* message = LLVM.GetErrorMessage(error);
                string why = Marshal.PtrToStringUTF8((nint)message) ?? "";
                LLVM.DisposeErrorMessage(message);
                throw new ModuleLoadException($"LLVM does not run the passes '{passes}': {why}");
            }
        }
        finally
        {
            LLVM.DisposePassBuilderOptions(options);
            if (machine.Handle != 0)
            {
                LLVM.DisposeTargetMachine(machine);
            }
        }
    }

    private static void InitializeTargets()
    {
        lock (s_targetsLock)
        {
            if (!s_targetsInitialized)
            {
                // The targets of the programs that are compiled here. (Not all that LLVM has: its library for Windows
                // is built without some of those that LLVMSharp would ask for then.)
                LLVM.InitializeWebAssemblyTargetInfo();
                LLVM.InitializeWebAssemblyTarget();
                LLVM.InitializeWebAssemblyTargetMC();
                LLVM.InitializeAArch64TargetInfo();
                LLVM.InitializeAArch64Target();
                LLVM.InitializeAArch64TargetMC();
                s_targetsInitialized = true;
            }
        }
    }
}
