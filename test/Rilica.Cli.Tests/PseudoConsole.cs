using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Rilica.Cli.Tests;

/// <summary>
/// A console of Windows without a window, by which a test types what programs read there, and has what they show: the same console as
/// any other to these.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class PseudoConsole : IDisposable
{
    private readonly nint _console, _typing, _attributes;
    private readonly StringBuilder _shown = new();
    private readonly Thread _reader;

    public PseudoConsole(int columns = 80, int rows = 25)
    {
        Check(CreatePipe(out nint typed, out _typing, 0, 0));
        Check(CreatePipe(out nint shown, out nint showing, 0, 0));
        Marshal.ThrowExceptionForHR(CreatePseudoConsole(SizeOf(columns, rows), typed, showing, 0, out _console));
        CloseHandle(typed);
        CloseHandle(showing);

        // (the console waits for whoever shows what it writes)
        _reader = new Thread(() => Read(shown)) { IsBackground = true };
        _reader.Start();

        const nuint OfConsole = 0x20016;
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        _attributes = Marshal.AllocHGlobal((nint)size);
        Check(InitializeProcThreadAttributeList(_attributes, 1, 0, ref size));
        Check(UpdateProcThreadAttribute(_attributes, 0, OfConsole, _console, (nuint)sizeof(nint), 0, 0));
    }

    /// <summary>What was shown until now, with the sequences by which a terminal shows it.</summary>
    public string Shown
    {
        get
        {
            lock (_shown)
            {
                return _shown.ToString();
            }
        }
    }

    /// <summary>Runs a program there until it ends.</summary>
    /// <param name="command">Its command line.</param>
    /// <param name="typed">What is typed, each once a word was shown after what was typed before. Of a text such as "100x30" the window gets the size.</param>
    public int Run(string command, string directory, params ReadOnlySpan<(string Word, string Keys)> typed)
    {
        // (without handles of its own it would have those of this process, which are of no console)
        const int HasHandles = 0x100;
        const uint HasAttributes = 0x80000, StillThere = 258, Patience = 60000;
        int seen = Shown.Length;
        var start = new StartupInfo { Size = sizeof(StartupInfo), Attributes = _attributes };
        start.Window[7] = HasHandles;
        ProcessInformation process;
        fixed (char* line = command + '\0')
        {
            Check(CreateProcessW(0, line, 0, 0, false, HasAttributes, 0, directory, &start, &process));
        }

        try
        {
            foreach (var (word, keys) in typed)
            {
                int at;
                while ((at = Shown.IndexOf(word, seen, StringComparison.Ordinal)) < 0)
                {
                    if (WaitForSingleObject(process.Process, 10) != StillThere)
                    {
                        throw new InvalidOperationException($"The program ended before it showed '{word}': {Shown[seen..]}");
                    }
                }

                seen = at + word.Length;
                Type(keys);
            }

            if (WaitForSingleObject(process.Process, Patience) == StillThere)
            {
                TerminateProcess(process.Process, 99);
                throw new TimeoutException($"The program did not end: {Shown[seen..]}");
            }

            Check(GetExitCodeProcess(process.Process, out int code));
            return code;
        }
        finally
        {
            CloseHandle(process.Process);
            CloseHandle(process.Thread);
        }
    }

    private void Type(string keys)
    {
        if (keys.Split('x') is [var columns, var rows] && int.TryParse(columns, out int width) && int.TryParse(rows, out int height))
        {
            Marshal.ThrowExceptionForHR(ResizePseudoConsole(_console, SizeOf(width, height)));
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(keys);
        fixed (byte* start = bytes)
        {
            Check(WriteFile(_typing, start, bytes.Length, out _, 0));
        }
    }

    private void Read(nint shown)
    {
        byte* buffer = stackalloc byte[4096];
        char[] characters = new char[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        while (ReadFile(shown, buffer, 4096, out int count, 0) && count > 0)
        {
            int made = decoder.GetChars(new ReadOnlySpan<byte>(buffer, count), characters, flush: false);
            lock (_shown)
            {
                _shown.Append(characters, 0, made);
            }
        }

        CloseHandle(shown);
    }

    public void Dispose()
    {
        ClosePseudoConsole(_console);
        _reader.Join();
        CloseHandle(_typing);
        Marshal.FreeHGlobal(_attributes);
    }

    private static uint SizeOf(int columns, int rows) => (uint)(columns | rows << 16);

    private static void Check(bool isDone)
    {
        if (!isDone)
        {
            throw new Win32Exception();
        }
    }

    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public fixed int Window[8];
        public short Show, Reserved2;
        public nint Reserved3, Input, Output, Error, Attributes;
    }

    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out nint read, out nint write, nint security, int size);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadFile(nint file, byte* buffer, int size, out int read, nint overlapped);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(nint file, byte* buffer, int size, out int written, nint overlapped);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32")]
    private static partial int CreatePseudoConsole(uint size, nint input, nint output, uint flags, out nint console);

    [LibraryImport("kernel32")]
    private static partial int ResizePseudoConsole(nint console, uint size);

    [LibraryImport("kernel32")]
    private static partial void ClosePseudoConsole(nint console);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint before, nint sizeBefore);

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(
        nint application, char* command, nint process, nint thread, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string directory,
        StartupInfo* start, ProcessInformation* information);

    [LibraryImport("kernel32")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint process, out int code);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, int code);
}
