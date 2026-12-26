namespace Rilica.Runtime;

/// <summary>
/// What the hosts of programs take from the process that they are in, for a program that is this process
/// (<c>rilica compile --executable</c>).
/// </summary>
internal static class HostProcess
{
    /// <summary>The size of a program's stack: what Linux gives the first thread of a process.</summary>
    private const int StackSize = 8 << 20;

    /// <summary>
    /// The name that the process was started by, as a native program has it in <c>argv[0]</c>: a program that is several
    /// commands (busybox) finds by it which one is meant. Of an assembly that <c>dotnet</c> runs it is the assembly's.
    /// </summary>
    public static string ProgramName()
    {
        string name = StartedAs() ?? Environment.GetCommandLineArgs()[0];
        return Path.GetExtension(name).Equals(".dll", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(name) : name;
    }

    /// <summary>
    /// The first item of the command line as the operating system has it, or null where it does not tell or where it is
    /// <c>dotnet</c>. (What the runtime tells is, before .NET 11, the path of the assembly beside the executable, by
    /// whichever name that was started.)
    /// </summary>
    private static string? StartedAs()
    {
        if (!OperatingSystem.IsLinux() || Path.GetFileName(Environment.ProcessPath) == "dotnet")
        {
            return null;
        }

        try
        {
            string first = File.ReadAllText("/proc/self/cmdline").Split('\0', 2)[0];
            return first.Length == 0 ? null : first;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs a program and returns its exit code. It has a thread of its own, because the first thread's stack is as large
    /// as the system or whoever started the process says, and on Windows smaller than C programs are written for.
    /// </summary>
    public static int Run(Func<int> program)
    {
        int exitCode = 0;
        var thread = new Thread(() => exitCode = program(), StackSize);
        thread.Start();
        thread.Join();
        return exitCode;
    }
}
