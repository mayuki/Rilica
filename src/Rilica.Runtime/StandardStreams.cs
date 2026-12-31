using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>The standard streams of the process as a program of C has them, where those of .NET are not good enough.</summary>
internal static unsafe partial class StandardStreams
{
    private const uint Disk = 1, Pipe = 3;

    /// <summary>The standard input: a <see cref="WatchedInputStream"/> where it is a console or a pipe of Windows.</summary>
    public static Stream OpenInput()
    {
        if (OperatingSystem.IsWindows())
        {
            nint handle = HandleOf(0);
            if (IsConsole(handle))
            {
                var console = new ConsoleStream(characters => ReadConsole(handle, characters), null);
                return new WatchedInputStream(console, () => LookAtConsole(handle, console));
            }

            // (a file never waits, nor does what is nothing at all)
            if (handle is not (0 or -1) && GetFileType(handle) == Pipe)
            {
                return new WatchedInputStream(Console.OpenStandardInput(), () => LookAtPipe(handle));
            }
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
            nint handle = HandleOf(number);
            if (IsConsole(handle))
            {
                return OpenConsoleOutput(handle);
            }

            // (a file is never closed at the other end, and .NET's stream is as good for it, or for nothing at all)
            if (handle is not (0 or -1) && GetFileType(handle) == Pipe)
            {
                return new StandardOutputStream(handle);
            }
        }

        return number == 1 ? Console.OpenStandardOutput() : Console.OpenStandardError();
    }

    /// <summary>What a program writes to a console, which understands escape sequences where the program is all of the process.</summary>
    public static ConsoleStream OpenConsoleOutput(nint handle) => OpenConsoleOutput(handle, HostProcess.IsTheProgram ? ProgramConsoles.Escapes : null);

    /// <param name="escapes">What has the console understand escape sequences, or null to leave it as it is.</param>
    internal static ConsoleStream OpenConsoleOutput(nint handle, ConsoleEscapes? escapes) => new(null, characters =>
    {
        escapes?.Prepare(handle, characters);
        return WriteConsole(handle, characters);
    });

    internal static ConsoleEscapes MakeEscapes() => new(
        static console => GetConsoleMode(console, out uint mode) ? mode : null,
        static (console, mode) => SetConsoleMode(console, mode));

    /// <summary>
    /// Has the consoles be put back when a program ends that is all of its process. This is said before the program runs: a later word
    /// would come before what the program itself does about Ctrl+C.
    /// </summary>
    public static void WatchEnd() => _ = ProgramConsoles.Escapes;

    /// <summary>Has something else be put back at that end.</summary>
    public static void PutBackAtEnd(Action putBack) => ProgramConsoles.PutBack += putBack;

    /// <summary>The consoles of a program that is all of its process, which are put back whichever way that ends but by force.</summary>
    private static class ProgramConsoles
    {
        public static readonly ConsoleEscapes Escapes = Begin();

        /// <summary>What is done at the end besides.</summary>
        public static event Action? PutBack;

        private static ConsoleEscapes Begin()
        {
            var escapes = MakeEscapes();
            PutBack += escapes.PutBack;
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => PutBack?.Invoke();
            AppDomain.CurrentDomain.UnhandledException += static (_, _) => PutBack?.Invoke();

            // Ctrl+C ends a process without a word to .NET. The handler that was registered last is called first, and the
            // next one only where that did nothing. This one is there before the program runs: when it is called, no other
            // has kept the process from its end.
            SetConsoleCtrlHandler(&EndByControl, true);
            return escapes;
        }

        /// <returns>Zero: the system's own handler is next, which ends the process.</returns>
        [UnmanagedCallersOnly]
        private static int EndByControl(uint kind)
        {
            PutBack?.Invoke();
            return 0;
        }
    }

    /// <summary>What the system has a standard stream by, or null where it says at once that it is no file.</summary>
    public static nint? FileHandleOf(int number) =>
        !OperatingSystem.IsWindows() ? number
        : HandleOf(number) is not (0 or -1) and var handle && GetFileType(handle) == Disk ? handle : null;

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

    /// <remarks>Where the console does not answer, a read tells why.</remarks>
    private static InputState LookAtConsole(nint handle, ConsoleStream console)
    {
        const uint LineInput = 2;
        bool givesLines = !GetConsoleMode(handle, out uint mode) || (mode & LineInput) != 0;

        // (the rest of a line that was longer than what was asked for is not among the events any more)
        if (console.HasTyped || (givesLines && console.IsInLine) || !GetNumberOfConsoleInputEvents(handle, out int count))
        {
            return InputState.Something;
        }

        // (asked for one even where there is none: Wine starts to read its terminal when it is first looked at)
        var events = new ConsoleInput.Event[Math.Max(count, 1)];
        fixed (ConsoleInput.Event* start = events)
        {
            return !PeekConsoleInputW(handle, start, events.Length, out count) || ConsoleInput.IsEnough(events.AsSpan(0, count), givesLines)
                ? InputState.Something
                : InputState.Nothing;
        }
    }

    /// <remarks>What is no pipe, and is only called one (a socket), counts as if it had something: Windows cannot say.</remarks>
    private static InputState LookAtPipe(nint handle)
    {
        const int BrokenPipe = 109;
        return PeekNamedPipe(handle, null, 0, null, out int count, null) ? count > 0 ? InputState.Something : InputState.Nothing
            : Marshal.GetLastPInvokeError() == BrokenPipe ? InputState.End : InputState.Something;
    }

    private static int WriteConsole(nint handle, ReadOnlySpan<char> characters)
    {
        fixed (char* start = characters)
        {
            return WriteConsoleW(handle, start, characters.Length, out int count, 0) ? count : throw LastError();
        }
    }

    internal static IOException LastError()
    {
        // (to ask for the message takes the last error away)
        int error = Marshal.GetHRForLastWin32Error();
        return new(Marshal.GetPInvokeErrorMessage(error & 0xffff), error);
    }

    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int kind);

    [LibraryImport("kernel32")]
    private static partial uint GetFileType(nint handle);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint handle, uint mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNumberOfConsoleInputEvents(nint handle, out int count);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekConsoleInputW(nint handle, ConsoleInput.Event* events, int count, out int read);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekNamedPipe(nint handle, void* buffer, int size, int* read, out int available, int* left);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleW(nint handle, char* characters, int count, out int read, nint control);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteConsoleW(nint handle, char* characters, int count, out int written, nint reserved);
}
