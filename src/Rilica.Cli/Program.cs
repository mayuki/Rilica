using System.CommandLine;
using Microsoft.Extensions.Logging;
using Rilica.AArch64;
using Rilica.Cli;
using Rilica.Cli.Toolchain;
using Rilica.Cli.Toolchain.Types;
using Rilica.Compiler;
using Rilica.Compiler.Rulidot;
using Rilica.Compiler.Types;
using Rilica.Linker;

// The command lines of these are those of other tools, whose options are not this tool's own (`rilica cc --version` is clang's)
switch (args)
{
    case ["ld", .. var rest]:
        return LdCommand.Run(rest);
    case [GnuLdCommand.Name, .. var rest]:
        return GnuLdCommand.Run(rest);
    case [(CcCommand.Name or CcCommand.CxxName) and var compiler, .. var rest]:
        return CcCommand.Run(compiler, rest);
    case [StripCommand.Name, .. var rest]:
        return StripCommand.Run(rest);
    case [EnvCommand.Name, .. var rest]:
        return EnvCommand.Run(rest);
    case [MakeCommand.Name, .. var rest]:
        return MakeCommand.Run(rest);
}

var (own, flagsOfClang) = args is [TypesCommand.Name, ..] ? TypesCommand.Split(args) : (args, []);
var root = new RootCommand("Rilica: LLVM IR to CIL");

// (those of above, for the list of the commands alone)
root.Add(new Command(CcCommand.Name, "Compile and link C as a compiler of a build does: clang, for the C library that programs are linked with"));
root.Add(new Command(CcCommand.CxxName, "The same for C++, with LLVM's standard library (libc++)"));
root.Add(new Command(StripCommand.Name, "Leave the files of this toolchain as they are, and run the system's strip for others"));
root.Add(new Command(EnvCommand.Name, "Run a command, such as ./configure, with that compiler in CC and PATH, or print the variables for a shell: rilica env [--shims] [--] [COMMAND...]"));
root.Add(new Command(MakeCommand.Name, "Run make with that compiler, whatever the Makefile says that CC is"));
root.Add(new Command(GnuLdCommand.Name, "Link as the linker that clang starts for Linux on AArch64"));
root.Add(new Command("ld", "Link as wasm-ld does, for the kernel's build"));

// ---- index ----
var archivePath = new Argument<string>("archive") { Description = "A regular archive of AArch64 Linux bitcode" };
var index = new Command("index", "Write a .rilica-index file beside an archive for subsequent compilations") { archivePath };
index.SetAction(result =>
{
    string path = result.GetRequiredValue(archivePath);
    try
    {
        ArchiveIndex.Create(path);
        return 0;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or LinkException or Rilica.Llvm.ModuleLoadException
        or FormatException or OverflowException or ArgumentException)
    {
        Console.Error.WriteLine($"rilica: error: {path}: {e.Message}");
        return 1;
    }
});
root.Add(index);

// ---- inspect ----
var inspectInputs = new Argument<string[]>("inputs") { Description = "Bitcode files, IR as text, or archives of them", Arity = ArgumentArity.OneOrMore };
var inspect = new Command("inspect", "Count what the IR of a program is made of") { inspectInputs };
inspect.SetAction(result => InspectCommand.Run(result.GetRequiredValue(inspectInputs), Console.Out));
root.Add(inspect);

