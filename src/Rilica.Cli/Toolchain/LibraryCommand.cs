using System.CommandLine;
using Microsoft.Extensions.Logging;
using Rilica.Compiler;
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
            inputs, output, exports, exportFiles, exportPatterns, list, @namespace, sysroot, wholeArchive, malloc, lto, debug, verbose,
        };
        command.SetAction(result => Run(
            new Arguments
            {
                Inputs = result.GetRequiredValue(inputs),
                Output = result.GetValue(output),
                Exports = result.GetValue(exports) ?? [],
                ExportFiles = result.GetValue(exportFiles) ?? [],
                ExportPatterns = result.GetValue(exportPatterns) ?? [],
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
        public bool IsList { get; init; }
        public string? Namespace { get; init; }
        public string? Sysroot { get; init; }
        public bool WholeArchive { get; init; }
        public string? Malloc { get; init; }
        public bool LinkTimeOptimization { get; init; }
        public string? Debug { get; init; }
        public bool IsVerbose { get; init; }

        public bool NamesExports => Exports.Length + ExportFiles.Length + ExportPatterns.Length > 0;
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
                foreach (var candidate in CandidatesOf(sources).Names.OrderBy(static candidate => candidate.Name, StringComparer.Ordinal))
                {
                    output.WriteLine(arguments.IsVerbose ? $"{candidate.Name}\t{candidate.Origin}{(candidate.IsAlias ? "\talias" : "")}" : candidate.Name);
                }

                return 0;
            }

            if (!arguments.NamesExports)
            {
                error.WriteLine($"rilica: error: {MessageForNoExports(CandidatesOf(sources))}");
                return 2;
            }

            return Compile(arguments, sources, new MessageLogger("rilica", error, arguments.IsVerbose));
        }
        catch (Exception e) when (e is ToolchainException or LinkException or ModuleLoadException or IOException or UnauthorizedAccessException)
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
            return arguments.Output is not null || arguments.NamesExports ? "--list writes no assembly: it goes with neither -o nor --export" : null;
        }

        return
            arguments.Output is null ? "no output file (-o NAME.dll)" :
            Path.GetExtension(arguments.Output) != ".dll" || Path.GetFileNameWithoutExtension(arguments.Output).Length == 0
                ? $"a class library is a file named NAME.dll, and not '{arguments.Output}'" :
            arguments.Namespace is { } name && AssemblyNames.ReadNamespace(name) is null ? $"--namespace takes names of C# with dots between them, not '{name}'" :
            arguments.Malloc is not (null or "host" or "musl") ? "--malloc takes host or musl" :
            !CompileCommand.TryParseDebug(arguments.Debug, out _) ? CompileCommand.DebugValues :
            null;
    }

    private static ExportCandidates CandidatesOf(List<InputSource> sources) =>
        ExportCandidates.Of(sources, new AssemblyOptions(Compiler.Compiler.IsCompiled, HasModuleLevel: true));

    private static string MessageForNoExports(ExportCandidates candidates)
    {
        const string how = "no function to make public: name some by --export, --export-file or --export-pattern";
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
        request.Exports.AddRange(ExportsOf(arguments, sources));

        var options = new CompilerOptions
        {
            AssemblyName = assemblyName,
            Namespace = arguments.Namespace is { } name ? AssemblyNames.ReadNamespace(name) : AssemblyNames.NamespaceOf(assemblyName),
            DebugInformation = debug,
        };
        LibraryRequest.Complete(request, options, isStarted: true);

        // Of definitions that may replace each other (weak ones), the first counts
        logger.LogInformation(
            "This does the same{Exception}: {Command}",
            IsOrderOfCompile(request) ? " as" : ", except that it links the archives of --whole-archive before the other files",
            Shell.Line(CompileLineOf(request, options, output)));
        return CompileCommand.Run(request, options, executable: null, output, logger);
    }

    /// <summary>The functions that the command line names or has a pattern for, each once.</summary>
    private static IEnumerable<string> ExportsOf(Arguments arguments, List<InputSource> sources)
    {
        var names = arguments.Exports.Concat(arguments.ExportFiles.SelectMany(ExportNames.ReadFile)).ToList();
        if (arguments.ExportPatterns.Length > 0)
        {
            // (nothing but a pattern needs all members to be read)
            string[] candidates = [.. CandidatesOf(sources).Names.Select(static candidate => candidate.Name).Order(StringComparer.Ordinal)];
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

    /// <summary>Whether <c>rilica compile</c> takes the inputs in the order that they have here. It takes whole archives first.</summary>
    /// <remarks>The place of the start file does not matter: it defines nothing that another file does.</remarks>
    private static bool IsOrderOfCompile(LinkRequest request) =>
        !request.Inputs.SkipWhile(static input => IsWholeArchive(input) || Path.GetFileName(input.Path).StartsWith("crt1", StringComparison.Ordinal)).Any(IsWholeArchive);

    private static bool IsWholeArchive(InputSource input) => input is { IsArchive: true, WholeArchive: true };

    private static IEnumerable<string> CompileLineOf(LinkRequest request, CompilerOptions options, string output) =>
    [
        "rilica", "compile",
        .. request.Inputs.SelectMany(static input => IsWholeArchive(input) ? (string[])["--whole-archive", input.Path] : [input.Path]),
        .. request.Exports.SelectMany(static name => (string[])["--export", name]),
        .. LibraryRequest.OptionsOf(options),
        .. options.Namespace != options.AssemblyName ? ["--namespace", options.Namespace!] : (string[])[],
        .. request.LinkedPasses is not null ? ["--lto"] : (string[])[],
        .. options.DebugInformation != DebugInformation.None ? ["--debug", options.DebugInformation == DebugInformation.Portable ? "portable" : "embedded"] : (string[])[],
        "-o", output,
    ];
}
