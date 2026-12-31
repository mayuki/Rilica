namespace Rilica.Cli.Toolchain;

/// <summary>
/// <c>rilica make</c>: make with the compilers of the toolchain, whatever the Makefile says that <c>CC</c> and <c>CXX</c> are,
/// and with its strip. (A variable of the command line wins over the Makefile's, and one of the environment does not.)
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
        var tools = variables.Where(static variable => variable.Name is "CC" or "CXX" or "STRIP").Select(static variable => $"{variable.Name}={variable.Value}");
        string make = Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } given ? given : "make";

        // (the user's own CC= comes later, and wins)
        return BuildCommand.Become(make, [.. tools, .. commandLine], variables, logger);
    });
}