// ---- compile ----
var inputs = new Argument<string[]>("inputs") { Description = "Bitcode files, IR as text, or archives of them (of an archive, the members that are needed)", Arity = ArgumentArity.ZeroOrMore };
var output = new Option<string>("--output", "-o") { Description = "The assembly to write", Required = true };
var wholeArchives = new Option<string[]>("--whole-archive") { Description = "An archive whose members are all linked" };
var script = new Option<string?>("--script", "-T") { Description = "A linker script that lays the data out" };
var exports = new Option<string[]>("--export") { Description = "A symbol to make known to the host" };
var exportsIfDefined = new Option<string[]>("--export-if-defined") { Description = "A symbol to make known to the host if the program or an archive defines it" };
var exportAll = new Option<bool>("--export-all") { Description = "Make every function that is not local to its module known to the host" };
var imports = new Option<string[]>("--import") { Description = "MODULE=TYPE,ASSEMBLY: the functions of an import module are static methods of a type" };
var references = new Option<string[]>("--reference") { Description = "An assembly that --import or --start names the types of: an import that its type does not have is an error then, and not an exception when the function that calls it is first run" };
var staticLink = new Option<bool>("--static-link") { Description = "Put what the program uses of Rilica.Runtime and of the assemblies of --reference into its own assembly, which then needs no other file: only the types and methods that are used, and as internal ones, so that the assembly shows the program's exports alone. Rilica.Runtime.dll is taken from beside the assemblies of --reference where it is none of them. With --executable, what the program uses of its host is put into the assembly in the same way, and no application can run the program inside of its own process" };
var publicTypes = new Option<string[]>("--public-type") { Description = "With --static-link: a type (NAMESPACE.TYPE) of the assemblies that are put into the program's that stays public, with the types that its public members name (Rilica.LinuxSyscalls.LinuxSyscallHost, to give the program's host another standard output or root directory)" };
var start = new Option<string?>("--start") { Description = "TYPE,ASSEMBLY: the type whose method Start starts the program before the first of its exports runs, for a library with a C library (Rilica.LinuxSyscalls.LibraryStart,Rilica.LinuxSyscalls): whoever uses the assembly only calls its exports. Its _initialize (crt1-reactor.o) is what the type is given to call. With --address-model host" };
var executable = new Option<bool>("--executable") { Description = "Make a program that starts by itself of one with main that is linked with its C library and the library's start (crt1.o of musl, crt1-command.o of wasi-libc): `dotnet NAME.dll` runs it as the process that it is then in, with the arguments, the environment, the standard streams and the files of this process (of WASI: the current directory as /). NAME.dll has all that it needs in itself, and NAME.runtimeconfig.json is written beside it. The imports of the C library are bound to Rilica's host for it, whose assembly is taken from beside this tool unless --reference names it. An application of .NET can run a program of Linux on AArch64 as well, by a class as --hosted makes it. That has the name of the assembly, in the namespace of --namespace if there is one, and Rilica.LinuxSyscalls is compressed in the assembly. With --static-link the program has no such class" };
var main = new Option<string?>("--main") { Description = "TYPE,ASSEMBLY: as --executable, and the type whose method Run runs the program instead of Rilica.LinuxSyscalls.ProgramStart or Rilica.Wasi.ProgramStart, to give it another root directory or other streams. Its parameters are those of theirs, which it can call (the assembly is one of --reference)" };
var hosted = new Option<string?>("--hosted") { Description = "NAMESPACE.CLASS: make of a program with main, linked with musl and the library's start (crt1.o), a class by which an application of .NET runs it inside of its own process, as often as it likes and several times at once: `await CLASS.RunAsync(arguments)` returns its exit code, and CLASS.Start gives what there is to do with it while it runs. Its standard streams, environment and directory are those of the process unless Rilica.LinuxSyscalls.ProgramOptions says otherwise. The assembly refers to Rilica.LinuxSyscalls, which the application refers to as well, and has all else that it needs in itself. Rilica.LinuxSyscalls.dll and Rilica.Runtime.dll, which it needs, are written beside the assembly. With --executable, `dotnet NAME.dll` runs the same assembly too, and this names the class that such a program has anyway. Only for Linux on AArch64, with addresses of the host; a wrong access of the program's can end the application" };
var widestVector = new Option<int>("--widest-vector") { DefaultValueFactory = static _ => 256, Description = "The bits of the widest vector of the runtime that a vector of the program becomes, 128, 256 or 512; one that has more becomes several. 128 for Native AOT and Arm64, whose vectors have no more (default: 256)" };
var callbackSlots = new Option<int?>("--callback-slots") { Description = "How many functions of .NET the program can be given at a time to call through a pointer (Callbacks.Create of the assembly; default: 256 with --address-model host, and otherwise none)" };
var assemblyName = new Option<string?>("--assembly-name") { Description = "The name of the assembly (default: the output file's name)" };
var @namespace = new Option<string?>("--namespace") { Description = "The namespace of the generated types (default: the assembly's name), or of the class by which an application runs an --executable (default: none, but for an assembly's name with dots)" };
var stateMode = new Option<string?>("--state") { Description = "static: the program's state is in static fields; instance: in an object that every function takes last, so that several instances run on one memory (default: static, and instance for a program linked for a shared memory and for one that an application can run)" };
var addressModel = new Option<string?>("--address-model") { Description = "What a pointer of the program is. isolated (default, but for an --executable of Linux on AArch64): an address in a memory of the program's own, which a host makes and gives it; host: an address of the process, as in a native library, so that .NET code passes the program its own pointers and reads the program's. Only for 64-bit pointers, and an access by a wrong pointer is not kept from the rest of the process (not with --script, --max-memory, --unused-low-memory or --host rulidot)" };
var atomics = new Option<bool>("--atomics") { Description = "Several threads run the program at once: atomic operations are compiled as such" };
var baseAddress = new Option<long?>("--base") { Description = "The first address of the default layout (default: 65536, and 0 with addresses of the host)" };
var stackSize = new Option<long?>("--stack-size") { Description = "The size of the stack of the default layout, which is before the data (default: 1 MiB, and 8 MiB with --executable). A program that needs more ends with an access outside its memory. Not with --address-model host, where a program's variables are on the stack of the thread that runs it" };
var unusedLowMemory = new Option<long?>("--unused-low-memory") { Description = "How many bytes at the start of its memory the program never accesses: a constant offset below this is added to a masked address instead of to the pointer (default: the lowest address the link placed anything at, 65536 at most; 0: every address is masked whole)" };
var wholeFunctions = new Option<bool>("--whole-functions") { Description = "Compile every function as one method, also one that is then more than the JIT optimizes" };
var noInlining = new Option<bool>("--no-inlining") { Description = "Leave it to the JIT which functions it inlines: no function's method says to inline it or not to (but for those that work only in a method of their own, and the parts of a function that is too large for one)" };
var maxMemory = new Option<long?>("--max-memory") { Description = "The most memory the program may be given, in bytes (default: what the link said, or any amount). With 4294967296 (4 GiB) or less, a program of 64-bit pointers takes the low 32 bits of a pointer for the address and applies no mask: it is faster, and refuses a memory of more" };
var noArchiveIndex = new Option<bool>("--no-archive-index") { Description = "Ignore adjacent .rilica-index files and parse every archive member" };
var lto = new Option<bool>("--lto") { Description = "Link-time optimization: LLVM links the modules that are certainly of the program (the objects, and the archives given whole) into one and runs the passes of -O2 over it before the program is compiled, so that a function is inlined into its callers in other modules. Fewer instructions run; the compilation takes longer and makes more code" };
var host = new Option<string?>("--host") { Description = "rilica (default): an assembly for a host of Rilica's runtime; rulidot: one that Rulidot's host starts (with --rulidot-runtime)" };
var rulidotRuntime = new Option<string?>("--rulidot-runtime") { Description = "The Rulidot.Runtime.dll the assembly is for: its host takes an assembly of that build of its runtime only" };
var providers = new Option<string[]>("--provider") { Description = "An assembly whose types answer import modules of the program (it names them in its metadata, Rulidot.ImportProvider); it is merged into the program's afterwards. A later one answers a module in place of an earlier one" };
var customSections = new Option<string[]>("--custom-section") { Description = "NAME=FILE: a file that the program's description carries for its host under a name (unkernel.initrd, unkernel.cmdline, unkernel.datadisk)" };
var unsupportedCalls = new Option<string?>("--unsupported-calls") { Description = "What a call is of a function that the program's headers mark as one that cannot work (clang's attributes warning and error; musl's sysroot marks fork, sockets, pipes, ...), and one that must be a tail call and passes a variable of its caller. warn (default): a warning or an error, as the mark says; error: an error; ignore: nothing is said" };
var machineCode = new Option<string?>("--machine-code") { Description = "What is done with objects of AArch64's machine code, which assembly is made into (clang -c of a .S file), for a program of Linux on AArch64. lift (default): they are linked like any other object, and the functions of them that the program calls are translated, as is the assembly between the functions of a C file; skip: they are left out, and the functions in them are missing to the program. (Assembly in a function is translated in either case.)" };
var missingMachineCode = new Option<string?>("--machine-code-missing") { Description = "What machine code is that is not translated yet, of objects and of assembly in C. error (default): the program is not compiled, and the error names all of it; trap: the program ends if it comes to it" };
var machineCpu = new Option<string?>("--machine-cpu") { Description = "With --executable or --main: instructions for ciphers that a program of Linux on AArch64 is to find, or not to find, whatever the processor has that it runs on: +aes (AES and the products of GCM), +sha2 (SHA-1 and SHA-256), +crypto for both, and the same with -, several with commas (--machine-cpu=-aes,+sha2). The default is those that this processor has something like. Of any other program it is the setting Rilica.MachineCpu of the process (runtimeconfig.json)" };
var types = new Option<string?>("--types") { Description = "A type description, which `rilica types` makes of the library's C headers: the exported functions that it has get the types of C, and its structures, enumerations and constants are in the assembly. A description that does not fit the program is an error. With --address-model host" };
var untyped = new Option<string[]>("--untyped") { Description = "With --types: an exported function or variable that keeps the types it has without a description, or a structure that is to have no fields" };
var debug = new Option<string?>("--debug") { Description = "Write which line of the source each method's code is from, so that a stack trace names the C file and line (the program is compiled with clang -g). portable: a Portable PDB beside the assembly; embedded: inside the assembly's file; none (default)" };
var debugInlined = new Option<string?>("--debug-inlined") { Description = "The line that code of a function the C compiler inlined is said to be from. caller (default): the line of the call, in the function the code is in; callee: the line the code was written at" };
var verbose = new Option<bool>("--verbose", "-v") { Description = "Say what is done" };

