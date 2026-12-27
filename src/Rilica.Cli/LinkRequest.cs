using Microsoft.Extensions.Logging;
using Rilica.AArch64;
using Rilica.Linker;
using Rilica.Linker.Script;
using Rilica.Llvm;

namespace Rilica.Cli;

/// <summary>What is done with objects of AArch64's machine code.</summary>
internal enum MachineCodeMode
{
    /// <summary>They are left out of the link, and what they define is missing to the program.</summary>
    Skip,

    /// <summary>They are linked like any other object, and the functions of them that the program calls are translated.</summary>
    Lift,
}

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

    public MachineCodeMode MachineCode { get; set; }

    /// <summary>What machine code is that is not translated yet, where the program has some.</summary>
    public MissingMachineCode MissingMachineCode { get; set; }

    /// <summary>
    /// The passes of a link-time optimization, or null for none: LLVM links the modules that are certainly of the
    /// program into one and runs the passes over it, before the link (<see cref="InputFiles.Load"/>).
    /// </summary>
    public string? LinkedPasses { get; set; }

    /// <summary>Reads a value of <c>--machine-code</c>.</summary>
    public static bool TryParse(string value, out MachineCodeMode mode)
    {
        mode = value == "lift" ? MachineCodeMode.Lift : MachineCodeMode.Skip;
        return value is "lift" or "skip";
    }

    /// <summary>Reads a value of <c>--machine-code-missing</c>.</summary>
    public static bool TryParse(string value, out MissingMachineCode missing)
    {
        missing = value == "trap" ? MissingMachineCode.Trap : MissingMachineCode.Error;
        return value is "trap" or "error";
    }

    /// <summary>Reads the inputs and links them.</summary>
    public LinkedProgram Link(ILogger logger) => Link(Load(logger), logger);

    /// <summary>Reads the inputs.</summary>
    public List<LoadedInput> Load(ILogger logger)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var assembly = new AssemblyOptions(Compiler.Compiler.IsCompiled, HasModuleLevel: MachineCode == MachineCodeMode.Lift);
        var inputs = InputFiles.Load(Inputs, LinkedPasses, MachineCode, assembly);
        if (LinkedPasses is not null)
        {
            logger.LogInformation("Read the modules, those that are certainly of the program as one that LLVM linked and ran '{Passes}' over, in {Elapsed} ms", LinkedPasses, timer.ElapsedMilliseconds);
        }

        return inputs;
    }

    /// <summary>Links the inputs, which <see cref="Load"/> has read.</summary>
    public LinkedProgram Link(List<LoadedInput> inputs, ILogger logger)
    {
        var options = new LinkOptions
        {
            ExportAllFunctions = ExportAll,
            SharedMemory = SharedMemory,
            MaxMemory = MaxMemory,
            AddressModel = AddressModel,
            MachineCode = new MachineCodeBinder(MissingMachineCode),
        };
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
            foreach (var member in input.LeftOut)
            {
                logger.LogWarning("{File} is {What}, and is left out of the link", member.Name, member.What);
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
