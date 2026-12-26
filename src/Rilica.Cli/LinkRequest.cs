using Microsoft.Extensions.Logging;
using Rilica.Linker;
using Rilica.Linker.Script;

namespace Rilica.Cli;

/// <summary>What a link is asked to do: its inputs, its script, what it makes known to the host.</summary>
internal sealed class LinkRequest
{
    public List<InputSource> Inputs { get; } = [];

    /// <summary>The text of the linker script and the name it is known by in messages, or null for the default layout.</summary>
    public string? Script { get; set; }

    public string ScriptName { get; set; } = "<script>";

    public List<string> Exports { get; } = [];
    public List<string> ExportsIfDefined { get; } = [];
    public bool ExportAll { get; set; }
    public long? Base { get; set; }
    public long? StackSize { get; set; }

    /// <summary>The program's memory is shared by several threads (wasm-ld's <c>--shared-memory</c>).</summary>
    public bool SharedMemory { get; set; }

    /// <summary>The most memory the program may be given, in bytes (wasm-ld's <c>--max-memory</c>).</summary>
    public long? MaxMemory { get; set; }

    /// <summary>What a pointer of the program is (<c>rilica compile</c> says it, and no link that a build kept).</summary>
    public AddressModel AddressModel { get; set; }

    /// <summary>
    /// The passes of a link-time optimization, or null for none: LLVM links the modules that are certainly of the
    /// program into one and runs the passes over it, before the link (<see cref="InputFiles.Load"/>).
    /// </summary>
    public string? LinkedPasses { get; set; }

    /// <summary>Reads the inputs and links them.</summary>
    public LinkedProgram Link(ILogger logger) => Link(Load(logger), logger);

    /// <summary>Reads the inputs.</summary>
    public List<LoadedInput> Load(ILogger logger)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var inputs = InputFiles.Load(Inputs, LinkedPasses);
        if (LinkedPasses is not null)
        {
            logger.LogInformation("Read the modules, those that are certainly of the program as one that LLVM linked and ran '{Passes}' over, in {Elapsed} ms", LinkedPasses, timer.ElapsedMilliseconds);
        }

        return inputs;
    }

    /// <summary>Links the inputs, which <see cref="Load"/> has read.</summary>
    public LinkedProgram Link(List<LoadedInput> inputs, ILogger logger)
    {
        var options = new LinkOptions { ExportAllFunctions = ExportAll, SharedMemory = SharedMemory, MaxMemory = MaxMemory, AddressModel = AddressModel };
        if (Script is not null)
        {
            options.Script = ScriptParser.Parse(Script, ScriptName);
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

        var linker = new Linker.Linker(options, logger);
        foreach (var input in inputs)
        {
            foreach (string skipped in input.Skipped)
            {
                logger.LogWarning("{File} is neither LLVM IR nor an object of assembly, and is left out of the link", skipped);
            }

            if (input.Source.IsArchive && !input.Source.WholeArchive)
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