var compile = new Command("compile", "Link modules of LLVM IR and compile them to an assembly")
{
    inputs, output, wholeArchives, script, exports, exportsIfDefined, exportAll, imports, references, staticLink, publicTypes, start, executable, main, hosted, callbackSlots, widestVector, assemblyName, @namespace, stateMode, addressModel, atomics, baseAddress, stackSize,
    maxMemory, unusedLowMemory, noInlining, wholeFunctions, lto, noArchiveIndex, host, rulidotRuntime, providers, customSections, unsupportedCalls, machineCode, missingMachineCode, machineCpu, types, untyped, debug, debugInlined, verbose,
};
compile.SetAction(result =>
{
    using var logging = LoggerFactory.Create(builder => builder
        .AddSimpleConsole(console => { console.SingleLine = true; console.TimestampFormat = "HH:mm:ss "; })
        .SetMinimumLevel(result.GetValue(verbose) ? LogLevel.Information : LogLevel.Warning));
    var logger = logging.CreateLogger("rilica");

    string[] inputPaths = result.GetValue(inputs) ?? [];
    string[] wholePaths = result.GetValue(wholeArchives) ?? [];
    LinkRequest request;
    bool isBundle = inputPaths.Length == 1 && wholePaths.Length == 0 && File.Exists(inputPaths[0]) && LinkBundle.IsBundle(inputPaths[0]);
    try
    {
        if (isBundle)
        {
            // A link that a build kept: its own inputs, script and exports
            request = LinkBundle.Read(inputPaths[0]);
        }
        else
        {
            request = new LinkRequest();
            foreach (string archive in wholePaths)
            {
                request.Inputs.Add(InputSource.Read(archive, wholeArchive: true));
            }

            foreach (string input in inputPaths)
            {
                request.Inputs.Add(InputSource.Read(input, wholeArchive: false));
            }

            if (result.GetValue(script) is { } scriptPath)
            {
                request.Script = File.ReadAllText(scriptPath);
                request.ScriptName = scriptPath;
            }
        }
    }
    catch (Exception e) when (e is IOException or LinkException)
    {
        Console.Error.WriteLine($"rilica: error: {e.Message}");
        return 1;
    }

    if (request.Inputs.Count == 0)
    {
        Console.Error.WriteLine("rilica: error: no input files");
        return 2;
    }

    request.ExportAll |= result.GetValue(exportAll);
    request.Base = result.GetValue(baseAddress);
    request.StackSize = result.GetValue(stackSize);
    request.Exports.AddRange(result.GetValue(exports) ?? []);
    request.ExportsIfDefined.AddRange(result.GetValue(exportsIfDefined) ?? []);
    request.MaxMemory = result.GetValue(maxMemory) ?? request.MaxMemory;
    request.UseArchiveIndexes = !result.GetValue(noArchiveIndex);
    request.LinkedPasses = result.GetValue(lto) ? Rilica.Llvm.ModuleLoader.DefaultPasses : null;

    if (result.GetValue(machineCode) is { } machineCodeMode)
    {
        if (!LinkRequest.TryParse(machineCodeMode, out MachineCodeMode mode))
        {
            Console.Error.WriteLine("rilica: error: --machine-code takes lift or skip");
            return 2;
        }

        request.MachineCode = mode;
    }

    if (result.GetValue(missingMachineCode) is { } whatIsMissing)
    {
        if (!LinkRequest.TryParse(whatIsMissing, out MissingMachineCode mode))
        {
            Console.Error.WriteLine("rilica: error: --machine-code-missing takes error or trap");
            return 2;
        }

        request.MissingMachineCode = mode;
    }

    string outputPath = result.GetRequiredValue(output);
    string? givenNamespace = result.GetValue(@namespace);
    if (givenNamespace is not null && AssemblyNames.ReadNamespace(givenNamespace) is null)
    {
        Console.Error.WriteLine($"rilica: error: --namespace takes names of C# with dots between them, not '{givenNamespace}'");
        return 2;
    }

    var options = new CompilerOptions
    {
        AssemblyName = result.GetValue(assemblyName) ?? Path.GetFileNameWithoutExtension(outputPath),
        Namespace = givenNamespace is null ? null : AssemblyNames.ReadNamespace(givenNamespace),
        Atomics = result.GetValue(atomics) || request.SharedMemory,
        UnusedLowMemory = result.GetValue(unusedLowMemory),
        CallbackSlots = result.GetValue(callbackSlots),
        WidestVector = result.GetValue(widestVector),
        StaticLink = result.GetValue(staticLink),
    };
    options.PublicTypes.AddRange(result.GetValue(publicTypes) ?? []);
    options.Inlining.Enabled = !result.GetValue(noInlining);
    options.MethodLimits.Split = !result.GetValue(wholeFunctions);
    if (!CompileCommand.TryParseDebug(result.GetValue(debug), out var debugInformation))
    {
        Console.Error.WriteLine($"rilica: error: {CompileCommand.DebugValues}");
        return 2;
    }

    options.DebugInformation = debugInformation;

    switch (result.GetValue(debugInlined))
    {
        case null or "caller":
            break;
        case "callee":
            options.InlinedLines = InlinedLines.Callee;
            break;
        default:
            Console.Error.WriteLine("rilica: error: --debug-inlined takes caller or callee");
            return 2;
    }

    switch (result.GetValue(unsupportedCalls))
    {
        case null or "warn":
            break;
        case "error":
            options.UnsupportedCalls = UnsupportedCalls.Error;
            break;
        case "ignore":
            options.UnsupportedCalls = UnsupportedCalls.Ignore;
            break;
        default:
            Console.Error.WriteLine("rilica: error: --unsupported-calls takes warn, error or ignore");
            return 2;
    }

    switch (result.GetValue(stateMode))
    {
        case "static":
            break;
        case "instance":
            options.StateMode = StateMode.Instance;
            break;
        case null:
            // A memory that is shared is one that several instances of the program run on
            options.StateMode = request.SharedMemory ? StateMode.Instance : StateMode.Static;
            break;
        default:
            Console.Error.WriteLine("rilica: error: --state takes static or instance");
            return 2;
    }

    AddressModel? model = null;
    switch (result.GetValue(addressModel))
    {
        case null:
            break;
        case "isolated":
            model = AddressModel.Isolated;
            break;
        case "host":
            model = AddressModel.Host;
            break;
        default:
            Console.Error.WriteLine("rilica: error: --address-model takes isolated or host");
            return 2;
    }

    request.AddressModel = model ?? AddressModel.Isolated;

    foreach (string binding in result.GetValue(imports) ?? [])
    {
        // MODULE=TYPE,ASSEMBLY
        int equals = binding.IndexOf('='), comma = binding.LastIndexOf(',');
        if (equals <= 0 || comma <= equals)
        {
            Console.Error.WriteLine($"rilica: error: --import takes MODULE=TYPE,ASSEMBLY, not '{binding}'");
            return 2;
        }

        options.ImportBindings[binding[..equals]] = new ImportBinding(binding[(comma + 1)..].Trim(), binding[(equals + 1)..comma].Trim());
    }

    if (result.GetValue(start) is { } startType)
    {
        if (TypeOf(startType) is not { } starts)
        {
            Console.Error.WriteLine($"rilica: error: --start takes TYPE,ASSEMBLY, not '{startType}'");
            return 2;
        }

        // (a program that has no such function is told so by the compiler, which says what it is for)
        options.Start = starts;
        request.ExportsIfDefined.Add(ProgramTargets.StartOfLibrary);
    }

    string? cpu = result.GetValue(machineCpu);
    if (cpu is not null && !ExecutableRequest.IsMachineCpu(cpu))
    {
        Console.Error.WriteLine($"rilica: error: --machine-cpu takes +aes, +sha2, +crypto and the same with -, with commas between them, not '{cpu}'");
        return 2;
    }

    if (cpu is not null && result.GetValue(main) is null && !result.GetValue(executable))
    {
        Console.Error.WriteLine("rilica: error: --machine-cpu is for --executable: any other program is told by the setting Rilica.MachineCpu of its process");
        return 2;
    }

    ExecutableRequest? program = null;
    if (result.GetValue(main) is { } mainType)
    {
        if (TypeOf(mainType) is not { } runs)
        {
            Console.Error.WriteLine($"rilica: error: --main takes TYPE,ASSEMBLY, not '{mainType}'");
            return 2;
        }

        program = new ExecutableRequest(runs, model, cpu);
    }
    else if (result.GetValue(executable))
    {
        // (each of these asks for what a program has not that an application runs as well)
        bool isForItselfAlone = options.StaticLink || options.PublicTypes.Count > 0 || options.CallbackSlots is > 0 || result.GetValue(stateMode) == "static" ||
            request.Exports.Count > 0 || request.ExportsIfDefined.Count > 0 || request.ExportAll || options.ImportBindings.ContainsKey("env");
        program = new ExecutableRequest(host: null, model, cpu, isForItselfAlone);
    }

    if (program is not null && Path.GetExtension(outputPath) is not (".dll" or ".exe"))
    {
        // (it would take the file for the name of a command of its own)
        Console.Error.WriteLine($"rilica: error: `dotnet` runs an assembly whose file is named NAME.dll, and not '{outputPath}'");
        return 2;
    }

    HostedRequest? hostedProgram = null;
    if (result.GetValue(hosted) is { } hostedName)
    {
        if (HostedRequest.ClassOf(hostedName) is not { } hostedClass)
        {
            Console.Error.WriteLine($"rilica: error: --hosted takes the name of a class (NAMESPACE.CLASS), not '{hostedName}'");
            return 2;
        }

        // (what else does not go with it, the compiler says)
        string? contradiction =
            result.GetValue(main) is not null ? "--main: Rilica.LinuxSyscalls runs the program as a process too (--executable), as it does for the application" :
            model == AddressModel.Isolated ? "--address-model isolated: the program's pointers are addresses of the process" :
            result.GetValue(stateMode) == "static" ? "--state static: each run has a state of its own" :
            result.GetValue(staticLink) ? "--static-link: Rilica.LinuxSyscalls is what programs and their application share, and all else is in the assembly already" :
            options.PublicTypes.Count > 0 ? "--public-type: the types of the host are those of Rilica.LinuxSyscalls, which the application refers to" :
            null;
        if (contradiction is not null)
        {
            Console.Error.WriteLine($"rilica: error: --hosted does not go with {contradiction}");
            return 2;
        }

        hostedProgram = new HostedRequest(hostedClass);
    }

    // TYPE,ASSEMBLY
    static ImportBinding? TypeOf(string value) => value.LastIndexOf(',') is > 0 and var comma && comma < value.Length - 1
        ? new ImportBinding(value[(comma + 1)..].Trim(), value[..comma].Trim())
        : null;

    options.Untyped.UnionWith(result.GetValue(untyped) ?? []);
    if (options.Untyped.Count > 0 && result.GetValue(types) is null)
    {
        Console.Error.WriteLine("rilica: error: --untyped is for --types: without it, every function keeps the types that it has");
        return 2;
    }

    try
    {
        if (result.GetValue(types) is { } typesPath)
        {
            request.Types = new LibraryTypes { File = typesPath, Directory = Directory.GetCurrentDirectory(), Ways = new("", "--untyped NAME", "--namespace NAME", "--types") };
            options.Types = request.Types.ReadFile();
        }

        string[] referencePaths = result.GetValue(references) ?? [];
        foreach (string reference in referencePaths)
        {
            options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(reference), reference));
        }

        if (options.StaticLink && program is null && !options.References.Exists(reference => reference.Name == options.RuntimeAssemblyName))
        {
            // What is beside the host is the runtime that it was built with
            string runtime = options.RuntimeAssemblyName + ".dll";
            if (referencePaths.Select(reference => Path.Combine(Path.GetDirectoryName(reference) ?? "", runtime)).FirstOrDefault(File.Exists) is not { } path)
            {
                Console.Error.WriteLine($"rilica: error: --static-link needs {runtime}, which is not beside an assembly of --reference: name it by a --reference of its own");
                return 2;
            }

            options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(path), path));
        }
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or CompileException or ToolchainException)
    {
        Console.Error.WriteLine($"rilica: error: {e.Message}");
        return 1;
    }

    switch (result.GetValue(host))
    {
        case null or "rilica":
            break;
        case "rulidot":
            try
            {
                if (result.GetValue(rulidotRuntime) is not { } runtimePath)
                {
                    Console.Error.WriteLine("rilica: error: --host rulidot takes the runtime the assembly is for (--rulidot-runtime Rulidot.Runtime.dll)");
                    return 2;
                }

                options.Host = HostKind.Rulidot;
                options.Rulidot = new RulidotOptions { Runtime = RulidotRuntime.Read(File.ReadAllBytes(runtimePath), runtimePath) };
                options.Rulidot.Providers.AddRange(ProviderFiles.Read(result.GetValue(providers) ?? []));

                foreach (string section in result.GetValue(customSections) ?? [])
                {
                    int equals = section.IndexOf('=');
                    if (equals <= 0)
                    {
                        Console.Error.WriteLine($"rilica: error: --custom-section takes NAME=FILE, not '{section}'");
                        return 2;
                    }

                    options.Rulidot.CustomSections.Add(new CustomSection(section[..equals], File.ReadAllBytes(section[(equals + 1)..])));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CompileException)
            {
                Console.Error.WriteLine($"rilica: error: {e.Message}");
                return 1;
            }

            break;
        default:
            Console.Error.WriteLine("rilica: error: --host takes rilica or rulidot");
            return 2;
    }

    return CompileCommand.Run(request, options, program, outputPath, logger, hostedProgram);
});
root.Add(compile);

