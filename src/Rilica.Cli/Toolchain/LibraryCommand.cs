using System.CommandLine;
using Microsoft.Extensions.Logging;
using Rilica.Cli.Toolchain.Types;
using Rilica.Compiler;
using Rilica.Compiler.Types;
using Rilica.Linker;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica library</c>: makes an assembly of a library of C (archives, objects) that shows the functions which are named.
/// </summary>
internal static class LibraryCommand
{
    /// <summary>How many of the functions there are an error names.</summary>
    private const int NamedCandidates = 5;

    public static Command Create()
    {
        var inputs = new Argument<string[]>("inputs") { Description = "The library: archives and objects of LLVM bitcode for aarch64-unknown-linux-musl, or of AArch64 machine code", Arity = ArgumentArity.OneOrMore };
        var output = new Option<string?>("--output", "-o") { Description = "The assembly to write (NAME.dll); the functions are methods of NAME.Exports" };
        var exports = new Option<string[]>("--export") { Description = "A function to make public" };
        var exportFiles = new Option<string[]>("--export-file") { Description = "A file with the name of a function in each line (# begins a comment)" };
        var exportPatterns = new Option<string[]>("--export-pattern") { Description = "Make every function public that --list prints and that matches the pattern (*, ?, [a-z])" };
        var headers = new Option<string[]>("--header") { Description = "A header of the library: its functions get the types that they have there, which are also written to NAME.types.json. Without --export, --export-file and --export-pattern, all functions that the headers declare and the inputs define are public" };
        var headerFlags = new Option<string[]>("--header-flag") { Description = "An option for the clang that reads the headers (--header-flag=-DNAME)" };
        var types = new Option<string?>("--types") { Description = "In place of --header, a type description (`rilica types`)" };
        var untyped = new Option<string[]>("--untyped") { Description = "With --header or --types: a function that keeps the types it has without them, or a structure that is to have no fields" };
        var clang = TypesCommand.ClangOption();
        var list = new Option<bool>("--list") { Description = "Print the functions that the library defines for others, and write nothing: all but those that are static, hidden, inline, or machine code" };
        var @namespace = new Option<string?>("--namespace") { Description = "The namespace of the types (default: NAME, with _ for what a name of C# cannot have)" };
        var sysroot = SysrootCommand.SysrootOption();
        var wholeArchive = new Option<bool>("--whole-archive") { Description = "Link every member of the archives, and not those alone that the public functions need" };
        var malloc = new Option<string?>("--malloc") { Description = "host (default): the library's malloc gives memory of .NET's NativeMemory; musl: it is the C library's own" };
        var lto = new Option<bool>("--lto") { Description = "Link-time optimization, as of `rilica compile`" };
        var debug = new Option<string?>("--debug") { Description = "portable, embedded or none (default): lines of the source for stack traces, as of `rilica compile`" };
        var verbose = new Option<bool>("--verbose", "-v") { Description = "Say what is done, and how `rilica compile` is told the same; with --list, print the file of each function" };
        var command = new Command("library", "Make a class library of C# of a library of C: `rilica library libfoo.a --export foo_run -o Foo.dll` makes Foo.Exports.foo_run. The C library is linked too, and the assembly needs no other file")
        {
            inputs, output, exports, exportFiles, exportPatterns, headers, headerFlags, types, untyped, list, @namespace, sysroot, clang, wholeArchive, malloc, lto, debug, verbose,
        };
        command.SetAction(result => Run(
            new Arguments
            {
                Inputs = result.GetRequiredValue(inputs),
                Output = result.GetValue(output),
                Exports = result.GetValue(exports) ?? [],
                ExportFiles = result.GetValue(exportFiles) ?? [],
                ExportPatterns = result.GetValue(exportPatterns) ?? [],
                Headers = result.GetValue(headers) ?? [],
                HeaderFlags = result.GetValue(headerFlags) ?? [],
                Types = result.GetValue(types),
                Untyped = result.GetValue(untyped) ?? [],
                Clang = result.GetValue(clang),
                IsList = result.GetValue(list),
                Namespace = result.GetValue(@namespace),
                Sysroot = result.GetValue(sysroot),
                WholeArchive = result.GetValue(wholeArchive),
                Malloc = result.GetValue(malloc),
                LinkTimeOptimization = result.GetValue(lto),
                Debug = result.GetValue(debug),
                IsVerbose = result.GetValue(verbose) || MessageLogger.IsVerboseByEnvironment,
            },
            Console.Out,
            Console.Error));
        return command;
    }

