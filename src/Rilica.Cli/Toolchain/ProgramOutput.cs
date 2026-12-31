using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The files of a program: the assembly, what the runtime reads beside it, and under the name that was asked for a script that
/// starts it.
/// </summary>
internal sealed class ProgramOutput(string requested) : LinkOutput(requested)
{
    public override string Assembly => IsAssemblyRequested ? Requested : Requested + ".dll";

    public override string Name => Path.GetFileNameWithoutExtension(Assembly);

    private string RuntimeConfiguration => Path.ChangeExtension(Assembly, ".runtimeconfig.json");

    private string Symbols => Path.ChangeExtension(Assembly, ".pdb");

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

        // (without the assembly, files of these names are not known to be of one)
        if (File.Exists(Assembly))
        {
            File.Delete(RuntimeConfiguration);
            File.Delete(Symbols);
            File.Delete(Assembly);
        }
    }

    public override void Finish(ILogger logger)
    {
        if (!IsAssemblyRequested)
        {
            Launcher.Write(Requested, Name);
        }
    }
}
