using System.Collections;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// What a program is run with that an application runs inside of its own process (<see cref="HostedProgram"/>). What is not
/// said here is as with <see cref="System.Diagnostics.Process"/>: the program has the files of the process, and its network.
/// </summary>
public sealed class ProgramOptions
{
    /// <summary>The program's arguments, without its name.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The name that the program finds before its arguments (<c>argv[0]</c>), or null for its own (<see cref="HostedProgram.Name"/>).</summary>
    public string? ProgramName { get; init; }

    /// <summary>The program's environment variables: those of the process, which may be changed here for the program alone.</summary>
    public IDictionary<string, string> EnvironmentVariables => field ??= VariablesOfProcess();

    /// <summary>
    /// The directory that the program starts in, or null for the current one of the process. With <see cref="Mounts"/>, one that begins with a
    /// <c>/</c> is a path of the program's, and a program whose <c>/</c> is another one starts there.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// File systems for the program, by the paths that it finds them at (<c>/out</c>). They cover what else is there, and all other paths are the
    /// system's; one at <c>/</c> has the program find no files of the system's but <c>/dev/null</c> and the like. A directory for one
    /// need not be there.
    /// </summary>
    /// <remarks>
    /// The processes of the system that a program starts (<see cref="StartsProcesses"/>) have the system's files alone, and with a file
    /// system at <c>/</c> it starts none. Programs of <see cref="MemoryFileSystem.AddProgram"/> have the same files as the one that starts them.
    /// </remarks>
    public IDictionary<string, ProgramFileSystem> Mounts => field ??= new Dictionary<string, ProgramFileSystem>(StringComparer.Ordinal);

    /// <summary>
    /// What the program reads as its standard input: nothing, unless it is set. It is read by its asynchronous methods
    /// alone, and no further than the program reads, unless that waits for its input to come (<c>poll</c>). It is not closed.
    /// </summary>
    public Stream StandardInput { get; init; } = Stream.Null;

    /// <summary>
    /// What the program's standard output is written to, by its asynchronous methods alone, or null for the standard output of the
    /// process. It is not closed.
    /// </summary>
    public Stream? StandardOutput { get; init; }

    /// <summary>The same for its standard error. It may be the same stream as <see cref="StandardOutput"/>.</summary>
    public Stream? StandardError { get; init; }

    /// <summary>Whether the program may use the network of the operating system.</summary>
    public bool HasNetwork { get; init; } = true;

    /// <summary>
    /// A network inside of the application, in which the program listens and finds this machine (<c>localhost</c>), or null
    /// for the operating system's.
    /// </summary>
    public ProgramNetwork? Network { get; init; }

    /// <summary>The system's sockets, for a program with a <see cref="Network"/>, until a test sets others.</summary>
    internal SystemSockets? SystemSockets { get; init; } = SystemSockets.OfThisSystem;

    /// <summary>
    /// Whether the program may start others, each of which is a process of the system's. It starts those of
    /// <see cref="MemoryFileSystem.AddProgram"/> in any case.
    /// </summary>
    public bool StartsProcesses { get; init; }

    /// <summary>The signal that a program is asked to end by (<see cref="RunningProgram.StopAsync"/>).</summary>
    public ProgramSignal StopSignal
    {
        get;
        init => field = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, null);
    } = ProgramSignal.Terminate;

    /// <summary>For how long a program may go on after <see cref="StopSignal"/>, before it is ended.</summary>
    public TimeSpan StopTimeout
    {
        get;
        init
        {
            if (value != Timeout.InfiniteTimeSpan)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            }

            field = value;
        }
    } = TimeSpan.FromSeconds(10);

    /// <summary>For how long a program may go on that is ended whether it will or not: until its next system call.</summary>
    internal TimeSpan KillTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>What is told of the system calls that are not here, once for each: a line of the process's standard error, unless it is set.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// The environment variables of the process, as programs for Linux look for them: on Windows the directory of the user,
    /// where they have their settings, is <c>USERPROFILE</c>, and the user's name <c>USERNAME</c>. <c>HOME</c>, <c>USER</c> and
    /// <c>LOGNAME</c> are there only if somebody has set them.
    /// </summary>
    internal static Dictionary<string, string> VariablesOfProcess()
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            variables[(string)variable.Key] = (string?)variable.Value ?? "";
        }

        if (OperatingSystem.IsWindows())
        {
            Supply("HOME", "USERPROFILE");
            Supply("USER", "USERNAME");
            Supply("LOGNAME", "USERNAME");
        }

        return variables;

        void Supply(string name, string nameOnWindows)
        {
            // (to Windows "Home" is the same name, which somebody may have set it by)
            if ((Find(name) ?? Find(nameOnWindows)) is { } value)
            {
                variables.TryAdd(name, value);
            }
        }

        string? Find(string name) => variables.FirstOrDefault(variable => variable.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }
}

/// <summary>What an application sends a program that it runs inside of its own process. The values are the numbers that Linux has.</summary>
public enum ProgramSignal
{
    /// <summary><c>SIGHUP</c>: many servers read their settings again.</summary>
    Hangup = 1,

    /// <summary><c>SIGINT</c>, as by Ctrl+C.</summary>
    Interrupt = 2,

    /// <summary><c>SIGQUIT</c>: some servers end once they have answered what they were asked.</summary>
    Quit = 3,

    /// <summary><c>SIGKILL</c>: the program ends at its next system call, and has no say in it.</summary>
    Kill = 9,

    /// <summary><c>SIGUSR1</c>, whose meaning is the program's.</summary>
    User1 = 10,

    /// <summary><c>SIGUSR2</c>, whose meaning is the program's.</summary>
    User2 = 12,

    /// <summary><c>SIGTERM</c>: the program is to end.</summary>
    Terminate = 15,

    /// <summary><c>SIGWINCH</c>: the size of the terminal is another one.</summary>
    WindowChange = 28,
}