    /// <summary>What the command line says.</summary>
    private sealed record Arguments
    {
        public required string[] Inputs { get; init; }
        public string? Output { get; init; }
        public required string[] Exports { get; init; }
        public required string[] ExportFiles { get; init; }
        public required string[] ExportPatterns { get; init; }
        public required string[] Headers { get; init; }
        public required string[] HeaderFlags { get; init; }
        public string? Types { get; init; }
        public required string[] Untyped { get; init; }
        public string? Clang { get; init; }
        public bool IsList { get; init; }
        public string? Namespace { get; init; }
        public string? Sysroot { get; init; }
        public bool WholeArchive { get; init; }
        public string? Malloc { get; init; }
        public bool LinkTimeOptimization { get; init; }
        public string? Debug { get; init; }
        public bool IsVerbose { get; init; }

        public bool NamesExports => Exports.Length + ExportFiles.Length + ExportPatterns.Length > 0;
        public bool HasTypes => Headers.Length > 0 || Types is not null;
    }

    private static int Run(Arguments arguments, TextWriter output, TextWriter error)
    {
        if (ProblemOf(arguments) is { } problem)
        {
            error.WriteLine($"rilica: error: {problem}");
            return 2;
        }

        try
        {
            var sources = arguments.Inputs.Select(path => NamedInput.Read(path, arguments.WholeArchive)).ToList();
            if (arguments.IsList)
            {
                foreach (var candidate in ExportCandidates.Of(sources).Names.OrderBy(static candidate => candidate.Name, StringComparer.Ordinal))
                {
                    output.WriteLine(arguments.IsVerbose ? $"{candidate.Name}\t{candidate.Origin}{(candidate.IsAlias ? "\talias" : "")}" : candidate.Name);
                }

                return 0;
            }

            if (!arguments.NamesExports && !arguments.HasTypes)
            {
                error.WriteLine($"rilica: error: {MessageForNoExports(ExportCandidates.Of(sources))}");
                return 2;
            }

            return Compile(arguments, sources, new MessageLogger("rilica", error, arguments.IsVerbose));
        }
        catch (Exception e) when (e is ToolchainException or LinkException or CompileException or ModuleLoadException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }

    /// <summary>What is wrong with the command line itself, or null.</summary>
    private static string? ProblemOf(Arguments arguments)
    {
        if (arguments.IsList)
        {
            return arguments.Output is not null || arguments.NamesExports || arguments.HasTypes || arguments.HeaderFlags.Length + arguments.Untyped.Length > 0 ? "--list writes no assembly: it goes with neither -o nor --export nor --header" : null;
        }

        return
            arguments.Output is null ? "no output file (-o NAME.dll)" :
            Path.GetExtension(arguments.Output) != ".dll" || Path.GetFileNameWithoutExtension(arguments.Output).Length == 0
                ? $"a class library is a file named NAME.dll, and not '{arguments.Output}'" :
            arguments.Namespace is { } name && AssemblyNames.ReadNamespace(name) is null ? $"--namespace takes names of C# with dots between them, not '{name}'" :
            arguments is { Headers.Length: > 0, Types: not null } ? "--types names the types that are made of headers, and --header the headers: only one of them can be" :
            arguments is { Headers.Length: 0, HeaderFlags.Length: > 0 } ? "--header-flag is for --header: there is no header to read" :
            arguments is { HasTypes: false, Untyped.Length: > 0 } ? "--untyped is for --header or --types: without them, every function has the types of the program" :
            arguments.Malloc is not (null or "host" or "musl") ? "--malloc takes host or musl" :
            !CompileCommand.TryParseDebug(arguments.Debug, out _) ? CompileCommand.DebugValues :
            null;
    }

    /// <param name="types">What has types for functions, none of which is there, or null.</param>
    private static string MessageForNoExports(ExportCandidates candidates, TypeDescription? types = null)
    {
        string how = types is null
            ? "no function to make public: name some by --export, --export-file or --export-pattern"
            : $"no function to make public: {types.Name} declares none that the inputs define for others";
        if (candidates.Names.Count == 0)
        {
            string reasons = string.Join(", ", candidates.LeftOut.Select(static reason => $"{reason.Value} {reason.Key}"));
            return $"{how}. The inputs define none for others{(reasons.Length > 0 ? $" ({reasons})" : "")}";
        }

        var names = candidates.Names.Select(static candidate => candidate.Name).Order(StringComparer.Ordinal).Take(NamedCandidates);
        string more = candidates.Names.Count > NamedCandidates ? ", ..." : "";
        return $"{how}. The inputs define {candidates.Names.Count}: {string.Join(", ", names)}{more} (--list prints them all)";
    }

    private static int Compile(Arguments arguments, List<InputSource> sources, MessageLogger logger)
    {
        var sysroot = Sysroot.Find(arguments.Sysroot, logger);
        CompileCommand.TryParseDebug(arguments.Debug, out var debug);
        string output = arguments.Output!, assemblyName = Path.GetFileNameWithoutExtension(output);
        if (Path.GetDirectoryName(Path.GetFullPath(output)) is { } directory && !Directory.Exists(directory))
        {
            throw new ToolchainException($"cannot write {output}: there is no directory {directory}");
        }

        var request = new LinkRequest { LinkedPasses = arguments.LinkTimeOptimization ? ModuleLoader.DefaultPasses : null };
        request.Inputs.Add(NamedInput.Read(sysroot.PathOf("crt1-reactor.o"), wholeArchive: false));
        request.Inputs.AddRange(sources);
        if (arguments.Malloc == "musl")
        {
            request.Inputs.Add(NamedInput.Read(sysroot.PathOf("malloc-musl.o"), wholeArchive: false));
        }

        request.Inputs.Add(NamedInput.Read(sysroot.PathOf("libc.a"), wholeArchive: false));

        var options = new CompilerOptions
        {
            AssemblyName = assemblyName,
            Namespace = arguments.Namespace is { } name ? AssemblyNames.ReadNamespace(name) : AssemblyNames.NamespaceOf(assemblyName),
            DebugInformation = debug,
        };
        LibraryRequest.Complete(request, options, isStarted: true);
        var types = arguments.HasTypes ? TypesOf(arguments) : null;
        string placeOfTypes = DescriptionFile.PathOf(output, assemblyName);
        if (types is { Headers.Count: > 0 })
        {
            DescriptionFile.CheckRoom(placeOfTypes, assemblyName);
        }

        if (types is not null)
        {
            var description = types.Read(arguments.Clang, TypesCommand.ClangOptionName, sysroot.Directory, logger);
            LibraryRequest.GiveTypes(request, options, types, description, arguments.Untyped);
            if (types.ProblemOfNamespace(description, options.Namespace!) is { } problem)
            {
                logger.LogWarning("{Problem}", problem);
            }
        }

        request.Exports.AddRange(ExportsOf(arguments, sources, options.Types));
        CompileLine.Tell(request, options, LibraryRequest.OptionsOf(options, types is { Headers.Count: > 0 } ? placeOfTypes : types?.FullPath), output, logger);
        int exitCode = CompileCommand.Run(request, options, executable: null, output, logger);
        if (exitCode == 0)
        {
            DescriptionFile.Remove(placeOfTypes, assemblyName, given: types?.FullPath);
            if (types is { Headers.Count: > 0 })
            {
                DescriptionFile.Write(placeOfTypes, assemblyName, options.Types!);
                logger.LogInformation("Wrote {Types}, the types of the headers", placeOfTypes);
            }
        }

        return exitCode;
    }

    private static LibraryTypes TypesOf(Arguments arguments) => new()
    {
        Headers = arguments.Headers,
        HeaderFlags = arguments.HeaderFlags,
        File = arguments.Types,
        Directory = Directory.GetCurrentDirectory(),
        Ways = new("--header-flag=-DNAME", "--untyped NAME", "--namespace NAME", "--types"),
    };

    /// <summary>The functions that the command line names or has a pattern for, each once, or else those that the headers declare.</summary>
    private static IEnumerable<string> ExportsOf(Arguments arguments, List<InputSource> sources, TypeDescription? types)
    {
        if (!arguments.NamesExports)
        {
            // (what the headers declare and nobody defines can be of another system, or of another build of the library)
            var candidatesOfTypes = ExportCandidates.Of(sources);
            string[] declared =
            [
                .. candidatesOfTypes.Names.Select(static candidate => candidate.Name).Union(candidatesOfTypes.HiddenNames, StringComparer.Ordinal)
                    .Where(name => types!.Functions.ContainsKey(name) || types.Skipped.ContainsKey(name)),
            ];
            return declared.Length > 0 ? declared : throw new ToolchainException(MessageForNoExports(candidatesOfTypes, types));
        }

        var names = arguments.Exports.Concat(arguments.ExportFiles.SelectMany(ExportNames.ReadFile)).ToList();
        if (arguments.ExportPatterns.Length > 0)
        {
            // (nothing but a pattern needs all members to be read)
            string[] candidates = [.. ExportCandidates.Of(sources).Names.Select(static candidate => candidate.Name).Order(StringComparer.Ordinal)];
            foreach (string pattern in arguments.ExportPatterns)
            {
                var glob = new Glob(pattern);
                string[] matches = [.. candidates.Where(glob.Matches)];
                names.AddRange(matches.Length > 0
                    ? matches
                    : throw new ToolchainException($"--export-pattern: no function that the inputs define for others matches '{pattern}' (--list prints them)"));
            }
        }

        return names.Count > 0 ? names.Distinct(StringComparer.Ordinal) : throw new ToolchainException("--export-file names no function");
    }
}
