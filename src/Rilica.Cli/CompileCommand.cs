using Microsoft.Extensions.Logging;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Linker.Script;

namespace Rilica.Cli;

internal static class CompileCommand
{
    /// <summary>What there is to say of a value that <see cref="TryParseDebug"/> does not take.</summary>
    public const string DebugValues = "--debug takes portable, embedded or none";

    /// <summary>Reads a value of <c>--debug</c>, or that there is none.</summary>
    public static bool TryParseDebug(string? value, out DebugInformation debug)
    {
        debug = value switch
        {
            "portable" => DebugInformation.Portable,
            "embedded" => DebugInformation.Embedded,
            _ => DebugInformation.None,
        };
        return value is null or "none" or "portable" or "embedded";
    }

    /// <summary>Links and compiles, and tells the user what is wrong if it cannot be done.</summary>
    /// <param name="executable">What makes the program one that starts by itself, or null.</param>
    /// <param name="hosted">What makes the program one that an application runs, or null.</param>
    public static int Run(LinkRequest request, CompilerOptions options, ExecutableRequest? executable, string output, ILogger logger, HostedRequest? hosted = null)
    {
        try
        {
            // (said before the work, which takes a while)
            if (Path.GetDirectoryName(output) is { Length: > 0 } directory && !Directory.Exists(directory))
            {
                throw new DirectoryNotFoundException($"cannot write {output}: there is no directory {directory}");
            }

            Compile(request, request.Load(logger), options, executable, output, logger, hosted);
            return 0;
        }
        catch (Exception e) when (e is LinkException or CompileException or ScriptException or Llvm.ModuleLoadException or Wasm.WasmObjectException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"rilica: error: {e.Message}");
            if (request.AdviceFor(e) is { } advice)
            {
                Console.Error.WriteLine($"rilica: note: {advice}");
            }

            return 1;
        }
    }

    /// <summary>Links the inputs, which <see cref="LinkRequest.Load"/> has read, compiles the program and writes the assembly.</summary>
    /// <inheritdoc cref="Run"/>
    public static void Compile(
        LinkRequest request, List<LoadedInput> inputs, CompilerOptions options, ExecutableRequest? executable, string output, ILogger logger, HostedRequest? hosted = null)
    {
        // (first what the two do not have in common: for which run of the program a function of the host is called)
        hosted?.Complete(InputFiles.TargetOf(inputs), request, options);
        executable?.Complete(InputFiles.TargetOf(inputs), request, options);
        hosted?.Check(options, output);
        var program = request.Link(inputs, logger);
        using var stream = new MemoryStream();

        // A Portable PDB of its own is beside the assembly, under the name by which the assembly names it
        using var symbols = options.DebugInformation == DebugInformation.Portable ? new MemoryStream() : null;
        options.SymbolsFileName ??= Path.GetFileName(Path.ChangeExtension(output, ".pdb"));
        string symbolsPath = Path.Combine(Path.GetDirectoryName(output) ?? "", options.SymbolsFileName);
        Compiler.Compiler.Compile(program, options, stream, symbols, logger);
        File.WriteAllBytes(output, stream.ToArray());
        logger.LogInformation("Wrote {Output} ({Bytes} bytes)", output, stream.Length);
        if (symbols is not null)
        {
            File.WriteAllBytes(symbolsPath, symbols.ToArray());
            logger.LogInformation("Wrote {Output} ({Bytes} bytes)", symbolsPath, symbols.Length);
        }

        if (executable is not null)
        {
            logger.LogInformation("Wrote {Output}: `dotnet {Program}` runs the program", executable.WriteRuntimeConfiguration(output), output);
        }

        foreach (string copy in hosted?.CopyReferences(options, output) ?? [])
        {
            logger.LogInformation("Wrote {Output}, which {Program} needs", copy, output);
        }
    }
}
