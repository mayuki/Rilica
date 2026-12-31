namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica make</c>: make with the compiler of the toolchain, whatever the Makefile says that <c>CC</c> is. (A variable of
/// the command line wins over the Makefile's, and one of the environment does not.)
/// </summary>
internal static class MakeCommand
{
    public const string Name = "make";

    /// <summary>The variable that names the make to run.</summary>
    private const string Variable = "RILICA_MAKE";

    public static int Run(IReadOnlyList<string> commandLine) => BuildCommand.Run(Name, (_, logger) =>
    {
        var toolchain = EnvCommand.Find(logger);
        var variables = EnvCommand.VariablesOf(toolchain, hasShims: false, logger);
        string compiler = variables.Find(static variable => variable.Name == "CC").Value!;
        string make = Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } given ? given : "make";

        // (the user's own CC= comes later, and wins)
        return BuildCommand.Become(make, [$"CC={compiler}", .. commandLine], variables, logger);
    });
}
