using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The files of a program: the assembly, what the runtime reads beside it, and under the name that was asked for a script that
/// starts it.
/// </summary>
/// <param name="requested">The path that the command line has after <c>-o</c>.</param>
/// <param name="ofCargo">What Cargo has the program for, or null.</param>
internal sealed class ProgramOutput(string requested, CargoProgram? ofCargo = null) : LinkOutput(requested)
{
    public override string Assembly => IsAssemblyRequested ? Requested : Requested + ".dll";

    public override string Name => ofCargo?.Name ?? Path.GetFileNameWithoutExtension(Assembly);

    protected override string RuntimeConfiguration => Path.ChangeExtension(Assembly, ".runtimeconfig.json");

    public override string Symbols => Path.ChangeExtension(Assembly, ".pdb");

    protected override IEnumerable<string> Files => [Requested, Assembly, RuntimeConfiguration, Symbols];

    public override void Check(IEnumerable<string> inputs, ILogger logger)
    {
        base.Check(inputs, logger);

        // Without its assembly the program does not start, and a library is also in the file that was asked for
        if (!IsAssemblyRequested && EarlierAt(Assembly) == Earlier.Library)
        {
            logger.LogInformation("{Assembly} was the copy of a library, and is the program's now. {Advice}", Assembly, LibraryOutput.AdviceForName);
        }
    }

    public override void Remove()
    {
        if (!IsAssemblyRequested)
        {
            File.Delete(Requested);
        }

        // (the other files are only known by the assembly to be of one of ours)
        if (File.Exists(Assembly))
        {
            if (KindOf(Assembly) != Earlier.Other)
            {
                File.Delete(RuntimeConfiguration);
                RemoveSymbolsOf(Assembly);
            }

            File.Delete(Assembly);
        }
    }

    public override void Finish(ILogger logger)
    {
        if (!IsAssemblyRequested)
        {
            Launcher.Write(Requested, Assembly, ofCargo);
        }
    }
}
