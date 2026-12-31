using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// Writes messages as the tools of a compiler do, a line for each after the name of the command. They are written at
/// once: other processes write to the same place, and a build reads what a command has written once it has ended.
/// </summary>
/// <param name="command">The name that the lines begin with.</param>
/// <param name="writer">Where they go to: not standard output, which is for what a command is asked for.</param>
/// <param name="isVerbose">Whether what is done is told too, and not warnings and errors alone.</param>
/// <param name="file">
/// The file that has what is no error instead, or null. Scripts that configure a build take a compiler that says anything
/// for one that failed.
/// </param>
internal sealed class MessageLogger(string command, TextWriter writer, bool isVerbose, string? file = null) : ILogger
{
    /// <summary>The variable that asks commands which a build runs, and whose options it writes, to say what they do.</summary>
    private const string VerboseVariable = "RILICA_VERBOSE";

    /// <summary>The variable that names the file that they say it in.</summary>
    private const string FileVariable = "RILICA_LOG";

    /// <summary>Whether the environment asks for it.</summary>
    public static bool IsVerboseByEnvironment => Environment.GetEnvironmentVariable(VerboseVariable) is { Length: > 0 };

    /// <summary>Makes one for a command that a build runs, which the environment alone tells what to say and where.</summary>
    public static MessageLogger ForBuild(string command, TextWriter writer)
    {
        string? file = Environment.GetEnvironmentVariable(FileVariable) is { Length: > 0 } path ? path : null;
        return new MessageLogger(command, writer, IsVerboseByEnvironment || file is not null, file);
    }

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
        Write($"{command}: {kind}{formatter(state, exception)}", isError: logLevel >= LogLevel.Error);
    }

    /// <summary>Says something that is no warning, and is said also to whom has not asked for what is done.</summary>
    public void Note(string message) => Write($"{command}: note: {message}", isError: false);

    private void Write(string line, bool isError)
    {
        // (an error is in the file too, after what led to it)
        if (file is null || !TryAppend(file, line) || isError)
        {
            writer.WriteLine(line);
        }
    }

    /// <summary>Adds a line to a file that other processes of the build write to.</summary>
    private static bool TryAppend(string file, string line)
    {
        const int tries = 200;
        for (int i = 0; i < tries; i++)
        {
            try
            {
                // Who has the file open has it alone, and so writes at its end. (.NET looks for the end when it opens a file)
                using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.None);
                stream.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
                return true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                Thread.Sleep(5);
            }
        }

        return false;
    }
}
