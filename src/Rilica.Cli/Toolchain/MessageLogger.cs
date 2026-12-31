using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// Writes messages as the tools of a compiler do, a line for each after the name of the command. They are written at
/// once: other processes write to the same place, and a build reads what a command has written once it has ended.
/// </summary>
/// <param name="command">The name that the lines begin with.</param>
/// <param name="writer">Where they go to: not standard output, which is for what a command is asked for.</param>
/// <param name="isVerbose">Whether what is done is told too, and not warnings and errors alone.</param>
internal sealed class MessageLogger(string command, TextWriter writer, bool isVerbose) : ILogger
{
    /// <summary>The variable that asks commands which a build runs, and whose options it writes, to say what they do.</summary>
    private const string VerboseVariable = "RILICA_VERBOSE";

    /// <summary>Whether the environment asks for it.</summary>
    public static bool IsVerboseByEnvironment => Environment.GetEnvironmentVariable(VerboseVariable) is { Length: > 0 };

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= (isVerbose ? LogLevel.Information : LogLevel.Warning) && logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        string kind = logLevel switch
        {
            LogLevel.Warning => "warning: ",
            LogLevel.Error or LogLevel.Critical => "error: ",
            _ => "",
        };
        writer.WriteLine($"{command}: {kind}{formatter(state, exception)}");
    }
}
