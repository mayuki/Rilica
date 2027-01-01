using System.Reflection;
using Microsoft.Extensions.Logging;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Llvm;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica ld.lld</c>: the linker that clang starts for a program for Linux (<c>--ld-path</c>). It reads the command line that
/// clang writes for GNU ld and lld, and makes an assembly.
/// </summary>
internal static class GnuLdCommand
{
    /// <summary>The name by which clang knows the linker, and by which it writes its messages.</summary>
    public const string Name = "ld.lld";

    public static int Run(IReadOnlyList<string> commandLine) => Run(commandLine, Console.Out, Console.Error);

    internal static int Run(IReadOnlyList<string> commandLine, TextWriter output, TextWriter error)
    {
        var logger = MessageLogger.ForBuild($"rilica {Name}", error);
        try
        {
            var arguments = GnuLdArguments.Parse(commandLine);
            if (arguments.AsksForHelp)
            {
                output.Write(Help);
                return 0;
            }

            if (arguments.Version.IsAsked)
            {
                output.WriteLine(VersionLine());
                if (arguments.Version.IsAll || arguments.Inputs.Count == 0)
                {
                    return 0;
                }
            }

            Link(arguments, logger);
            return 0;
        }
        catch (Exception e) when (e is ToolchainException or LinkException or CompileException or ModuleLoadException or Wasm.WasmObjectException or IOException or UnauthorizedAccessException)
        {
            logger.LogError("{Message}", e.Message);
            return 1;
        }
    }

    private static void Link(GnuLdArguments arguments, ILogger logger)
    {
        if (!arguments.IsShared && arguments.AssemblyName is not null)
        {
            throw new ToolchainException("--rilica-assembly-name is for -shared: the assembly of a program has the name of its file");
        }

        if (!arguments.IsShared && arguments.Exports.Count + arguments.ExportFiles.Count > 0)
        {
            throw new ToolchainException("--rilica-export and --rilica-export-file are for -shared: a program has no functions for others");
        }

        if (arguments.Inputs.Count == 0)
        {
            throw new ToolchainException("no input files");
        }

        if (arguments.WithoutEffect.Count > 0)
        {
            logger.LogInformation("These arguments have no effect on an assembly: {Arguments}", string.Join(' ', arguments.WithoutEffect));
        }

        if (arguments.IsRelocatable)
        {
            Join(arguments, logger);
            return;
        }

        var settings = TargetSettings.Find(arguments.Output);
        if (settings is not null)
        {
            Take(settings, arguments, logger);
        }

        var ofCargo = arguments.IsShared ? null : CargoProgram.Of(arguments);
        using LinkOutput output = arguments.IsShared
            ? new LibraryOutput(arguments.Output, arguments.AssemblyName) { CopyTo = settings?.CopyTo, Types = arguments.TypesOfLibrary() }
            : new ProgramOutput(arguments.Output, ofCargo?.Name) { CopyTo = settings?.CopyTo ?? ofCargo?.Assembly };
        output.Check(arguments.Inputs.Where(static input => !input.IsLibrary).Select(static input => input.Name), logger);
        output.Remove();
        try
        {
            var sysroot = Sysroot.Find(arguments.Sysroot, logger);
            var inputs = GnuLdInputs.Read(arguments, sysroot);
            var request = new LinkRequest { UseArchiveIndexes = true, LinkedPasses = arguments.LinkTimeOptimization ? ModuleLoader.DefaultPasses : null };
            request.Inputs.AddRange(inputs.Sources);
            var options = new CompilerOptions
            {
                AssemblyName = output.Name,
                Namespace = arguments.Namespace ?? (arguments.IsShared ? AssemblyNames.NamespaceOf(output.Name) : null),
                DebugInformation = arguments.Debug ?? DebugInformation.None,
            };
            if (output is LibraryOutput library)
            {
                LinkLibrary(arguments, inputs, sysroot, request, options, library, logger);
            }
            else
            {
                LinkProgram(inputs, request, options, output, logger);
            }

            output.Finish(logger);
            output.Copy(hasSymbols: options.DebugInformation == DebugInformation.Portable, logger);
        }
        catch
        {
            output.Remove();
            throw;
        }
    }

