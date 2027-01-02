using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
public static partial class ModuleLoader
{
    /// <summary>
    /// The passes that are run over modules linked into one unless others are asked for: what a compiler runs over a
    /// module at -O2, which the modules have been through one by one, and which now sees all of them.
    /// </summary>
    public const string DefaultPasses = "default<O2>";

    /// <summary>
    /// The major version of the LLVM that reads the modules, which <c>Directory.Packages.props</c> pins: for who wants to know
    /// it without having the library loaded. Bitcode of a later one cannot be read.
    /// </summary>
    public const int LlvmMajorVersion = 23;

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

    /// <summary>Loads libLLVM, which otherwise happens with the first module, to find out early whether it can be loaded.</summary>
    /// <exception cref="ModuleLoadException">It cannot. The message names what to install.</exception>
    public static void LoadLibrary() => LlvmLibrary.CreateContext().Dispose();

    public static Module Load(string path) => Load(File.ReadAllBytes(path), path);

    /// <summary>
    /// What makes a name of a module's own one that no other module has: the module's file by its name and its content.
    /// (Two modules have the same names of their own as soon as they are of one source, compiled in two ways.)
    /// </summary>
    private static string SuffixOf(IncrementalHash hash)
    {
        const int bytes = 6;
        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, bytes));
    }

    private static void Append(IncrementalHash hash, string name, ReadOnlySpan<byte> data)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(name));
        hash.AppendData(data);
    }

    /// <summary>Reads a module from bitcode or from IR as text.</summary>
    /// <param name="data">The file's content.</param>
    /// <param name="name">The name the module is known by in diagnostics.</param>
    /// <param name="assembly">What is to become of the assembly in the module; null: it stays as it is.</param>
    /// <param name="withRecords">Whether to read the layouts of structures and unions from its debug information (<see cref="Module.Records"/>).</param>
    public static unsafe Module Load(ReadOnlySpan<byte> data, string name, AssemblyOptions? assembly = null, bool withRecords = false)
    {
        var context = LlvmLibrary.CreateContext();
        using var diagnostics = new Diagnostics(context);
        try
        {
            // The names of instructions and blocks are not read, and dropping them makes the parse cheaper. Not for
            // IR as text, which refers to its values by their names: its parser refuses such a context
            LLVM.ContextSetDiscardValueNames(context, IsBitcode(data) ? 1 : 0);

            var module = Parse(context, data, name);
            try
            {
                var converter = new ModuleConverter(module, name) { Records = withRecords ? RecordReader.Read(module) : null };
                if (AssemblyOutliner.For(module, converter, assembly, diagnostics) is not { } outliner)
                {
                    return converter.Convert();
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Append(hash, name, data);
                return converter.Convert(outliner.Run(SuffixOf(hash)));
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

    /// <summary>
    /// The attribute that the section of a function stands for: its name is that of the attribute, a space, and the message. So
    /// the headers of the sysroot say it (<c>eng/musl/build.sh</c>), since clang takes a section also from a second declaration of
    /// a function, and the attribute only from the first.
    /// </summary>
    internal static (string Kind, string Message)? MarkOfSection(string? section) =>
        section?.IndexOf(' ') is > 0 and int end && s_marks.Contains(section[..end]) ? (section[..end], section[(end + 1)..]) : null;

    /// <summary>The functions that a module declares with such a mark.</summary>
    private static List<(string Function, LLVMAttributeRef Mark)> MarksOf(LLVMContextRef context, LLVMModuleRef module)
    {
        var marks = new List<(string, LLVMAttributeRef)>();
        for (var function = module.FirstFunction; function.Handle != 0; function = function.NextFunction)
        {
            if (function.IsDeclaration)
            {
                marks.AddRange(function.GetAttributesAtIndex(LLVMAttributeIndex.LLVMAttributeFunctionIndex)
                    .Where(static attribute => attribute.IsStringAttribute && s_marks.Contains(attribute.KindAsString))
                    .Select(attribute => (function.Name, attribute)));
                if (MarkOfSection(function.Section) is var (kind, message))
                {
                    marks.Add((function.Name, context.CreateStringAttribute(kind, message)));
                }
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
    /// <param name="assembly">What is to become of the assembly in the modules; null: it stays as it is.</param>
    /// <param name="withRecords">As for <see cref="Load(ReadOnlySpan{byte}, string, AssemblyOptions?, bool)"/>.</param>
    /// <exception cref="ModuleLoadException">
    /// A module cannot be read, LLVM does not link one with those before it (two define the same symbol, or they
    /// were compiled in ways that do not go together), or it does not know the passes.
    /// </exception>
    public static unsafe Module LoadLinked(
        IReadOnlyList<ModuleSource> sources, string name, string? passes, AssemblyOptions? assembly = null, bool withRecords = false)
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

        var context = LlvmLibrary.CreateContext();
        using var diagnostics = new Diagnostics(context);
        try
        {
            LLVM.ContextSetDiscardValueNames(context, allBitcode ? 1 : 0);

            LLVMModuleRef whole = default;
            var records = new List<RecordLayout>();
            try
            {
                foreach (var source in sources)
                {
                    var module = Parse(context, source.Data.Span, source.Name);

                    // (as of version 23 clang says for which processor the assembly is. Linked modules keep the assembly for each one
                    // apart, and LLVM's C API ends the process when it is asked for more than one)
                    if (module.InlineAsm is { Length: > 0 } text)
                    {
                        AssemblyOutliner.SetModuleAssembly(module, text);
                    }

                    if (HasVariablesThatCrashLlvm(module))
                    {
                        // (the types go with the variables)
                        records.AddRange(withRecords ? RecordReader.Read(module) ?? [] : []);
                        RunPasses(module, "strip-nonlinetable-debuginfo");
                    }

                    if (whole.Handle == 0)
                    {
                        whole = module;
                        continue;
                    }

                    var marks = MarksOf(context, module);

                    // (the module that is linked in is LLVM's to dispose of, whether the link succeeds or not)
                    diagnostics.Take();
                    if (LLVM.LinkModules2(whole, module) != 0)
                    {
                        string why = diagnostics.Take() is { Length: > 0 } errors ? string.Join("; ", errors) : "it gives no reason";
                        throw new ModuleLoadException($"{source.Name}: LLVM does not link the module with those before it: {why}");
                    }

                    KeepMarks(whole, marks);
                }

                // (before the passes, which remove functions, and what is known of the types through these alone)
                var others = withRecords ? RecordReader.Read(whole) : null;
                records.AddRange(others ?? []);
                if (passes is not null)
                {
                    RunPasses(whole, passes);
                }

                var converter = new ModuleConverter(whole, name) { Records = others is null ? null : records };
                if (AssemblyOutliner.For(whole, converter, assembly, diagnostics) is not { } outliner)
                {
                    return converter.Convert();
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                foreach (var source in sources)
                {
                    Append(hash, source.Name, source.Data.Span);
                }

                return converter.Convert(outliner.Run(SuffixOf(hash)));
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
        }
    }

    /// <summary>
    /// Whether the debug information of a module can have local variables that crash LLVM when it links the module, or inlines a function of
    /// it: where the optimizer has removed a variable from memory, clang up to version 18 writes an empty node as its address, and later
    /// versions poison. LLVM reads both, and expects an address when it copies the variable.
    /// </summary>
    /// <remarks>
    /// The C API neither shows nor changes this address, so all variables of such a module have to go. The toolkit uses none, only the lines
    /// and the types. (The pass also removes blocks, and with them the file of what is included in the middle of a function.)
    /// </remarks>
    private static unsafe bool HasVariablesThatCrashLlvm(LLVMModuleRef module)
    {
        // (which says that the module has variables with an address of this kind)
        using var flag = new MarshaledString("debug-info-assignment-tracking");
        if (LLVM.GetModuleFlag(module, flag, (nuint)flag.Length) is null)
        {
            return false;
        }

        // (linked modules have one for each, and other compilers write what they like)
        var compilers = module.GetNamedMetadataOperands("llvm.ident");
        return compilers.Length == 0 || compilers.Any(static compiler =>
            ClangVersion().Match(compiler.ToString()) is not { Success: true, Groups: var groups } || int.Parse(groups[1].ValueSpan, CultureInfo.InvariantCulture) <= 18);
    }

    [GeneratedRegex(@"clang version (\d{1,6})\.")]
    private static partial Regex ClangVersion();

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

    /// <summary>Has LLVM know the targets of the programs that are compiled here.</summary>
    internal static void InitializeTargets()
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

                // (what assembles the assembly in modules)
                LLVM.InitializeAArch64AsmParser();
                LLVM.InitializeAArch64AsmPrinter();
                s_targetsInitialized = true;
            }
        }
    }
}