root.Add(LibraryCommand.Create());
root.Add(TypesCommand.Create(flagsOfClang));
root.Add(SysrootCommand.Create());

// ---- modules ----
var moduleLibraries = new Argument<string[]>("libraries") { Description = "Libraries of C# with hooks of a kernel ([KernelInit], [ProcFile]) or its input driver ([KernelInput])", Arity = ArgumentArity.OneOrMore };
var moduleApi = new Option<string>("--api") { Description = "The assembly the libraries are written against (Rulidot.Kernel.Modules.dll)", Required = true };
var moduleOutput = new Option<string>("--output", "-o") { Description = "The directory to write into", Required = true };
var modules = new Command(
    "modules",
    $"Make of libraries of C# what links them into a kernel for Rulidot's host: the providers of their hooks ({ModulesCommand.HooksFile}) and of their input driver ({ModulesCommand.InputFile}) for `compile --provider`, and the hooks for the kernel's side ({ModulesCommand.HookListFile})")
{
    moduleLibraries, moduleApi, moduleOutput,
};
modules.SetAction(result => ModulesCommand.Run(result.GetRequiredValue(moduleLibraries), result.GetRequiredValue(moduleApi), result.GetRequiredValue(moduleOutput), Console.Out));
root.Add(modules);

// ---- nm ----
var nmInput = new Argument<string>("bundle") { Description = "A link bundle (what `rilica ld` wrote)" };
var nm = new Command("nm", "Print the symbols of a link bundle with their addresses, as nm -n does") { nmInput };
nm.SetAction(result =>
{
    Console.Out.Write(LinkBundle.ReadSymbols(result.GetRequiredValue(nmInput)));
    return 0;
});
root.Add(nm);

