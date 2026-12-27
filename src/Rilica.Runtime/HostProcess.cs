using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Rilica.Runtime;

/// <summary>
/// What the hosts of programs take from the process that they are in, for a program that is this process
/// (<c>rilica compile --executable</c>).
/// </summary>
/// <remarks>
/// This runs once, when a program starts, and the JIT compiles it then. So what a program seldom needs is in methods of its
/// own, and <see cref="HasBytes"/> is a loop: to compile .NET's search for a range of characters takes 1.5 ms.
/// </remarks>
internal static unsafe partial class HostProcess
{
    /// <summary>
    /// The size of the stack of the thread that runs a program. Linux gives the first thread of a process 8 MiB, but .NET's
    /// frames are larger than a C compiler's, and a program with a memory of its own has its variables there besides. So a
    /// program that recurses as deep as it may natively would end here. What is not used of it takes addresses and no memory.
    /// </summary>
    private const int StackSize = 256 << 20;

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
        if (!TellsCommandLine || Path.GetFileName(Environment.ProcessPath) == "dotnet")
        {
            return null;
        }

        try
        {
            string first = TextOf(CommandLine()[0]);
            return first.Length == 0 ? null : first;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The arguments of the process with every byte that they have. .NET has a character for what is not UTF-8 that does not
    /// say what it was, and on Linux and macOS an argument may be any bytes. Such a byte is a character from U+DC80 on
    /// here, which no text has, and <see cref="BytesOf"/> makes it the byte again.
    /// </summary>
    /// <param name="arguments">Those that .NET gave, which are the last of the command line.</param>
    public static string[] ArgumentsOf(string[] arguments)
    {
        if (TellsCommandLine)
        {
            foreach (string argument in arguments)
            {
                if (argument.Contains('\uFFFD'))
                {
                    return LastOfCommandLine(arguments);
                }
            }
        }

        return arguments;
    }

    /// <summary>The arguments with the bytes of the command line, whose last items they are.</summary>
    private static string[] LastOfCommandLine(string[] arguments)
    {
        try
        {
            byte[][] line = CommandLine();
            return arguments.Length > line.Length ? arguments
                : [.. arguments.Zip(line[^arguments.Length..], static (argument, bytes) => IsMadeOf(argument, bytes) ? TextOf(bytes) : argument)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return arguments;
        }
    }

    /// <summary>
    /// Whether an argument with characters that stand for no text is what .NET made of these bytes. (How many of them
    /// stand for the same bytes is not the same with the runtime, which made the argument, and with its library. An
    /// argument may be another where a host of one's own gives the program others than the process has.)
    /// </summary>
    private static bool IsMadeOf(string argument, byte[] bytes) =>
        argument.Contains('\uFFFD') && argument.Replace("\uFFFD", "") == Encoding.UTF8.GetString(bytes).Replace("\uFFFD", "");

    /// <summary>Whether the operating system has the command line as bytes. (Windows has it as one text.)</summary>
    private static bool TellsCommandLine => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <summary>The items of the command line as the operating system has it.</summary>
    private static byte[][] CommandLine()
    {
        if (OperatingSystem.IsMacOS())
        {
            byte** arguments = *NSGetArgv();
            byte[][] all = [.. Enumerable.Range(0, *NSGetArgc()).Select(i => MemoryMarshal.CreateReadOnlySpanFromNullTerminated(arguments[i]).ToArray())];
            return all.Length == 0 ? [[]] : all;
        }

        byte[] line = File.ReadAllBytes("/proc/self/cmdline");
        var items = new List<byte[]>();
        for (int start = 0; start < line.Length;)
        {
            int length = line.AsSpan(start) is var rest && rest.IndexOf((byte)0) is >= 0 and var end ? end : rest.Length;
            items.Add(rest[..length].ToArray());
            start += length + 1;
        }

        return items.Count == 0 ? [[]] : [.. items];
    }

    private static string TextOf(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes);
        return text.Contains('\uFFFD') ? MixedTextOf(bytes) : text;
    }

    private static string MixedTextOf(byte[] bytes)
    {
        var text = new StringBuilder(bytes.Length);
        for (var rest = (ReadOnlySpan<byte>)bytes; !rest.IsEmpty;)
        {
            if (Rune.DecodeFromUtf8(rest, out var rune, out int length) == OperationStatus.Done)
            {
                text.Append(rune.ToString());
            }
            else
            {
                foreach (byte b in rest[..length])
                {
                    text.Append((char)(0xdc00 + b));
                }
            }

            rest = rest[length..];
        }

        return text.ToString();
    }

    /// <summary>Whether <see cref="ArgumentsOf"/> found a byte in it that is no text.</summary>
    private static bool HasBytes(string text)
    {
        foreach (char c in text)
        {
            if (c is >= '\udc80' and <= '\udcff')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A text as C has it: UTF-8 and a zero, with the bytes that <see cref="ArgumentsOf"/> found to be none.</summary>
    public static byte[] BytesOf(string text) => HasBytes(text) ? MixedBytesOf(text) : Encoding.UTF8.GetBytes(text + '\0');

    private static byte[] MixedBytesOf(string text)
    {
        var bytes = new List<byte>(text.Length + 1);
        Span<byte> encoded = stackalloc byte[4];
        for (var rest = text.AsSpan(); !rest.IsEmpty;)
        {
            var status = Rune.DecodeFromUtf16(rest, out var rune, out int length);
            if (status != OperationStatus.Done && rest[0] is >= '\udc80' and <= '\udcff')
            {
                bytes.Add((byte)(rest[0] - 0xdc00));
            }
            else
            {
                bytes.AddRange(encoded[..rune.EncodeToUtf8(encoded)]);
            }

            rest = rest[length..];
        }

        return [.. bytes, 0];
    }

    /// <summary>
    /// Runs a program and returns its exit code. It has a thread of its own, because the first thread's stack is as large
    /// as the system or whoever started the process says, and on Windows smaller than C programs are written for.
    /// </summary>
    /// <remarks>
    /// That thread is there until the process ends, also once the program is over: natively all threads are stopped at once,
    /// and one that still computes until then may read what another has on its stack.
    /// </remarks>
    public static int Run(Func<int> program)
    {
        IsTheProgram = true;
        (s_exitCode, s_error) = (null, null);
        FindClosedStreams();
        var thread = new Thread(() =>
        {
            End(program());
            Stay();
        }, StackSize) { IsBackground = true };
        thread.Start();
        lock (s_end)
        {
            while (s_exitCode is null)
            {
                Monitor.Wait(s_end);
            }

            s_error?.Throw();
            return s_exitCode.Value;
        }
    }

    /// <summary>Has <see cref="Run"/> return, whichever thread says so: the first one that does says with what.</summary>
    /// <param name="error">What went wrong as the program was ended, which <see cref="Run"/> throws then.</param>
    public static void End(int exitCode, Exception? error = null)
    {
        lock (s_end)
        {
            if (s_exitCode is null)
            {
                (s_exitCode, s_error) = (exitCode, error is null ? null : ExceptionDispatchInfo.Capture(error));
                Monitor.PulseAll(s_end);
            }
        }
    }

    /// <summary>Keeps a thread of a program that is over where it is, with its stack, until the process ends.</summary>
    [DoesNotReturn]
    public static void Stay()
    {
        while (true)
        {
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static readonly object s_end = new();
    private static int? s_exitCode;
    private static ExceptionDispatchInfo? s_error;

    /// <summary>Whether the process is a program that <see cref="Run"/> runs, and not one that has a program of C in it.</summary>
    public static bool IsTheProgram { get; private set; }

    /// <summary>
    /// The standard streams that whoever started the process closed (<c>>&amp;-</c>), a bit for each. .NET would read and
    /// write whatever has the number now, which may be a file of its own.
    /// </summary>
    public static int ClosedStreams { get; private set; }

    private static void FindClosedStreams()
    {
        const int GetDescriptorFlags = 1, CloseOnExec = 1, ReadWrite = 2;
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        for (int stream = 0; stream <= 2; stream++)
        {
            // (no descriptor that a process is started with has the flag: the runtime opened such a one itself, before this
            // runs, and got the free number)
            int flags = fcntl(stream, GetDescriptorFlags);
            if (flags == -1 || (flags & CloseOnExec) != 0)
            {
                ClosedStreams |= 1 << stream;
            }

            // The next file that .NET opens would have the number, and get what the runtime itself writes to the standard error
            if (flags == -1)
            {
                _ = open("/dev/null", ReadWrite);
            }
        }
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc")]
    private static partial int fcntl(int descriptor, int command);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags);
#pragma warning restore IDE1006

    // (crt_externs.h: where `main` has its arguments from)
    [LibraryImport("libc", EntryPoint = "_NSGetArgc")]
    private static partial int* NSGetArgc();

    [LibraryImport("libc", EntryPoint = "_NSGetArgv")]
    private static partial byte*** NSGetArgv();
}
