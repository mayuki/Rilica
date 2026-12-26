using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>The standard streams of the process as a program of C has them, where those of .NET are not good enough.</summary>
internal static unsafe partial class StandardStreams
{
    public static Stream OpenInput()
    {
        if (OperatingSystem.IsWindows() && HandleOf(0) is var handle && IsConsole(handle))
        {
            return new ConsoleStream(characters => ReadConsole(handle, characters), null);
        }

        return Console.OpenStandardInput();
    }

    /// <param name="number">The descriptor: 1, or 2 for the standard error.</param>
    public static Stream OpenOutput(int number)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return new StandardOutputStream(number);
        }

        if (OperatingSystem.IsWindows())
        {
            const uint Pipe = 3;
            nint handle = HandleOf(number);
            if (IsConsole(handle))
            {
                return new ConsoleStream(null, characters => WriteConsole(handle, characters));
            }

            // (a file is never closed at the other end, and .NET's stream is as good for it, or for nothing at all)
            if (handle is not (0 or -1) && GetFileType(handle) == Pipe)
            {
                return new StandardOutputStream(handle);
            }
        }

        return number == 1 ? Console.OpenStandardOutput() : Console.OpenStandardError();
    }

    private static nint HandleOf(int number) => GetStdHandle(-10 - number);

    private static bool IsConsole(nint handle) => handle is not (0 or -1) && GetConsoleMode(handle, out _);

    private static int ReadConsole(nint handle, Span<char> characters)
    {
        const int OperationAborted = 995;
        fixed (char* start = characters)
        {
            while (true)
            {
                if (!ReadConsoleW(handle, start, characters.Length, out int count, 0))
                {
                    throw LastError();
                }

                // Ctrl+C ends a read with nothing, and not the input, where it does not end the process
                if (count != 0 || Marshal.GetLastPInvokeError() != OperationAborted)
                {
                    return count;
                }
            }
        }
    }

    private static int WriteConsole(nint handle, ReadOnlySpan<char> characters)
    {
        fixed (char* start = characters)
        {
            return WriteConsoleW(handle, start, characters.Length, out int count, 0) ? count : throw LastError();
        }
    }

    private static IOException LastError() => new(Marshal.GetLastPInvokeErrorMessage(), Marshal.GetHRForLastWin32Error());

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int kind);

    [LibraryImport("kernel32")]
    private static partial uint GetFileType(nint handle);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleW(nint handle, char* characters, int count, out int read, nint control);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteConsoleW(nint handle, char* characters, int count, out int written, nint reserved);
}
