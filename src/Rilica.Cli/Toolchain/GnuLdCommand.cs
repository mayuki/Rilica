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
        var logger = new MessageLogger($"rilica {Name}", error, MessageLogger.IsVerboseByEnvironment);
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
        if (arguments.IsShared)
        {
            throw new ToolchainException("-shared is not supported yet");
        }

        if (arguments.AssemblyName is not null)
        {
            throw new ToolchainException("--rilica-assembly-name is for -shared: the assembly of a program has the name of its file");
        }

        if (arguments.Inputs.Count == 0)
        {
            throw new ToolchainException("no input files");
        }

        if (arguments.WithoutEffect.Count > 0)
        {
            logger.LogInformation("These arguments have no effect on an assembly: {Arguments}", string.Join(' ', arguments.WithoutEffect));
        }

        using var output = new ProgramOutput(arguments.Output);
        output.Check(arguments.Inputs.Where(static input => !input.IsLibrary).Select(static input => input.Name));
        output.Remove();
        try
        {
            var inputs = GnuLdInputs.Read(arguments, Sysroot.Find(arguments.Sysroot, logger));
            var request = new LinkRequest { UseArchiveIndexes = true, LinkedPasses = arguments.LinkTimeOptimization ? ModuleLoader.DefaultPasses : null };
            request.Inputs.AddRange(inputs.Sources);
            var options = new CompilerOptions
            {
                AssemblyName = output.Name,
                Namespace = arguments.Namespace ?? AssemblyNames.NamespaceOf(output.Name),
                DebugInformation = arguments.Debug,
            };
            logger.LogInformation("This does the same as: {Command}", Shell.Line(CompileLine.Of(request, options, ["--executable"], output.Assembly)));
            Compile(inputs, request, options, output.Assembly, logger);
            output.WriteLauncher();
        }
        catch
        {
            output.Remove();
            throw;
        }
    }

    private static void Compile(GnuLdInputs inputs, LinkRequest request, CompilerOptions options, string output, ILogger logger)
    {
        var modules = request.Load(logger);

        // (a program may have a start of its own)
        if (!inputs.HasStartFile && !modules.Exists(DefinesStart))
        {
            throw new ToolchainException("nothing starts the program: the command line has no crt1.o (-nostartfiles or -nostdlib)");
        }

        try
        {
            CompileCommand.Compile(request, modules, options, new ExecutableRequest(host: null, addressModel: null), output, logger);
        }
        catch (Exception e) when (e is LinkException { IsOfUndefinedSymbols: true } or CompileException { UndefinedFunctions.Count: > 0, Problems.Count: 0 })
        {
            // (that an import is one of a type of the host's is nothing to a program of C)
            string message = e is CompileException { UndefinedFunctions: var functions } ? $"undefined symbols:\n  {string.Join("\n  ", functions)}" : e.Message;
            throw new ToolchainException(inputs.HasCLibrary ? message : $"{message}\nnote: the command line has no -lc (-nodefaultlibs or -nolibc)");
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
        FILE that starts it. The command line is that of GNU ld, which clang writes.

          -o FILE                      The program (a.out)
          --sysroot=DIR                The sysroot of the C library
          -L DIR, -l NAME, -l :FILE    Search DIR for the archive libNAME.a, or for FILE
          --whole-archive, --no-whole-archive, --push-state, --pop-state
                                       Link every member of the archives between them
          -v, --version                Print the version
          --rilica-namespace=NAME      The namespace of the assembly's types
          --rilica-lto                 As --lto of `rilica compile`
          --rilica-debug[=KIND]        As --debug of `rilica compile`: embedded (default), portable or none

        Options that only concern ELF files have no effect. An option that would make another program is an error.

        rilica ld.lld: supported targets: elf64-littleaarch64

        """;
}