    /// <summary>Makes one object of the inputs (<c>-r</c>), which is one of their link later.</summary>
    private static void Join(GnuLdArguments arguments, ILogger logger)
    {
        if (arguments.IsShared)
        {
            throw new ToolchainException("-r and -shared may not be used together");
        }

        var inputs = GnuLdInputs.Read(arguments, Sysroot.Find(arguments.Sysroot, logger));
        if (inputs.Sources.Find(static source => source is { IsArchive: true, WholeArchive: false }) is { } archive)
        {
            throw new ToolchainException($"-r takes all objects of an archive or none: give {archive.Path} to the link of the program, or put it between --whole-archive and --no-whole-archive");
        }

        JoinedObjects.Write(arguments.Output, inputs.Sources.SelectMany(static source => source.Members));
    }

    private static void Take(TargetSettings settings, GnuLdArguments arguments, ILogger logger)
    {
        if (!arguments.IsShared && settings.ItemsOfLibrary is { Count: > 0 } items)
        {
            throw new ToolchainException($"{settings.File}: {string.Join(" and ", items)} {(items.Count == 1 ? "is" : "are")} for libraries, and {arguments.Output} is linked as a program (without -shared)");
        }

        logger.LogInformation(
            settings.IsTarget ? "Using the settings of {Output} in {File}" : "Using the defaults of {File}, which has no target {Output}",
            settings.IsTarget ? [arguments.Output, settings.File] : [settings.File, arguments.Output]);
        arguments.Take(settings);
    }

    private static void LinkProgram(GnuLdInputs inputs, LinkRequest request, CompilerOptions options, LinkOutput output, ILogger logger)
    {
        CompileLine.Tell(request, options, ["--executable"], output.Assembly, logger);
        var modules = request.Load(logger);

        // (a program may have a start of its own)
        if (!inputs.HasStartFile && !modules.Exists(DefinesStart))
        {
            throw new ToolchainException($"nothing starts the program: the command line has no crt1.o (-nostartfiles or -nostdlib){inputs.NoteOnOtherStartFile}");
        }

        Compile(inputs, request, modules, options, new ExecutableRequest(host: null, addressModel: null), output, logger);
    }

    private static void LinkLibrary(
        GnuLdArguments arguments, GnuLdInputs inputs, Sysroot sysroot, LinkRequest request, CompilerOptions options, LibraryOutput output, ILogger logger)
    {
        if (inputs is { HasCLibrary: true, HasStartFile: false })
        {
            throw new ToolchainException($"a library that uses the C library needs its start file, which -nostartfiles leaves out{inputs.NoteOnOtherStartFile}");
        }

        request.Exports.AddRange(LibraryExports.Of(arguments, inputs, logger));
        LibraryRequest.Complete(request, options, isStarted: inputs.HasStartFile);
        if (output.Types is { } types)
        {
            var description = types.Read(arguments.Clang, CcCommand.ClangOption.TrimEnd('='), sysroot.Directory, logger);
            LibraryRequest.GiveTypes(request, options, types, description, arguments.Untyped);
            output.Description = types.Headers.Count > 0 ? description : null;

            // Said only to whom asks: scripts that configure a build take a linker that says anything for one that failed
            if (types.ProblemOfNamespace(description, options.Namespace!) is { } problem)
            {
                logger.LogInformation("{Problem}", problem);
            }
        }

        // (the file of symbols beside a program of the same name is the program's)
        options.SymbolsFileName = Path.GetFileName(output.Symbols);
        if (options.DebugInformation == DebugInformation.Portable && output.IsBesideItsProgram)
        {
            options.DebugInformation = DebugInformation.Embedded;
        }

        CompileLine.Tell(request, options, LibraryRequest.OptionsOf(options, output.PathOfTypes), output.Assembly, logger);
        Compile(inputs, request, request.Load(logger), options, executable: null, output, logger);
    }

