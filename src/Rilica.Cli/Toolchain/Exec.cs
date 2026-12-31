using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rilica.Cli.Toolchain;

/// <summary>Has another program take the place of this process.</summary>
/// <remarks>
/// A command that a build runs is one process for that reason. A parent that waited for its child would end before it by a
/// signal that is for both, and be all that ends by one that is for a process: a build that was stopped would leave compilers
/// that go on.
/// </remarks>
internal static partial class Exec
{
    /// <summary>The exit codes of a shell for a program that is not there, and for one that cannot be run.</summary>
    private const int ExitCodeOfNoProgram = 127, ExitCodeOfNoRun = 126;

    /// <summary>Whether the system has what this needs.</summary>
    public static bool IsSupported => OperatingSystem.IsLinux();

    /// <summary>
    /// Starts a program in the place of this one. The environment is the one that this process was started with, but for what
    /// is given here.
    /// </summary>
    /// <param name="file">The program as a shell takes it: its path, or a name that is looked for. It is told that name.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="environment">Variables that it has with another value, or, where that is null, has not.</param>
    /// <param name="error">Receives why it could not be started.</param>
    /// <returns>The exit code for a program that could not be started. There is no return otherwise.</returns>
    public static int Replace(string file, IReadOnlyList<string> arguments, IEnumerable<(string Name, string? Value)> environment, out string error)
    {
        // What .NET knows as the environment is a copy of this one, which may have what is no text to .NET
        foreach (var (name, value) in environment)
        {
            _ = value is null ? unsetenv(name) : setenv(name, value, overwrite: 1);
        }

        // Handlers end with the program, but what is ignored stays ignored, as the runtime has SIGPIPE: a compiler whose
        // output is read by `head` would not end by it and say that it cannot write
        const int sigpipe = 13, setMask = 2;
        _ = signal(sigpipe, 0);
        _ = sigprocmask(setMask, new byte[128], 0);

        nint[] words = [Marshal.StringToCoTaskMemUTF8(file), .. arguments.Select(Marshal.StringToCoTaskMemUTF8), 0];
        _ = execvp(file, words);
        const int noEntry = 2;
        int problem = Marshal.GetLastPInvokeError();
        error = $"cannot run {file}: {Marshal.GetPInvokeErrorMessage(problem)}";
        return problem == noEntry ? ExitCodeOfNoProgram : ExitCodeOfNoRun;
    }

    /// <summary>
    /// Makes a file with a content that is there for this process alone and for the program that takes its place, with nothing
    /// that somebody would have to remove.
    /// </summary>
    /// <returns>A path that names it, or null if the system has no such files.</returns>
    public static string? MakeFile(string name, ReadOnlySpan<byte> content)
    {
        if (!Directory.Exists("/dev/fd"))
        {
            return null;
        }

        int descriptor = memfd_create(name, flags: 0); // (it is not closed when the program is replaced)
        if (descriptor < 0)
        {
            return null;
        }

        using var stream = new FileStream(new SafeFileHandle(descriptor, ownsHandle: false), FileAccess.Write);
        stream.Write(content);
        return $"/dev/fd/{descriptor}";
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int execvp(string file, nint[] arguments);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int setenv(string name, string value, int overwrite);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int unsetenv(string name);

    [LibraryImport("libc")]
    private static partial nint signal(int number, nint handler);

    [LibraryImport("libc")]
    private static partial int sigprocmask(int how, byte[] set, nint old);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int memfd_create(string name, uint flags);
}
