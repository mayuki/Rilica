using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>What a console of Windows does for a terminal (<see cref="ConsoleTerminal"/>).</summary>
internal interface IConsole
{
    /// <summary>How the console takes keys (<c>ENABLE_LINE_INPUT</c> and others).</summary>
    uint InputMode { get; }

    /// <summary>How it takes what is written (<c>ENABLE_PROCESSED_OUTPUT</c> and others).</summary>
    uint OutputMode { get; }

    /// <summary>The place of the cursor, by the whole of what the console keeps, and how wide that is.</summary>
    (int Column, int Row, int Width) Cursor { get; }

    (ushort Rows, ushort Columns) WindowSize { get; }

    /// <returns>Whether the console knows such a mode.</returns>
    bool SetInputMode(uint mode);

    /// <inheritdoc cref="SetInputMode"/>
    bool SetOutputMode(uint mode);

    /// <summary>Takes what has been typed since, or a part of it: nothing where there is nothing.</summary>
    ReadOnlySpan<ConsoleInput.Event> TakeEvents();

    /// <summary>Reads a line, which the console shows and has corrected by its own keys, or a part of a longer one: nothing at its end.</summary>
    /// <param name="ends">Control characters, a bit for each, that end the line besides: they are the last of what is read.</param>
    /// <returns>How many characters, or null where Ctrl+C has ended the read, and the line is no more.</returns>
    int? ReadLine(Span<char> characters, uint ends);

    /// <summary>Shows a text.</summary>
    void Write(ReadOnlySpan<char> characters);

    /// <summary>Forgets what was typed.</summary>
    void DropInput();
}

/// <summary>The console that the process is in, whatever its standard streams are.</summary>
internal sealed unsafe partial class WindowsConsole : IConsole
{
    private readonly SafeFileHandle _input, _output;
    private readonly ConsoleInput.Event[] _events = new ConsoleInput.Event[128];

    private WindowsConsole(SafeFileHandle input, SafeFileHandle output) => (_input, _output) = (input, output);

    /// <summary>What is written to, for the life of the process.</summary>
    public nint Output => _output.DangerousGetHandle();

    /// <summary>Opens the console, or tells that the process has none by null.</summary>
    public static WindowsConsole? Open()
    {
        SafeFileHandle input = OpenPart("CONIN$"), output = OpenPart("CONOUT$");
        if (GetConsoleMode(input, out _) && GetConsoleMode(output, out _))
        {
            return new(input, output);
        }

        input.Dispose();
        output.Dispose();
        return null;

        static SafeFileHandle OpenPart(string name)
        {
            const uint ReadAndWrite = 0xc0000000, ForOthers = 3, Existing = 3;
            return CreateFileW(name, ReadAndWrite, ForOthers, 0, Existing, 0, 0);
        }
    }

    public uint InputMode => GetConsoleMode(_input, out uint mode) ? mode : 0;
    public uint OutputMode => GetConsoleMode(_output, out uint mode) ? mode : 0;

    public (int Column, int Row, int Width) Cursor =>
        GetConsoleScreenBufferInfo(_output, out var buffer) ? (buffer.CursorColumn, buffer.CursorRow, buffer.Width) : default;

    public (ushort Rows, ushort Columns) WindowSize => GetConsoleScreenBufferInfo(_output, out var buffer)
        ? ((ushort)(buffer.Bottom - buffer.Top + 1), (ushort)(buffer.Right - buffer.Left + 1)) : default;

    public bool SetInputMode(uint mode) => SetConsoleMode(_input, mode);

    public bool SetOutputMode(uint mode) => SetConsoleMode(_output, mode);

    public ReadOnlySpan<ConsoleInput.Event> TakeEvents()
    {
        // (where another program in the same console takes what there is in between, this one waits for the next key)
        fixed (ConsoleInput.Event* start = _events)
        {
            return GetNumberOfConsoleInputEvents(_input, out int count) && count > 0 && ReadConsoleInputW(_input, start, Math.Min(count, _events.Length), out count)
                ? _events.AsSpan(0, count) : default;
        }
    }

    public int? ReadLine(Span<char> characters, uint ends)
    {
        const int OperationAborted = 995;
        var control = new ReadControl { Size = sizeof(ReadControl), Ends = ends };
        fixed (char* start = characters)
        {
            if (!ReadConsoleW(_input, start, characters.Length, out int count, &control))
            {
                throw StandardStreams.LastError();
            }

            // (it tells of Ctrl+C by nothing but this)
            return count == 0 && Marshal.GetLastPInvokeError() == OperationAborted ? null : count;
        }
    }

    public void Write(ReadOnlySpan<char> characters)
    {
        fixed (char* start = characters)
        {
            for (int done = 0; done < characters.Length && WriteConsoleW(_output, start + done, characters.Length - done, out int count, 0) && count > 0;)
            {
                done += count;
            }
        }
    }

    public void DropInput() => FlushConsoleInputBuffer(_input);

    /// <summary><c>CONSOLE_READCONSOLE_CONTROL</c>.</summary>
    private struct ReadControl
    {
        public int Size, AlreadyThere;
        public uint Ends, State;
    }

    /// <summary><c>CONSOLE_SCREEN_BUFFER_INFO</c>.</summary>
    private struct ScreenBuffer
    {
        public short Width, Height, CursorColumn, CursorRow;
        public ushort Attributes;
        public short Left, Top, Right, Bottom, LargestWidth, LargestHeight;
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(SafeFileHandle handle, out uint mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(SafeFileHandle handle, uint mode);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleScreenBufferInfo(SafeFileHandle handle, out ScreenBuffer buffer);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNumberOfConsoleInputEvents(SafeFileHandle handle, out int count);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleInputW(SafeFileHandle handle, ConsoleInput.Event* events, int count, out int read);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushConsoleInputBuffer(SafeFileHandle handle);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleW(SafeFileHandle handle, char* characters, int count, out int read, ReadControl* control);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteConsoleW(SafeFileHandle handle, char* characters, int count, out int written, nint reserved);
}