// ---- map ----
var mapInput = new Argument<string>("bundle") { Description = "A link bundle (what `rilica ld` wrote)" };
var mapOutput = new Option<string?>("--output", "-o") { Description = "The file to write the map to (default: standard output)" };
var mapImage = new Option<string?>("--image") { Description = "A file to write the program's initial memory to, from address 0 to the end of what the link placed" };
var mapCompare = new Option<string?>("--compare") { Description = "The map of another linker's link of the same program (wasm-ld's -Map): instead of the map, say whether every piece of data and every symbol is at the address the other gave it (the exit code is 1 when not)" };
var map = new Command("map", "Print what a kept link placed where, as a linker's map (what `rilica ld -Map=FILE` writes): every piece of data with its module and its symbols, in the columns of wasm-ld's map, and the table of functions")
{
    mapInput, mapOutput, mapImage, mapCompare,
};
map.SetAction(result => MapCommand.Run(result.GetRequiredValue(mapInput), result.GetValue(mapOutput), result.GetValue(mapImage), Console.Out, result.GetValue(mapCompare)));
root.Add(map);

// ---- profile ----
var profiled = new Argument<string>("assembly") { Description = "An assembly that `rilica compile` wrote" };
var profileCommand = new Argument<string[]>("command") { Description = "What runs the assembly on .NET, with its arguments (`dotnet NAME.dll FILE`, or an application that uses it), behind two dashes", Arity = ArgumentArity.OneOrMore };
var profileOutput = new Option<string>("--output", "-o") { Description = "The profile to write (NAME.mibc)", Required = true };
var profile = new Command("profile", "Run a command and have .NET count how often each way through an assembly is taken, for Native AOT to compile that assembly by: rilica profile NAME.dll -o NAME.mibc -- COMMAND [ARG...]")
{
    profiled, profileCommand, profileOutput,
};
profile.SetAction(result => ProfileCommand.Run(result.GetRequiredValue(profiled), result.GetRequiredValue(profileOutput), result.GetRequiredValue(profileCommand)));
root.Add(profile);

