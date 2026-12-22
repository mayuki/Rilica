using Microsoft.Extensions.Logging;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Linker.Script;

namespace Rilica.Cli;

/// <summary>An input of a link: a file, and whether all of an archive is taken or only what is needed of it.</summary>
internal sealed record LinkInput(string Path, bool WholeArchive);

/// <summary>What a link is asked to do, as the command line says it.</summary>
internal sealed class LinkRequest
{
    public List<LinkInput> Inputs { get; } = [];
    public string? ScriptPath { get; set; }
    public List<string> Exports { get; } = [];
    public List<string> ExportsIfDefined { get; } = [];
    public bool ExportAll { get; set; }
    public long? Base { get; set; }
    public long? StackSize { get; set; }

    /// <summary>Links the inputs.</summary>
    public LinkedProgram Link(ILogger logger)
    {
        var options = new LinkOptions { ExportAllFunctions = ExportAll };
        if (ScriptPath is not null)
        {
            options.Script = ScriptParser.Parse(File.ReadAllText(ScriptPath), ScriptPath);
        }

        if (Base is { } @base)
        {
            options.DefaultBase = @base;
        }

        if (StackSize is { } stack)
        {
            options.DefaultStackSize = stack;
        }

        options.Exports.AddRange(Exports);
        options.ExportsIfDefined.AddRange(ExportsIfDefined);

        var loaded = InputFiles.Load([.. Inputs.Select(static i => i.Path)]);
        var linker = new Linker.Linker(options, logger);
        for (int i = 0; i < loaded.Count; i++)
        {
            var input = loaded[i];
            foreach (string skipped in input.Skipped)
            {
                logger.LogWarning("{File} is no LLVM IR and is left out of the link", skipped);
            }

            if (input.IsArchive && !Inputs[i].WholeArchive)
            {
                linker.AddArchive(input.Modules);
            }
            else
            {
                foreach (var module in input.Modules)
                {
                    linker.Add(module);
                }
            }
        }

        return linker.Link();
    }
}

internal static class CompileCommand
{
    public static int Run(LinkRequest request, CompilerOptions options, string output, ILogger logger)
    {
        try
        {
            var program = request.Link(logger);
            using var stream = new MemoryStream();
            Compiler.Compiler.Compile(program, options, stream, logger);
            File.WriteAllBytes(output, stream.ToArray());
            logger.LogInformation("Wrote {Output} ({Bytes} bytes)", output, stream.Length);
            return 0;
        }
        catch (Exception e) when (e is LinkException or CompileException or ScriptException or Llvm.ModuleLoadException or Wasm.WasmObjectException)
        {
            Console.Error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }
}