    private static void Compile(
        GnuLdInputs inputs, LinkRequest request, List<LoadedInput> modules, CompilerOptions options, ExecutableRequest? executable, LinkOutput output, ILogger logger)
    {
        output.MakeRoom(hasSymbols: options.DebugInformation == DebugInformation.Portable);
        try
        {
            CompileCommand.Compile(request, modules, options, executable, output.Assembly, logger);
        }
        catch (CompileException e) when (e.TypesError != TypesError.None && request.AdviceFor(e) is { } advice)
        {
            throw new ToolchainException($"{e.Message}\n  note: {advice}");
        }
        catch (Exception e) when (e is LinkException { IsOfUndefinedSymbols: true } or CompileException { UndefinedFunctions.Count: > 0, Problems.Count: 0 })
        {
            // (that an import is one of a type of the host's is nothing to a program of C)
            string message = e is CompileException { UndefinedFunctions: var functions } ? $"undefined symbols:\n  {string.Join("\n  ", functions)}" : e.Message;
            throw new ToolchainException(
                inputs.LacksCxxLibrary ? $"{message}\nnote: the sysroot has no standard library of C++, which eng/libcxx/build.sh adds" :
                !inputs.HasCLibrary ? $"{message}\nnote: the command line has no -lc (-nodefaultlibs or -nolibc)" :
                executable is null ? $"{message}\nnote: a library for .NET takes no symbols from the program that loads it: all that it uses has to be linked into it" :
                message);
        }
    }

    private static bool DefinesStart(LoadedInput input)
    {
        string start = ProgramTargets.StartOf(ProgramTarget.AArch64Linux);
        return input.Source.Index is { } index
            ? index.Members.Exists(member => member.Definitions.Contains(start))
            : input.Modules.Exists(module => module.Functions.Exists(function => function.Name == start && !function.IsDeclaration));
    }

    /// <summary>
    /// What builds read the kind and the version of a linker from: they look for "GNU" and "LLD". The version is that of the
    /// LLVM that reads the bitcode.
    /// </summary>
    private static string VersionLine()
    {
        string version = typeof(GnuLdCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        return $"Rilica {version.Split('+')[0]} (LLD {ModuleLoader.LlvmVersion} compatible) (compatible with GNU linkers)";
    }

    /// <remarks>The last line is what libtool looks for to know that a linker takes the options of one for ELF.</remarks>
    private const string Help =
        """
        Usage: rilica ld.lld [options] file...

        Links bitcode and AArch64 objects for aarch64-unknown-linux-musl into a .NET assembly, FILE.dll, and writes a script
        FILE that starts it. With -shared, it makes a class library: libNAME.so, and the same file as libNAME.dll. The command
        line is that of GNU ld, which clang writes.

          -o FILE                      The program or library (a.out)
          -shared                      Make a library, of which the functions that the inputs define and do not hide are public
          -r                           Make one object of the inputs, for a later link
          --version-script=FILE        The functions that are local by FILE are not public
          --sysroot=DIR                The sysroot of the C library
          -L DIR, -l NAME, -l :FILE    Search DIR for the archive libNAME.a, or for FILE
          --whole-archive, --no-whole-archive, --push-state, --pop-state
                                       Link every member of the archives between them
          -v, --version                Print the version
          --rilica-export=NAME, --rilica-export-file=FILE
                                       Of a library, make NAME, or each name in FILE, public and no other function
          --rilica-assembly-name=NAME  The name of a library's assembly, and of the .dll beside it
          --rilica-namespace=NAME      The namespace of the assembly's types
          --rilica-header=FILE         Give a library's public functions the types that they have in the header FILE, and write
                                       them to NAME.types.json beside the .dll
          --rilica-header-flag=FLAG    An option for the clang that reads the headers (-DNAME, -IDIR)
          --rilica-types=FILE          In place of headers, a type description (`rilica types`)
          --rilica-untyped=NAME        Leave the function NAME the types of the program, or the structure NAME without fields
          --rilica-clang=PATH          The clang that reads the headers
          --rilica-lto                 As --lto of `rilica compile`
          --rilica-debug[=KIND]        As --debug of `rilica compile`: embedded (default), portable or none

        The file rilica.json in the working directory or above it, or the one that RILICA_SETTINGS names, can say the same
        for single outputs.

        Options that only concern ELF files have no effect. An option that would make another program is an error.

        rilica ld.lld: supported targets: elf64-littleaarch64

        """;
}