// ---- section ----
var sectionModule = new Argument<string>("module") { Description = "A WebAssembly module" };
var sectionName = new Argument<string?>("name") { Description = "The custom section's name (without one, the names of all are listed)", Arity = ArgumentArity.ZeroOrOne };
var sectionOutput = new Option<string?>("--output", "-o") { Description = "The file to write the section's content to (default: standard output)" };
var section = new Command("section", "Write a custom section of a WebAssembly module: what a kernel file carries beside the kernel (unkernel.initrd, unkernel.cmdline, unkernel.datadisk)")
{
    sectionModule, sectionName, sectionOutput,
};
section.SetAction(result =>
{
    string path = result.GetRequiredValue(sectionModule);
    try
    {
        byte[] module = File.ReadAllBytes(path);
        if (result.GetValue(sectionName) is not { } name)
        {
            foreach (string custom in Rilica.Wasm.WasmSections.CustomNames(module))
            {
                Console.WriteLine(custom);
            }

            return 0;
        }

        if (Rilica.Wasm.WasmSections.FindCustom(module, name) is not { } content)
        {
            Console.Error.WriteLine($"rilica: error: {path} has no custom section '{name}'");
            return 1;
        }

        if (result.GetValue(sectionOutput) is { } file)
        {
            File.WriteAllBytes(file, content);
        }
        else
        {
            using var output = Console.OpenStandardOutput();
            output.Write(content);
        }

        return 0;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Rilica.Wasm.WasmObjectException)
    {
        Console.Error.WriteLine($"rilica: error: {path}: {e.Message}");
        return 1;
    }
});
root.Add(section);

return root.Parse(own).Invoke();
